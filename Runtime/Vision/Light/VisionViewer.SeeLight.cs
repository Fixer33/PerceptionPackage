using System;
using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Seeing light (design 8, "Seeing light as built"): the lamps and flashlights this viewer sees, and the spot light beams that hit its eye.
    public sealed partial class VisionViewer
    {
        [Tooltip("Lights (lamps, flashlights) are not seen and no beam lights this viewer: nothing is scanned for them.")]
        [SerializeField] private bool _ignoreLights;

        private Dictionary<PerceptionLight, VisionSightRecord> _sight;
        private readonly List<SeenLight> _seenLights = new(InitialTargets);
        private readonly List<SeenLight> _lightSeenBuffer = new(InitialTargets);
        private readonly List<SeenLight> _beamBuffer = new(InitialTargets);
        private readonly List<PerceptionLight> _lightLostBuffer = new(InitialTargets);
        private readonly List<PerceptionLight> _beamEndedBuffer = new(InitialTargets);
        private readonly List<PerceptionLight> _droppedSeen = new(InitialTargets);
        private readonly List<PerceptionLight> _droppedBeam = new(InitialTargets);
        private readonly List<PerceptionLight> _sightScratch = new(InitialTargets);
        private bool _lightDispatching;
        private bool _clearLightsAfterDispatch;

        /// <summary>The number of this viewer's latest sight scan (pairs that a scan does not touch are dropped).</summary>
        internal int SightScan;

        /// <summary>Set while the world has this viewer in its list of viewers whose lights are to be rebuilt.</summary>
        internal bool SightDirty;

        /// <summary>
        /// Lights (<see cref="PerceptionLight"/>) are not scanned for this viewer (default false): nothing is in <see cref="SeenLights"/>, none of the
        /// light events fire. Targets are not affected.
        /// </summary>
        public bool IgnoreLights
        {
            get => _ignoreLights;
            set => _ignoreLights = value;
        }

        /// <summary>
        /// The lights this viewer sees now, from its latest completed scan: lamps in view (<see cref="SeenLight.InView"/>) and spot lights whose beam
        /// is on its eye (<see cref="SeenLight.IsBeam"/>), strongest first not guaranteed. Reused list: copy it to keep it past the next scan.
        /// </summary>
        public IReadOnlyList<SeenLight> SeenLights => _seenLights;

        /// <summary>
        /// A lamp or flashlight came into view: its position is in a cone, with a line of sight, it is on (<see cref="PerceptionLight.IsOn"/>), visible
        /// (<see cref="PerceptionLight.Visible"/>) and strong enough (<see cref="VisionWorld.SeenLightMinStrength"/>; nothing at noon). Once per appearance.
        /// </summary>
        public event Action<SeenLight> LightSeen;

        /// <summary>A light that was in view is not any more (left the cones, blocked, switched off, too dim, destroyed, or this viewer was disabled).</summary>
        public event Action<PerceptionLight> LightLost;

        /// <summary>
        /// A spot light's beam hit the viewer's eye: the eye is inside the cone and range and nothing blocks the way to the light ("a flashlight in my
        /// face"), even when the lamp itself is behind the viewer. Once per appearance. A beam that lights a wall in front of the viewer is not covered
        /// (later).
        /// </summary>
        public event Action<SeenLight> LitByBeam;

        /// <summary>A beam that lit the viewer's eye does not any more (the light turned away, switched off, blocked, out of range or destroyed).</summary>
        public event Action<PerceptionLight> BeamEnded;

        /// <summary>The entry of <paramref name="light"/> in <see cref="SeenLights"/>; false when this viewer does not see it.</summary>
        public bool TryGetSeenLight(PerceptionLight light, out SeenLight result)
        {
            for (int i = 0; i < _seenLights.Count; i++)
            {
                if (_seenLights[i].Light == light)
                {
                    result = _seenLights[i];
                    return light != null;
                }
            }

            result = default;
            return false;
        }

        /// <summary>A beam is on this viewer's eye now (some <see cref="SeenLights"/> entry has <see cref="SeenLight.IsBeam"/>).</summary>
        public bool IsLitByBeam
        {
            get
            {
                for (int i = 0; i < _seenLights.Count; i++)
                {
                    if (_seenLights[i].IsBeam)
                        return true;
                }

                return false;
            }
        }

        /// <summary>The viewer has light pairs or announced lights to look after (the world visits it even when no light is on).</summary>
        internal bool HasSightState => (_sight != null && _sight.Count > 0) || _seenLights.Count > 0 || _droppedSeen.Count > 0 || _droppedBeam.Count > 0;

        internal VisionSightRecord GetOrAddSight(PerceptionLight light)
        {
            _sight ??= new Dictionary<PerceptionLight, VisionSightRecord>(InitialTargets);
            if (!_sight.TryGetValue(light, out VisionSightRecord record))
            {
                record = VisionSightPool.AcquireRecord(this, light);
                _sight.Add(light, record);
            }

            return record;
        }

        internal bool TryGetSightRecord(PerceptionLight light, out VisionSightRecord record)
        {
            if (_sight != null && light != null && _sight.TryGetValue(light, out record))
                return true;

            record = null;
            return false;
        }

        /// <summary>Lights with a pair record (committed or not): what the debug lines draw rays to. Cleared first, no allocation once it has room.</summary>
        internal void CopySightLights(List<PerceptionLight> results)
        {
            results.Clear();
            if (_sight == null)
                return;

            foreach (KeyValuePair<PerceptionLight, VisionSightRecord> pair in _sight)
            {
                if (pair.Value.CommittedId > 0 && pair.Key != null)
                    results.Add(pair.Key);
            }
        }

        /// <summary>
        /// Drops the pairs the latest sight scan did not touch (the light left every cone, was switched off, hidden or destroyed): they are reported
        /// lost by the next rebuild. True when any pair was dropped.
        /// </summary>
        internal bool EndSightScan()
        {
            if (_sight == null || _sight.Count == 0)
                return false;

            _sightScratch.Clear();
            foreach (KeyValuePair<PerceptionLight, VisionSightRecord> pair in _sight)
            {
                if (pair.Value.TouchedScan != SightScan)
                    _sightScratch.Add(pair.Key);
            }

            for (int i = 0; i < _sightScratch.Count; i++)
            {
                PerceptionLight light = _sightScratch[i];
                if (!_sight.Remove(light, out VisionSightRecord record))
                    continue;

                if (record.WasSeen)
                    _droppedSeen.Add(light);
                if (record.WasBeam)
                    _droppedBeam.Add(light);
                VisionSightPool.ReleaseRecord(record);
            }

            bool dropped = _sightScratch.Count > 0;
            _sightScratch.Clear();
            return dropped;
        }

        /// <summary>Rebuilds <see cref="SeenLights"/> from the committed pair results, fires the events and feeds the sink.</summary>
        internal void RebuildLights(VisionWorld world)
        {
            bool anyPair = _sight != null && _sight.Count > 0;
            if (!anyPair && _seenLights.Count == 0 && _droppedSeen.Count == 0 && _droppedBeam.Count == 0)
                return;

            _lightSeenBuffer.Clear();
            _beamBuffer.Clear();
            _lightLostBuffer.Clear();
            _beamEndedBuffer.Clear();
            for (int i = 0; i < _droppedSeen.Count; i++)
                _lightLostBuffer.Add(_droppedSeen[i]);
            for (int i = 0; i < _droppedBeam.Count; i++)
                _beamEndedBuffer.Add(_droppedBeam[i]);
            _droppedSeen.Clear();
            _droppedBeam.Clear();
            _seenLights.Clear();

            if (anyPair)
            {
                float minStrength = world.SeenLightMinStrength;
                foreach (VisionSightRecord record in _sight.Values)
                {
                    PerceptionLight light = record.Light;
                    bool inView = false;
                    bool lit = false;
                    if (record.CommittedId > 0 && light != null && record.RayVisible)
                    {
                        VisionWorld.SightFactors factors = world.SeenLightFactors(_profile, light, record.Cone, record.Distance, record.Facing, record.Beam,
                            record.Illuminance, record.Transmission);
                        inView = record.Cone != VisionCone.None && factors.Lamp >= minStrength;
                        lit = record.Beam && factors.Beam >= minStrength;
                        if (inView || lit)
                        {
                            var seen = new SeenLight
                            {
                                Light = light,
                                Position = record.Position,
                                Distance = record.Distance,
                                Angle = record.Angle,
                                Cone = record.Cone,
                                IntensityAtViewer = record.Illuminance * record.Transmission,
                                Strength = Mathf.Max(inView ? factors.Lamp : 0f, lit ? factors.Beam : 0f),
                                Transmission = record.Transmission,
                                InView = inView,
                                IsBeam = lit,
                                Time = record.Time,
                            };
                            _seenLights.Add(seen);
                            if (inView && !record.WasSeen)
                                _lightSeenBuffer.Add(seen);
                            if (lit && !record.WasBeam)
                                _beamBuffer.Add(seen);
                        }
                    }

                    if (!inView && record.WasSeen)
                        _lightLostBuffer.Add(light);
                    if (!lit && record.WasBeam)
                        _beamEndedBuffer.Add(light);
                    record.WasSeen = inView;
                    record.WasBeam = lit;
                }
            }

            DispatchLights();
        }

        private void DispatchLights()
        {
            int seen = _lightSeenBuffer.Count;
            int lost = _lightLostBuffer.Count;
            int lit = _beamBuffer.Count;
            int ended = _beamEndedBuffer.Count;
            if (seen == 0 && lost == 0 && lit == 0 && ended == 0 && (_sink == null || _seenLights.Count == 0))
                return;

            // A handler may disable the viewer (ClearSight waits until this returns: the buffers are not touched meanwhile).
            _lightDispatching = true;
            try
            {
                for (int i = 0; i < seen; i++)
                    LightSeen?.Invoke(_lightSeenBuffer[i]);
                for (int i = 0; i < lost; i++)
                    LightLost?.Invoke(_lightLostBuffer[i]);
                for (int i = 0; i < lit; i++)
                    LitByBeam?.Invoke(_beamBuffer[i]);
                for (int i = 0; i < ended; i++)
                    BeamEnded?.Invoke(_beamEndedBuffer[i]);

                if (_sink != null)
                {
                    // Every light in view or on the eye, after each rebuild (like the visible targets after each scan).
                    for (int i = 0; i < _seenLights.Count; i++)
                    {
                        Stimulus stimulus = _seenLights[i].ToStimulus();
                        _sink.Receive(in stimulus);
                    }
                }
            }
            finally
            {
                _lightDispatching = false;
            }

            if (_clearLightsAfterDispatch)
            {
                _clearLightsAfterDispatch = false;
                ClearSight(); // even if it was enabled again meanwhile: its pairs are gone, so it starts over
            }
        }

        /// <summary>Forgets every light (the viewer is disabled): the lamps in view are lost and the beams ended.</summary>
        private void ClearSight()
        {
            if (_lightDispatching)
            {
                _clearLightsAfterDispatch = true;
                return;
            }

            if (_sight == null || (_sight.Count == 0 && _seenLights.Count == 0 && _droppedSeen.Count == 0 && _droppedBeam.Count == 0))
                return;

            _lightSeenBuffer.Clear();
            _beamBuffer.Clear();
            _lightLostBuffer.Clear();
            _beamEndedBuffer.Clear();
            foreach (VisionSightRecord record in _sight.Values)
            {
                if (record.WasSeen)
                    _lightLostBuffer.Add(record.Light);
                if (record.WasBeam)
                    _beamEndedBuffer.Add(record.Light);
                VisionSightPool.ReleaseRecord(record);
            }

            for (int i = 0; i < _droppedSeen.Count; i++)
                _lightLostBuffer.Add(_droppedSeen[i]);
            for (int i = 0; i < _droppedBeam.Count; i++)
                _beamEndedBuffer.Add(_droppedBeam[i]);
            _sight.Clear();
            _seenLights.Clear();
            _droppedSeen.Clear();
            _droppedBeam.Clear();
            DispatchLights();
        }
    }
}
