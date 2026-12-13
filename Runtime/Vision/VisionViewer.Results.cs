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
        private readonly List<VisibleTarget> _noticedBuffer = new(InitialTargets);

        /// <summary>Objects the viewer has noticed and the <see cref="VisionTarget.StateVersion"/> it noticed them in. Sized for a room's worth of objects; grows only past its high-water mark.</summary>
        private readonly Dictionary<VisionTarget, int> _noticed = new(InitialNoticed);

        private readonly List<VisionTarget> _noticedScratch = new(InitialNoticed);
        private const int InitialNoticed = 32;
        private const int PruneEvery = 64;
        private int _rebuildsSincePrune;
        private int _visibleCharacters;
        private bool _dispatching;
        private bool _clearAfterDispatch;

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

        /// <summary>
        /// An object (<see cref="VisionTarget.Kind"/> Object) was noticed: its clarity reached its <see cref="VisionTarget.NoticeThreshold"/> and this
        /// viewer has not noticed it in its current <see cref="VisionTarget.StateVersion"/> yet. Fires once per viewer and state, after the scan that
        /// showed it; not again while the object stays in view, nor when it leaves and returns, until <see cref="VisionTarget.MarkChanged"/> or
        /// <see cref="Forget"/>. Objects fire this and the <see cref="Sink"/> (once), never <see cref="TargetSeen"/> / <see cref="TargetLost"/>.
        /// </summary>
        public event Action<VisibleTarget> ObjectNoticed;

        /// <summary>True when this viewer has noticed <paramref name="target"/> in its current state (<see cref="VisionTarget.StateVersion"/>). False after <see cref="VisionTarget.MarkChanged"/>.</summary>
        public bool HasNoticed(VisionTarget target) =>
            target != null && _noticed.TryGetValue(target, out int version) && version == target.StateVersion;

        /// <summary>Objects this viewer remembers having noticed (destroyed ones are dropped first).</summary>
        public int NoticedCount
        {
            get
            {
                PruneNoticed();
                return _noticed.Count;
            }
        }

        /// <summary>The viewer forgets that it noticed <paramref name="target"/>: it is noticed again at the next scan that shows it clearly enough. False when it was not remembered.</summary>
        public bool Forget(VisionTarget target) => target != null && _noticed.Remove(target);

        /// <summary>The viewer forgets every object it noticed (a pooled viewer reused by another AI, a new level).</summary>
        public void ForgetAll() => _noticed.Clear();

        /// <summary>Drops the objects that were destroyed from the memory (a few times a minute on its own; the count property does it first).</summary>
        private void PruneNoticed()
        {
            _rebuildsSincePrune = 0;
            if (_noticed.Count == 0)
                return;

            _noticedScratch.Clear();
            foreach (KeyValuePair<VisionTarget, int> pair in _noticed)
            {
                if (pair.Key == null)
                    _noticedScratch.Add(pair.Key);
            }

            for (int i = 0; i < _noticedScratch.Count; i++)
                _noticed.Remove(_noticedScratch[i]);
            _noticedScratch.Clear();
        }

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

        /// <summary>The visible character with the highest clarity (objects are not considered); false when none is visible.</summary>
        public bool TryGetClearest(out VisibleTarget result) => TryGetClearest(VisionTargetKind.Character, out result);

        /// <summary>The visible target of <paramref name="kind"/> with the highest clarity; false when none is visible.</summary>
        public bool TryGetClearest(VisionTargetKind kind, out VisibleTarget result)
        {
            result = default;
            bool found = false;
            for (int i = 0; i < _visible.Count; i++)
            {
                if (_visible[i].Kind != kind)
                    continue;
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
            if (_noticed.Count > 0 && ++_rebuildsSincePrune >= PruneEvery)
                PruneNoticed();

            bool anyPair = _los != null && _los.Count > 0;
            if (!anyPair && _visible.Count == 0 && _droppedVisible.Count == 0)
                return; // nothing seen before, nothing in a cone now

            // One pass over the pairs: each record remembers whether its target was in the list last time (WasVisible), and whether as a
            // character (WasCharacter), which is what tells a new sighting from a continuing one. Pairs dropped since then (EndLosScan) were visible: they are the first to be reported lost.
            _seenBuffer.Clear();
            _lostBuffer.Clear();
            _noticedBuffer.Clear();
            for (int i = 0; i < _droppedVisible.Count; i++)
                _lostBuffer.Add(_droppedVisible[i]); // only characters are dropped into it (objects have no lost event)

            _droppedVisible.Clear();
            _visible.Clear();
            _visibleCharacters = 0;

            if (anyPair)
            {
                IClarityModel model = ClarityModel;
                foreach (VisionLosRecord record in _los.Values)
                {
                    bool visible = false;
                    bool character = false;
                    bool waiting = false;
                    // A target of an ignored faction or an object this viewer does not notice is not in the results, whatever the scan job let
                    // through: its masks are a cheap first cut (ids above 64 pass them) and the filters may have changed since the scan.
                    if (record.CommittedId > 0 && record.Target != null && !Ignores(record.Target.Faction) && !IgnoresObject(record.Target))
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
                                if (result.Kind == VisionTargetKind.Object)
                                    NoteObject(in result);
                                else
                                {
                                    character = true;
                                    _visibleCharacters++;
                                    if (!record.WasCharacter)
                                        _seenBuffer.Add(result); // new, or an object that became a character in view
                                }
                            }
                        }
                    }

                    if (waiting)
                        continue; // neither seen nor lost: decided when its light arrives

                    if (!character && record.WasCharacter)
                        _lostBuffer.Add(record.Target); // clarity 0, destroyed, filtered, or a character that became an object in view
                    record.WasVisible = visible;
                    record.WasCharacter = character;
                }
            }

            Dispatch(lightOnly);
        }

        /// <summary>An object is in view: it is noticed (once per state) when its clarity reaches its threshold. Marked at once, so a handler may call <see cref="Forget"/>.</summary>
        private void NoteObject(in VisibleTarget seen)
        {
            VisionTarget target = seen.Target;
            if (seen.Clarity < target.NoticeThreshold)
                return;

            int version = target.StateVersion;
            if (_noticed.TryGetValue(target, out int noticedVersion) && noticedVersion == version)
                return;

            _noticed[target] = version;
            _noticedBuffer.Add(seen);
        }

        /// <summary>Forgets what was visible (the viewer is disabled): every visible character is lost. What it noticed stays remembered (<see cref="ForgetAll"/>).</summary>
        private void ClearVisible()
        {
            if (_dispatching)
            {
                _clearAfterDispatch = true; // a handler disabled the viewer: finish announcing this rebuild first, then clear
                return;
            }

            if (_visible.Count == 0)
                return;

            _seenBuffer.Clear();
            _lostBuffer.Clear();
            _noticedBuffer.Clear();
            for (int i = 0; i < _visible.Count; i++)
            {
                if (_visible[i].Kind != VisionTargetKind.Object)
                    _lostBuffer.Add(_visible[i].Target);
            }

            _visible.Clear();
            _visibleCharacters = 0;
            _droppedVisible.Clear();
            Dispatch();
        }

        private void Dispatch(bool onlyNew = false)
        {
            _dispatching = true;
            try
            {
                DispatchBuffers(onlyNew);
            }
            finally
            {
                _dispatching = false;
            }

            if (_clearAfterDispatch)
            {
                _clearAfterDispatch = false;
                ClearVisible(); // even if it was enabled again meanwhile: its pairs are gone, so it starts over with lost, then seen
            }
        }

        private void DispatchBuffers(bool onlyNew)
        {
            // A handler may disable the viewer (ClearVisible waits until this returns: the buffers are not touched meanwhile).
            int seen = _seenBuffer.Count;
            int lost = _lostBuffer.Count;
            int noticed = _noticedBuffer.Count;
            if (seen == 0 && lost == 0 && noticed == 0 && (_sink == null || _visibleCharacters == 0 || onlyNew))
                return;

            for (int i = 0; i < seen; i++)
                TargetSeen?.Invoke(_seenBuffer[i]);
            for (int i = 0; i < lost; i++)
                TargetLost?.Invoke(_lostBuffer[i]);
            for (int i = 0; i < noticed; i++)
                ObjectNoticed?.Invoke(_noticedBuffer[i]);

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
                        if (_visible[i].Kind == VisionTargetKind.Object)
                            continue; // objects reach the sink once, when they are noticed
                        Stimulus stimulus = _visible[i].ToStimulus();
                        _sink.Receive(in stimulus);
                    }
                }

                // The vision stimulus of a noticed object: Source = the target (its Category is the VisionCategory), Strength = clarity.
                for (int i = 0; i < noticed; i++)
                {
                    Stimulus stimulus = _noticedBuffer[i].ToStimulus();
                    _sink.Receive(in stimulus);
                }
            }
        }
    }
}
