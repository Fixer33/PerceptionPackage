using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Seeing light (design 8, "Seeing light as built"): a lamp or flashlight is something to see, and a spot light's beam can light the viewer's eye.
    // One ray per viewer x light pair goes from the eye to just before the light, in the same RaycastCommand batches and under the same budget as
    // line of sight (after the see-through follow-ups and the shadow rays); the result reaches the viewer in Collect, a frame behind, like line of sight.
    public sealed partial class VisionWorld
    {
        /// <summary>The ray to a lamp stops this far (metres) before it, so the lamp's own fixture or bulb never hides it (at most half the distance).</summary>
        public const float SeenLightEndMargin = 0.1f;

        [Header("Seeing light")]
        [Tooltip("How visible a spot light is when it does not face the viewer (a flashlight seen from the side or the back), relative to one that does. 1 = same as a point light.")]
        [SerializeField, Range(0f, 1f)] private float _seenLightSideFactor = 0.2f;

        [Tooltip("The least strength (0..1) at which a lamp counts as seen or a beam as lighting the viewer; below it the light is too dim (broad daylight: nothing).")]
        [SerializeField, Range(0f, 0.5f)] private float _seenLightMinStrength = 0.02f;

        private readonly List<VisionSightWork> _pendingSight = new(32);
        private readonly List<VisionSightWork> _flightSight = new(32);
        private readonly List<VisionViewer> _dirtySightViewers = new(16);
        private readonly List<VisionViewer> _sightScanned = new(16);
        private readonly List<PerceptionLight> _sightLights = new(16);
        private readonly List<Vector3> _sightLightPositions = new(16);
        private readonly List<float> _sightBeamRangesSq = new(16);

        /// <summary>Tests and tools: lamp sightings completed so far.</summary>
        internal int SightsCommitted;

        /// <summary>How visible a spot light is when it does not face the viewer, relative to one that does (default 0.2).</summary>
        public float SeenLightSideFactor
        {
            get => _seenLightSideFactor;
            set => _seenLightSideFactor = Mathf.Clamp01(value);
        }

        /// <summary>The least strength at which a lamp counts as seen or a beam as lighting the viewer (default 0.02).</summary>
        public float SeenLightMinStrength
        {
            get => _seenLightMinStrength;
            set => _seenLightMinStrength = Mathf.Clamp(value, 0f, 0.5f);
        }

        /// <summary>
        /// How dark the world is for seeing lights: <c>1 - saturate(AmbientLevel / FullLightLevel)</c>. 0 in the default world (ambient at or above the full
        /// light level: broad daylight, lamps are not striking, nothing is seen), 0.9 at the night scene's ambient of 0.05, 1 in the total dark.
        /// Independent of whether a light sampler is set.
        /// </summary>
        public float SeenLightDarkness => 1f - Mathf.Clamp01(_ambientLevel / _fullLightLevel);

        /// <summary>
        /// A light can be seen at all: the world is not fully lit (<see cref="SeenLightDarkness"/> above 0), or <see cref="SeenLightMinStrength"/> is 0.
        /// False in the default world: no light is a candidate and no ray is cast for one.
        /// </summary>
        internal bool CanSeeLights => SeenLightDarkness > 0f || _seenLightMinStrength <= 0f;

        /// <summary>Rays of lamp sightings waiting for the next tick (tests and tools).</summary>
        public int PendingSightRayCount => _pendingSight.Count;

        /// <summary>The factors of seeing one light (<see cref="SeenLight.Strength"/>), shared by the viewers' results and Explain.</summary>
        internal struct SightFactors
        {
            /// <summary>The lamp's own brightness: <c>Intensity x colour / FullLightLevel</c>, 0..1.</summary>
            public float Intensity;

            /// <summary>The viewer cone's distance factor (1 up to the full clarity distance, 0 at the cone's radius) of the lamp.</summary>
            public float Distance;

            /// <summary>1 in the main cone, <see cref="VisionConeProfile.PeripheralFactor"/> in the peripheral one, 0 when the lamp is in neither.</summary>
            public float Cone;

            /// <summary>Spot lights: <c>lerp(SeenLightSideFactor, 1, how much it faces the eye)</c>; 1 for a point light.</summary>
            public float Facing;

            /// <summary>Of see-through blockers on the way.</summary>
            public float Transmission;

            public float Darkness;

            /// <summary>The lamp seen in view: Intensity x Distance x Cone x Facing x Transmission x Darkness.</summary>
            public float Lamp;

            /// <summary>The beam on the eye: the light that reaches it (illuminance x transmission / FullLightLevel, 0..1) x Darkness.</summary>
            public float Beam;

            public float Strength;
        }

        internal SightFactors SeenLightFactors(VisionConeProfile profile, PerceptionLight light, VisionCone cone, float distance, float facing, bool beam,
            float illuminance, float transmission)
        {
            var factors = new SightFactors { Darkness = SeenLightDarkness, Transmission = transmission, Facing = 1f };
            if (light == null)
                return factors;

            if (cone != VisionCone.None && profile != null)
            {
                factors.Intensity = Mathf.Clamp01(light.Intensity * light.ColourFactor / _fullLightLevel);
                factors.Distance = DefaultClarityModel.DistanceFactor(profile, distance, cone);
                factors.Cone = DefaultClarityModel.ConeFactor(profile, cone);
                if (light.Type == PerceptionLightType.Spot)
                    factors.Facing = Mathf.Lerp(_seenLightSideFactor, 1f, Mathf.Clamp01(facing));
                factors.Lamp = factors.Intensity * factors.Distance * factors.Cone * factors.Facing * transmission * factors.Darkness;
            }

            if (beam)
                factors.Beam = Mathf.Clamp01(illuminance * transmission / _fullLightLevel) * factors.Darkness;

            factors.Strength = Mathf.Max(factors.Lamp, factors.Beam);
            return factors;
        }

        /// <summary>Where the ray to a lamp ends: just before it (<see cref="SeenLightEndMargin"/>, at most half the distance).</summary>
        internal static Vector3 SeenLightRayEnd(Vector3 eye, Vector3 lightPosition)
        {
            Vector3 delta = lightPosition - eye;
            float length = delta.magnitude;
            if (length < 1e-4f)
                return lightPosition;
            return lightPosition - delta / length * Mathf.Min(SeenLightEndMargin, length * 0.5f);
        }

        // ---- planning: the cone test of this tick's viewers x lights -------------------------------------------------------------------

        private static bool IsStaleSight(VisionSightWork work)
        {
            VisionSightRecord record = work.Record;
            return record.Generation != work.RecordGeneration || record.CommittedId > work.Id || work.Viewer == null || !work.Viewer.IsRegistered ||
                   work.Light == null;
        }

        private static void AbandonSight(VisionSightWork work)
        {
            VisionSightRecord record = work.Record;
            if (record != null && record.Generation == work.RecordGeneration)
            {
                if (record.InFlight > 0)
                    record.InFlight--;
                if (record.Queued == work)
                    record.Queued = null;
            }

            VisionSightPool.ReleaseWork(work);
        }

        /// <summary>Drops the waiting lamp rays whose pair is gone or whose newer scan already committed (no allocation: compacts in place).</summary>
        private void PruneStaleSight()
        {
            int kept = 0;
            for (int i = 0; i < _pendingSight.Count; i++)
            {
                VisionSightWork work = _pendingSight[i];
                if (IsStaleSight(work))
                {
                    AbandonSight(work);
                    continue;
                }

                _pendingSight[kept++] = work;
            }

            if (kept < _pendingSight.Count)
                _pendingSight.RemoveRange(kept, _pendingSight.Count - kept);
        }

        /// <summary>
        /// For every due viewer: the cone test against every light that can be seen (enabled, <see cref="PerceptionLight.Visible"/>,
        /// <see cref="PerceptionLight.IsOn"/>, not a directional light). A light in a cone, or a spot light whose beam is on the eye, gets one queued ray;
        /// a pair the viewer had and this scan does not touch is dropped when the batch is committed. Main thread: a squared distance per pair culls
        /// the lights beyond every cone and beam reach, the cone test runs for the rest only; no allocation after warm-up; nothing at all when there
        /// is no light (or the world is too bright to see one: <see cref="CanSeeLights"/>) and no viewer remembers one.
        /// </summary>
        private void PrepareSight()
        {
            int due = _batchViewers.Count;
            if (due == 0)
                return;

            _sightLights.Clear();
            _sightLightPositions.Clear();
            _sightBeamRangesSq.Clear();

            // In broad daylight (and in the default world) no lamp can reach the least strength: no light is a candidate and no ray is cast; the
            // viewers' remembered lights are dropped (lost) as if switched off.
            if (CanSeeLights)
            {
                IReadOnlyList<PerceptionLight> lights = PerceptionLight.All;
                for (int i = 0; i < lights.Count; i++)
                {
                    PerceptionLight light = lights[i];
                    if (light == null || !light.Visible || !light.IsOn || light.Type == PerceptionLightType.Directional)
                        continue;

                    _sightLights.Add(light);
                    _sightLightPositions.Add(light.Position); // once per tick, not once per viewer
                    float range = light.Range;
                    _sightBeamRangesSq.Add(light.Type == PerceptionLightType.Spot && range > 1e-4f ? range * range : -1f);
                }
            }

            for (int v = 0; v < due; v++)
            {
                VisionViewer viewer = _batchViewers[v];
                if (viewer == null || !viewer.IsRegistered || (_sightLights.Count == 0 && !viewer.HasSightState))
                    continue;

                viewer.SightScan++;
                _sightScanned.Add(viewer);
                if (_sightLights.Count == 0 || viewer.IgnoreLights)
                    continue;

                Transform eyeTransform = viewer.Eye;
                Vector3 eye = eyeTransform.position;
                ViewerData data = ViewerData.Make(viewer.Profile, eye, eyeTransform.rotation, 0UL, -1);
                VisionTarget self = viewer.Self;
                float maxRadiusSq = data.MaxRadiusSq;
                for (int l = 0; l < _sightLights.Count; l++)
                {
                    // Range cull first: a light beyond every cone's radius and out of its own beam's reach of the eye (or no spot) is neither in view
                    // nor a beam. One squared distance per far pair, the same answer the cone and beam tests below would give.
                    Vector3 position = _sightLightPositions[l];
                    float distanceSq = (position - eye).sqrMagnitude;
                    if (distanceSq > maxRadiusSq && distanceSq >= _sightBeamRangesSq[l])
                        continue;

                    PerceptionLight light = _sightLights[l];
                    VisionTarget carrier = light.Carrier;
                    if (carrier != null && (carrier == self || viewer.Ignores(carrier.Faction)))
                        continue;

                    VisionCone cone = VisionConeMath.Classify(in data, position, out float distance, out float angle);
                    float illuminance = light.IlluminanceAt(eye);
                    bool beam = light.Type == PerceptionLightType.Spot && illuminance > 0f;

                    if (cone == VisionCone.None && !beam)
                        continue;

                    if (cone == VisionCone.None)
                        angle = Vector3.Angle(eyeTransform.forward, position - eye);
                    QueueSight(viewer, light, carrier, eye, position, data.RayMask, cone, distance, angle, beam, illuminance);
                }
            }
        }

        private void QueueSight(VisionViewer viewer, PerceptionLight light, VisionTarget carrier, Vector3 eye, Vector3 position, int mask, VisionCone cone,
            float distance, float angle, bool beam, float illuminance)
        {
            VisionSightRecord record = viewer.GetOrAddSight(light);
            record.TouchedScan = viewer.SightScan;
            VisionSightWork work = record.Queued;
            if (work == null)
            {
                work = VisionSightPool.AcquireWork();
                work.Viewer = viewer;
                work.Light = light;
                work.Record = record;
                work.RecordGeneration = record.Generation;
                work.Queued = true;
                record.Queued = work;
                record.InFlight++;
                _pendingSight.Add(work);
            }

            work.Id = ++_scanCounter;
            work.Carrier = carrier;
            work.Origin = eye;
            work.End = SeenLightRayEnd(eye, position);
            work.Mask = mask;
            work.Transmission = 1f;
            work.Hops = 0;
            work.SelfPasses = 0;
            work.Position = position;
            work.Distance = distance;
            work.Angle = angle;
            work.Cone = cone;
            work.Beam = beam;
            work.Illuminance = illuminance;
            work.Facing = light.ConeFactorAt(eye);
            work.Time = _batchTime;
        }

        // ---- the ray queue -------------------------------------------------------------------------------------------------------------

        /// <summary>How many of the waiting lamp rays this tick takes: at most half of what the follow-up rays and shadow rays left of the budget.</summary>
        private int SightRaysForTick(int usedRays)
        {
            int room = _maxRaysPerFrame - usedRays;
            if (room <= 0 || _pendingSight.Count == 0)
                return 0;
            return math.min(_pendingSight.Count, room <= 1 ? room : room / 2);
        }

        /// <summary>Moves the first <paramref name="count"/> waiting lamp rays into the batch in flight, after the shadow rays (at <paramref name="offset"/>).</summary>
        private void FillSightCommands(int offset, int count, in RaycastCommand template)
        {
            _flightSight.Clear();
            for (int i = 0; i < count; i++)
            {
                VisionSightWork work = _pendingSight[i];
                _flightSight.Add(work);
                work.Queued = false;
                if (work.Record.Generation == work.RecordGeneration && work.Record.Queued == work)
                    work.Record.Queued = null;

                Vector3 delta = work.End - work.Origin;
                float distance = delta.magnitude;
                RaycastCommand command = template;
                command.from = work.Origin;
                command.direction = distance > 1e-5f ? delta / distance : Vector3.forward;
                command.distance = Mathf.Max(distance, 1e-3f);
                QueryParameters query = command.queryParameters;
                query.layerMask = work.Mask;
                command.queryParameters = query;
                _rayCommands[offset + i] = command;
            }

            if (count > 0)
                _pendingSight.RemoveRange(0, count);
        }

        /// <summary>Reads the lamp rays of the batch just completed (they follow the shadow rays in the hit array), then ends this tick's sight scans.</summary>
        private void CommitSightRays(int offset)
        {
            int count = _flightSight.Count;
            RaysLastBatch += count;
            RaysCast += count;
            for (int i = 0; i < count; i++)
                ResolveSight(_flightSight[i], _rayHits[offset + i]);
            _flightSight.Clear();

            // Pairs the scan did not touch (out of every cone, lamp switched off, light destroyed...) are over: the viewer reports them lost.
            for (int i = 0; i < _sightScanned.Count; i++)
            {
                VisionViewer viewer = _sightScanned[i];
                if (viewer != null && viewer.IsRegistered && viewer.EndSightScan())
                    MarkSightDirty(viewer);
            }

            _sightScanned.Clear();
        }

        private void ResolveSight(VisionSightWork work, in RaycastHit hit)
        {
            if (IsStaleSight(work))
            {
                AbandonSight(work);
                return;
            }

            float distance = (work.End - work.Origin).magnitude;
            RayJudgement judgement = JudgeRay(work.Carrier, work.Viewer.Self, work.End, work.Origin, work.Transmission, work.Hops, work.SelfPasses, in hit, distance);
            switch (judgement.Verdict)
            {
                case RayVerdict.Visible:
                    FinishSight(work, true, judgement.Transmission, null);
                    return;
                case RayVerdict.Blocked:
                    FinishSight(work, false, 0f, judgement.Blocker);
                    return;
            }

            // Past a see-through blocker (glass): cast again from there in a following batch.
            work.Origin = judgement.Next;
            work.Transmission = judgement.Transmission;
            work.Hops = judgement.Hops;
            work.SelfPasses = judgement.SelfPasses;
            work.Queued = true;
            work.Record.Queued = work;
            _pendingSight.Add(work);
        }

        private void FinishSight(VisionSightWork work, bool visible, float transmission, Collider blocker)
        {
            VisionSightRecord record = work.Record;
            if (record.Generation == work.RecordGeneration)
            {
                if (record.InFlight > 0)
                    record.InFlight--;

                if (work.Id > record.CommittedId)
                {
                    record.RayVisible = visible;
                    record.Transmission = visible ? transmission : 0f;
                    record.Blocker = blocker;
                    record.Position = work.Position;
                    record.Distance = work.Distance;
                    record.Angle = work.Angle;
                    record.Cone = work.Cone;
                    record.Beam = work.Beam;
                    record.Illuminance = work.Illuminance;
                    record.Facing = work.Facing;
                    record.Time = work.Time;
                    record.CommittedId = work.Id;
                    SightsCommitted++;
                    MarkSightDirty(work.Viewer);
                }
            }

            VisionSightPool.ReleaseWork(work);
        }

        private void MarkSightDirty(VisionViewer viewer)
        {
            if (viewer == null || viewer.SightDirty)
                return;
            viewer.SightDirty = true;
            _dirtySightViewers.Add(viewer);
        }

        /// <summary>Rebuilds the lights of every viewer whose sightings changed (main thread): events and the sink fire here.</summary>
        private void FlushSightViewers()
        {
            for (int i = 0; i < _dirtySightViewers.Count; i++)
            {
                VisionViewer viewer = _dirtySightViewers[i];
                if (viewer == null)
                    continue;
                viewer.SightDirty = false;
                if (viewer.IsRegistered)
                    viewer.RebuildLights(this);
            }

            _dirtySightViewers.Clear();
        }

        /// <summary>Gives up every lamp ray, waiting or in flight (the world is disabled).</summary>
        private void AbandonAllSight()
        {
            for (int i = 0; i < _flightSight.Count; i++)
                AbandonSight(_flightSight[i]);
            for (int i = 0; i < _pendingSight.Count; i++)
                AbandonSight(_pendingSight[i]);
            _flightSight.Clear();
            _pendingSight.Clear();
            _sightScanned.Clear();
            for (int i = 0; i < _dirtySightViewers.Count; i++)
            {
                if (_dirtySightViewers[i] != null)
                    _dirtySightViewers[i].SightDirty = false; // else MarkSightDirty would never list the viewer again
            }

            _dirtySightViewers.Clear();
        }
    }
}
