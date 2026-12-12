using System;
using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Clarity and results (design 7.0, step 3): what the viewer sees now, built on the main thread when line-of-sight results are committed.
    public sealed partial class VisionViewer
    {
        private static readonly IClarityModel FallbackModel = new DefaultClarityModel();

        [Tooltip("How clarity is worked out from the line-of-sight result. Default: visible parts x distance x cone x visibility.")]
        [SerializeReference] private IClarityModel _clarityModel = new DefaultClarityModel();

        [Tooltip("A viewer standing inside a stealth zone ignores that zone for every target it looks at (two people in the same bush see each other). " +
                 "Off = zones hide targets from this viewer even when it is inside them.")]
        [SerializeField] private bool _ignoreOwnStealthZones = true;

        [Tooltip("Receives every visible target after each completed scan (an awareness model). Set in code.")]
        [SerializeReference] private IStimulusSink _sink;

        private readonly List<VisibleTarget> _visible = new(InitialTargets);
        private readonly List<VisibleTarget> _seenBuffer = new(InitialTargets);
        private readonly List<VisionTarget> _lostBuffer = new(InitialTargets);

        /// <summary>Targets that were in <see cref="Visible"/> whose pair was dropped since the last rebuild (they left the cones): the next rebuild reports them lost.</summary>
        private readonly List<VisionTarget> _droppedVisible = new(InitialTargets);

        /// <summary>The model that turns a line-of-sight result into a clarity (null = the default model).</summary>
        public IClarityModel ClarityModel
        {
            get => _clarityModel ?? FallbackModel;
            set => _clarityModel = value;
        }

        /// <summary>
        /// A <see cref="StealthZone"/> this viewer's eye is inside does not hide anything from it (default true): two people in the same bush
        /// see each other. Zones the eye is outside of work as usual.
        /// </summary>
        public bool IgnoreOwnStealthZones
        {
            get => _ignoreOwnStealthZones;
            set => _ignoreOwnStealthZones = value;
        }

        /// <summary>Gets <see cref="VisibleTarget.ToStimulus"/> of every visible target after each completed scan (not only new ones).</summary>
        public IStimulusSink Sink
        {
            get => _sink;
            set => _sink = value;
        }

        /// <summary>
        /// The targets this viewer sees now (clarity above 0), from its latest completed scan. Reused list: copy it to keep it past the next
        /// scan. A target whose see-through follow-up ray is still in flight shows its previous result.
        /// </summary>
        public IReadOnlyList<VisibleTarget> Visible => _visible;

        /// <summary>A visible target appears (it was not in <see cref="Visible"/> after the previous scan). Fires once while it stays visible.</summary>
        public event Action<VisibleTarget> TargetSeen;

        /// <summary>A target that was visible is not any more (left the cones, hidden, clarity 0, destroyed, or this viewer was disabled).</summary>
        public event Action<VisionTarget> TargetLost;

        /// <summary>The visible entry of <paramref name="target"/>; false when this viewer does not see it.</summary>
        public bool TryGetVisible(VisionTarget target, out VisibleTarget result)
        {
            for (int i = 0; i < _visible.Count; i++)
            {
                if (_visible[i].Target == target)
                {
                    result = _visible[i];
                    return target != null;
                }
            }

            result = default;
            return false;
        }

        /// <summary>The visible target with the highest clarity; false when none is visible.</summary>
        public bool TryGetClearest(out VisibleTarget result)
        {
            result = default;
            bool found = false;
            for (int i = 0; i < _visible.Count; i++)
            {
                if (!found || _visible[i].Clarity > result.Clarity)
                {
                    result = _visible[i];
                    found = true;
                }
            }

            return found;
        }

        /// <summary>Set while the world has this viewer in its list of viewers to rebuild.</summary>
        internal bool ResultsDirty;

        /// <summary>The pending rebuild is only because a light value arrived (no new scan): the sink gets just the newly seen targets, not everything again.</summary>
        internal bool LightOnlyRebuild;

        /// <summary>Rebuilds <see cref="Visible"/> from the committed line-of-sight results, fires the events and feeds the sink.</summary>
        internal void RebuildVisible(VisionWorld world, bool lightOnly)
        {
            bool anyPair = _los != null && _los.Count > 0;
            if (!anyPair && _visible.Count == 0 && _droppedVisible.Count == 0)
                return; // nothing seen before, nothing in a cone now

            // One pass over the pairs: each record remembers whether its target was in the list last time (WasVisible), which is what tells a
            // new sighting from a continuing one. Pairs dropped since then (EndLosScan) were visible: they are the first to be reported lost.
            _seenBuffer.Clear();
            _lostBuffer.Clear();
            for (int i = 0; i < _droppedVisible.Count; i++)
                _lostBuffer.Add(_droppedVisible[i]);
            _droppedVisible.Clear();
            _visible.Clear();

            if (anyPair)
            {
                IClarityModel model = ClarityModel;
                foreach (VisionLosRecord record in _los.Values)
                {
                    bool visible = false;
                    bool waiting = false;
                    if (record.CommittedId > 0 && record.Target != null)
                    {
                        // Light on the target is the world's, shared by all viewers; a target never measured yet is held back (waiting) until it is.
                        ClarityLight light = world.ResolveLight(this, record.Target, record.VisibleMask, _profile, out waiting);
                        if (waiting && record.WasVisible)
                            waiting = false; // already reported (light was just switched on in the world): keep it, fully lit until its value arrives, never a silent gap
                        if (!waiting)
                        {
                            float[] stealth = world.ResolveStealth(EyePosition, _ignoreOwnStealthZones, record.Target, record.VisibleMask, record.Distance, false);
                            var input = new ClarityInput(_profile, record.Target, record.VisibleMask, record.TestedMask, record.Time, record.Transmission,
                                record.Blocker, record.Distance, record.Angle, record.Cone, in light, stealth);
                            ClarityFactors factors = model.Compute(in input);
                            VisibleTarget result = VisibleTarget.Make(in input, in factors);
                            if (result.Visible)
                            {
                                visible = true;
                                _visible.Add(result);
                                if (!record.WasVisible)
                                    _seenBuffer.Add(result);
                            }
                        }
                    }

                    if (waiting)
                        continue; // neither seen nor lost: decided when its light arrives

                    if (!visible && record.WasVisible)
                        _lostBuffer.Add(record.Target); // clarity 0, or the target was destroyed
                    record.WasVisible = visible;
                }
            }

            Dispatch(lightOnly);
        }

        /// <summary>Forgets what was visible (the viewer is disabled): every visible target is lost.</summary>
        private void ClearVisible()
        {
            if (_visible.Count == 0)
                return;

            _seenBuffer.Clear();
            _lostBuffer.Clear();
            for (int i = 0; i < _visible.Count; i++)
                _lostBuffer.Add(_visible[i].Target);
            _visible.Clear();
            _droppedVisible.Clear();
            Dispatch();
        }

        private void Dispatch(bool onlyNew = false)
        {
            // Copy what to announce first: a handler may disable the viewer or ask for new results.
            int seen = _seenBuffer.Count;
            int lost = _lostBuffer.Count;
            if (seen == 0 && lost == 0 && (_sink == null || _visible.Count == 0 || onlyNew))
                return;

            for (int i = 0; i < seen; i++)
                TargetSeen?.Invoke(_seenBuffer[i]);
            for (int i = 0; i < lost; i++)
                TargetLost?.Invoke(_lostBuffer[i]);

            if (_sink != null)
            {
                // A rebuild caused by a light value arriving only adds what that held back: the rest was sent after the scan.
                if (onlyNew)
                {
                    for (int i = 0; i < seen; i++)
                    {
                        Stimulus stimulus = _seenBuffer[i].ToStimulus();
                        _sink.Receive(in stimulus);
                    }
                }
                else
                {
                    for (int i = 0; i < _visible.Count; i++)
                    {
                        Stimulus stimulus = _visible[i].ToStimulus();
                        _sink.Receive(in stimulus);
                    }
                }
            }
        }
    }
}
