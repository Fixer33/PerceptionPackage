using System;
using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Awareness
{
    /// <summary>The input a stimulus feeds (what a model tells apart; <see cref="StimulusKind"/> and the sense decide).</summary>
    public enum AwarenessInput : byte
    {
        /// <summary>Not for awareness (a stimulus of the sense Other without a kind).</summary>
        None,

        /// <summary>A character in view: continuous, quality = clarity.</summary>
        Vision,

        /// <summary>A lamp or flashlight in view: continuous, quality = the light's strength.</summary>
        Light,

        /// <summary>A beam on the eye: continuous, quality = the beam's strength.</summary>
        Beam,

        /// <summary>A noise: continuous, quality = <c>clamp01(dbAboveThreshold / dbScale) x salience</c>.</summary>
        Hearing,

        /// <summary>An object noticed: one-time, no quality.</summary>
        Object,
    }

    /// <summary>How long one input was fed in a step, and with which quality.</summary>
    public struct AwarenessInputStep
    {
        /// <summary>Seconds of the step the input was active (a stimulus counts from its time, for the model's timeout or until the next one).</summary>
        public float Seconds;

        /// <summary>0..1.</summary>
        public float Quality;
    }

    /// <summary>
    /// One step of an entry, from <c>Now - Dt</c> to <c>Now</c>: the seconds without any input before and after the active part, and every input's
    /// active seconds and quality. A model integrates rates over these seconds, so the result does not depend on how often it is ticked.
    /// </summary>
    public struct AwarenessStep
    {
        public float Now;
        public float Dt;

        /// <summary>Seconds with no input at the start of the step (the stimulus began inside it) and at its end (it stopped inside it); all of it when nothing was active.</summary>
        public float PassiveBefore;

        public float PassiveAfter;

        public AwarenessInputStep Vision;
        public AwarenessInputStep Light;
        public AwarenessInputStep Beam;
        public AwarenessInputStep Hearing;

        public readonly bool AnyActive => Vision.Seconds > 0f || Light.Seconds > 0f || Beam.Seconds > 0f || Hearing.Seconds > 0f;

        public readonly AwarenessInputStep Get(AwarenessInput input) => input switch
        {
            AwarenessInput.Vision => Vision,
            AwarenessInput.Light => Light,
            AwarenessInput.Beam => Beam,
            AwarenessInput.Hearing => Hearing,
            _ => default,
        };
    }

    /// <summary>
    /// The shared part of the shipped models: the per-source entries (a pre-sized list and dictionary, nothing allocated after warm-up), stimulus
    /// windows, stages with hysteresis and their events, <see cref="Set"/> / <see cref="Forget"/> / <see cref="Clear"/>. A model only says how much
    /// an input raises the meter per second (<see cref="Advance"/>), how long and how fast it falls (<see cref="HoldSeconds"/>,
    /// <see cref="DrainPerSecond"/>) and which inputs it listens to (<see cref="Accepts"/>).
    /// <para>
    /// Time: a stimulus is a sample, so it counts from its <c>Time</c> for <see cref="StimulusTimeout"/> seconds or until the next one of its source
    /// replaces it (a sense that reports every 0.1 s keeps the input going; one that stops ends it within the timeout). Every tick integrates the
    /// part of that window inside its step, a part that was already over when the stimulus arrived is added at once, so the meter at a given time is
    /// the same at 30 and at 144 ticks per second.
    /// </para>
    /// </summary>
    [Serializable]
    public abstract class AwarenessModelBase : IAwarenessModel
    {
        [Tooltip("How long a stimulus counts when no newer one of its source arrives, seconds. Keep it above the senses' scan / sample interval (Vision Viewer 'Scan Interval', Noise Listener 'Sample Interval') plus a frame or two.")]
        [SerializeField, Min(0.01f)] private float _stimulusTimeout = 0.3f;

        [Tooltip("Hearing: dB above the listener's threshold that count as a full-strength noise (the quality of a noise is clamp01(dB above threshold / this) x salience).")]
        [SerializeField, Min(1f)] private float _hearingDbScale = 30f;

        [Tooltip("Values (ascending, 0..1) that start stage 1, 2, 3... A source reaching one raises StageChanged.")]
        [SerializeField] private float[] _stageThresholds;

        [Tooltip("A stage ends when the value is this far below its threshold (0 = right at it). Hysteresis of 1 keeps a stage until the meter is empty.")]
        [SerializeField, Range(0f, 1f)] private float _stageHysteresis;

        [Tooltip("Names of stages 1, 2, 3... (HUD, debugger). Missing names read 'Stage n'; stage 0 is 'Unaware'.")]
        [SerializeField] private string[] _stageNames;

        [Tooltip("Sources the model has room for before its list and dictionary grow (one allocation each, once).")]
        [SerializeField, Min(1)] private int _initialCapacity = 16;

        // The entries live in an array and are changed in place through refs: a copy of an entry (about 270 bytes) is what the hot paths avoid.
        [NonSerialized] private AwarenessEntry[] _items;
        [NonSerialized] private int _count;
        [NonSerialized] private EntryView _view;
        [NonSerialized] private Dictionary<UnityEngine.Object, int> _index;
        [NonSerialized] private List<AwarenessChange> _pending;
        [NonSerialized] private AwarenessStep _step; // reused: the hot paths pass it by reference instead of copying it around
        [NonSerialized] private bool _dispatching;
        [NonSerialized] private bool _ticked;
        [NonSerialized] private float _lastNow;

        protected AwarenessModelBase(float[] stageThresholds, float stageHysteresis, string[] stageNames)
        {
            _stageThresholds = stageThresholds;
            _stageHysteresis = stageHysteresis;
            _stageNames = stageNames;
        }

        // ---- settings --------------------------------------------------------------------------------------------------------------------

        public float StimulusTimeout
        {
            get => _stimulusTimeout;
            set => _stimulusTimeout = Mathf.Max(0.01f, value);
        }

        public float HearingDbScale
        {
            get => _hearingDbScale;
            set => _hearingDbScale = Mathf.Max(1f, value);
        }

        /// <summary>A stage ends when the value is this far below its threshold (see the field's tooltip).</summary>
        public float StageHysteresis
        {
            get => _stageHysteresis;
            set => _stageHysteresis = Mathf.Clamp01(value);
        }

        /// <summary>Ascending thresholds. Changing them takes effect at the next change of a value.</summary>
        public void SetStages(float[] thresholds, string[] names = null)
        {
            _stageThresholds = thresholds;
            _stageNames = names;
        }

        // ---- what a model decides --------------------------------------------------------------------------------------------------------

        /// <summary>Seconds a value is kept after the last input before it starts to fall.</summary>
        protected abstract float HoldSeconds { get; }

        /// <summary>How fast a value falls after the hold, per second (0 = it never falls).</summary>
        protected abstract float DrainPerSecond { get; }

        /// <summary>The value never falls below this (and new entries start at it).</summary>
        protected virtual float Floor => 0f;

        /// <summary>False for an input the model ignores (no entry is made for it).</summary>
        protected abstract bool Accepts(AwarenessInput input);

        /// <summary>Raise of a one-time input (an object noticed), 0..1; 0 = none.</summary>
        protected virtual float OneShotGain(AwarenessInput input) => 0f;

        /// <summary>
        /// Moves an entry through one step: <see cref="Decay"/> by <c>step.PassiveBefore</c>, <see cref="Raise"/> by the rate of each input times its
        /// seconds, <see cref="Decay"/> by <c>step.PassiveAfter</c>. May also use <see cref="AwarenessEntry.Panic"/>.
        /// </summary>
        protected abstract void Advance(ref AwarenessEntry entry, in AwarenessStep step);

        /// <summary>Raises the value (clamped to 1) and starts the hold again. Call it only for real input.</summary>
        protected void Raise(ref AwarenessEntry entry, float amount)
        {
            if (amount <= 0f)
                return;
            entry.Value = Mathf.Min(1f, entry.Value + amount);
            entry.HoldRemaining = HoldSeconds;
        }

        /// <summary>Lets <paramref name="seconds"/> without input pass: the hold runs down first, then the value falls by <see cref="DrainPerSecond"/> (never below <see cref="Floor"/>).</summary>
        protected void Decay(ref AwarenessEntry entry, float seconds)
        {
            if (seconds <= 0f)
                return;
            float held = Mathf.Min(entry.HoldRemaining, seconds);
            entry.HoldRemaining -= held;
            seconds -= held;
            float drain = DrainPerSecond;
            if (seconds > 0f && drain > 0f)
                entry.Value = Mathf.Max(Floor, entry.Value - drain * seconds);
        }

        /// <summary>The stage of an entry from its value (the previous stage is <c>entry.Stage</c>: hysteresis keeps it). Override for stages that do not come from the value alone.</summary>
        protected virtual int EvaluateStage(in AwarenessEntry entry)
        {
            float[] thresholds = _stageThresholds;
            int count = thresholds != null ? thresholds.Length : 0;
            int stage = Mathf.Min(entry.Stage, count);
            while (stage < count && entry.Value >= thresholds[stage])
                stage++;
            while (stage > 0)
            {
                float down = thresholds[stage - 1] - _stageHysteresis;
                bool below = down > 0f ? entry.Value < down : entry.Value <= 0f;
                if (!below)
                    break;
                stage--;
            }

            return stage;
        }

        /// <summary>True when the entry has nothing left (value at 0, no panic, no input window still open): it is dropped. A model with another notion of "nothing" overrides it.</summary>
        protected virtual bool IsEmpty(in AwarenessEntry entry) => entry.Value <= 0f && entry.Panic <= 0f;

        // ---- IAwarenessModel -------------------------------------------------------------------------------------------------------------

        public int Count => _count;

        public IReadOnlyList<AwarenessEntry> Entries
        {
            get
            {
                EnsureStore();
                return _view;
            }
        }

        public float Highest
        {
            get
            {
                float highest = 0f;
                for (int i = 0; i < _count; i++)
                    highest = Mathf.Max(highest, _items[i].Value);
                return highest;
            }
        }

        public int HighestStage
        {
            get
            {
                int highest = 0;
                for (int i = 0; i < _count; i++)
                    highest = Mathf.Max(highest, _items[i].Stage);
                return highest;
            }
        }

        public IReadOnlyList<float> StageThresholds => _stageThresholds ?? Array.Empty<float>();

        /// <summary>The thresholds as the array itself (null when none): for a model's own per-tick code, which must not go through the list interface.</summary>
        protected float[] StageThresholdArray => _stageThresholds;

        public virtual int StageCount => _stageThresholds != null ? _stageThresholds.Length : 0;

        public virtual string StageName(int stage)
        {
            if (stage <= 0)
                return "Unaware";
            if (_stageNames != null && stage <= _stageNames.Length && !string.IsNullOrEmpty(_stageNames[stage - 1]))
                return _stageNames[stage - 1];
            return "Stage " + stage;
        }

        public event Action<AwarenessChange> StageChanged;

        public bool TryGet(UnityEngine.Object source, out AwarenessEntry entry)
        {
            if (!ReferenceEquals(source, null) && _index != null && _index.TryGetValue(source, out int i))
            {
                entry = _items[i];
                return true;
            }

            entry = default;
            return false;
        }

        public bool TryGetHighest(out AwarenessEntry entry)
        {
            entry = default;
            if (_count == 0)
                return false;
            int best = 0;
            for (int i = 1; i < _count; i++)
            {
                if (_items[i].Value > _items[best].Value)
                    best = i;
            }

            entry = _items[best];
            return true;
        }

        public void Receive(in Stimulus stimulus)
        {
            AwarenessInput input = InputOf(in stimulus);
            if (input == AwarenessInput.None || !Accepts(input))
                return;

            float oneShot = 0f;
            if (input == AwarenessInput.Object)
            {
                oneShot = OneShotGain(input);
                if (oneShot <= 0f)
                    return;
            }

            EnsureStore();
            UnityEngine.Object key = StimulusSources.KeyOf(in stimulus);
            float time = stimulus.Time > 0f ? stimulus.Time : _lastNow;
            int index = FindOrAdd(key);
            ref AwarenessEntry entry = ref _items[index];

            entry.LastSense = stimulus.Sense;
            entry.LastKind = KindOf(in stimulus);
            entry.LastStrength = stimulus.Strength;
            entry.LastSalience = stimulus.Salience;
            entry.LastStimulusTime = time;
            entry.Position = stimulus.Position;
            if (stimulus.Instigator != null)
                entry.Instigator = stimulus.Instigator;
            if (stimulus.Faction != null)
                entry.Faction = stimulus.Faction;
            if (stimulus.Category != null)
                entry.Category = stimulus.Category;

            if (input == AwarenessInput.Object)
            {
                Raise(ref entry, oneShot);
                entry.Phase = AwarenessPhase.Holding;
            }
            else
            {
                Feed(ref entry, input, QualityOf(input, in stimulus), time);
                entry.Phase = AwarenessPhase.Rising;
            }

            Settle(ref entry);
            Dispatch();
        }

        public void Tick(float now, float dt)
        {
            EnsureStore();
            if (dt < 0f)
                dt = 0f;
            float t1 = now;
            float t0 = now - dt;
            _lastNow = now;
            _ticked = true;

            // Backwards: removing swaps the last (already moved) entry into the hole.
            for (int i = _count - 1; i >= 0; i--)
            {
                ref AwarenessEntry entry = ref _items[i];
                if (entry.Source == null)
                {
                    DropWithEvent(i); // destroyed
                    continue;
                }

                BuildStep(in entry, t0, t1);
                Advance(ref entry, in _step);
                Settle(ref entry);
                entry.Phase = PhaseOf(in entry, in _step);
                if (IsEmpty(in entry) && !HasOpenWindow(in entry, t1))
                    DropWithEvent(i);
            }

            Dispatch();
        }

        /// <summary>Lets a model change one entry in place (for a model's own commands such as <see cref="StagedMeter.ResetPanic"/>): stages and events follow. False when the source has no entry.</summary>
        protected bool TryEdit(UnityEngine.Object source, EntryEdit edit)
        {
            if (ReferenceEquals(source, null) || _index == null || !_index.TryGetValue(source, out int index))
                return false;
            ref AwarenessEntry entry = ref _items[index];
            edit(ref entry);
            Settle(ref entry);
            Dispatch();
            return true;
        }

        protected delegate void EntryEdit(ref AwarenessEntry entry);

        public void Set(UnityEngine.Object source, float value)
        {
            EnsureStore();
            UnityEngine.Object key = ReferenceEquals(source, null) ? StimulusSources.Unknown : source;
            int index = FindOrAdd(key);
            ref AwarenessEntry entry = ref _items[index];
            entry.Value = Mathf.Clamp01(value);
            entry.HoldRemaining = HoldSeconds;
            entry.Phase = AwarenessPhase.Holding;
            if (entry.LastStimulusTime <= 0f)
                entry.LastStimulusTime = _lastNow;
            Settle(ref entry);
            Dispatch();
        }

        public bool Forget(UnityEngine.Object source)
        {
            if (ReferenceEquals(source, null) || _index == null || !_index.TryGetValue(source, out int index))
                return false;
            DropWithEvent(index);
            Dispatch();
            return true;
        }

        public void Clear()
        {
            if (_items == null)
                return;
            for (int i = _count - 1; i >= 0; i--)
                DropWithEvent(i);
            Dispatch();
        }

        // ---- internals -------------------------------------------------------------------------------------------------------------------

        /// <summary>Makes the lists (one allocation each). Called when the component enables, so the first stimulus allocates nothing.</summary>
        public virtual void Prepare() => EnsureStore();

        private void EnsureStore()
        {
            if (_items != null)
                return;
            int capacity = Mathf.Max(1, _initialCapacity);
            _items = new AwarenessEntry[capacity];
            _index = new Dictionary<UnityEngine.Object, int>(capacity);
            _pending = new List<AwarenessChange>(8);
            _view = new EntryView(this);
        }

        private int FindOrAdd(UnityEngine.Object key)
        {
            if (_index.TryGetValue(key, out int existing))
                return existing;

            if (_count == _items.Length)
                Array.Resize(ref _items, _count * 2); // past the initial capacity: once per doubling
            int index = _count++;
            _items[index] = default;
            _items[index].Source = key;
            _items[index].Value = Floor;
            _index.Add(key, index);
            return index;
        }

        /// <summary>Removes an entry (swap with the last), announcing the end of its stage first.</summary>
        private void DropWithEvent(int index)
        {
            ref AwarenessEntry entry = ref _items[index];
            if (entry.Stage != 0)
                _pending.Add(new AwarenessChange(entry.Source, entry.Stage, 0, 0f, 0f, _lastNow));

            _index.Remove(entry.Source);
            int last = _count - 1;
            if (index != last)
            {
                Array.Copy(_items, last, _items, index, 1);
                _index[_items[index].Source] = index;
            }

            _items[last] = default;
            _count--;
        }

        /// <summary>Clamps the value to its floor, finds the stage and queues its event.</summary>
        private void Settle(ref AwarenessEntry entry)
        {
            float floor = Floor;
            entry.Value = Mathf.Clamp(entry.Value, floor, 1f);
            int stage = EvaluateStage(in entry);
            if (stage == entry.Stage)
                return;
            int previous = entry.Stage;
            entry.Stage = stage;
            _pending.Add(new AwarenessChange(entry.Source, previous, stage, entry.Value, entry.Panic, _lastNow));
        }

        private void Dispatch()
        {
            if (_dispatching)
                return; // the loop below picks up what a handler queued
            _dispatching = true;
            try
            {
                // A handler may call Forget / Set (queues more): the count is read every round.
                for (int i = 0; i < _pending.Count; i++)
                {
                    AwarenessChange change = _pending[i];
                    StageChanged?.Invoke(change);
                }
            }
            finally
            {
                _pending.Clear();
                _dispatching = false;
            }
        }

        private AwarenessPhase PhaseOf(in AwarenessEntry entry, in AwarenessStep step)
        {
            if (step.AnyActive && step.PassiveAfter <= 1e-5f)
                return AwarenessPhase.Rising;
            if (entry.Value <= Floor && entry.Panic <= 0f && !step.AnyActive)
                return AwarenessPhase.Idle;
            if (entry.HoldRemaining > 0f || DrainPerSecond <= 0f || step.AnyActive)
                return AwarenessPhase.Holding;
            return AwarenessPhase.Draining;
        }

        // ---- stimuli -> windows ----------------------------------------------------------------------------------------------------------

        private static StimulusKind KindOf(in Stimulus stimulus)
        {
            if (stimulus.Kind != StimulusKind.Unspecified)
                return stimulus.Kind;
            return stimulus.Sense switch
            {
                StimulusSense.Vision => StimulusKind.Seen,
                StimulusSense.Hearing => StimulusKind.Heard,
                _ => StimulusKind.Unspecified,
            };
        }

        /// <summary>Which input a stimulus feeds (none for the sense Other without a kind).</summary>
        public static AwarenessInput InputOf(in Stimulus stimulus) => KindOf(in stimulus) switch
        {
            StimulusKind.Seen => AwarenessInput.Vision,
            StimulusKind.ObjectNoticed => AwarenessInput.Object,
            StimulusKind.LightSeen => AwarenessInput.Light,
            StimulusKind.LitByBeam => AwarenessInput.Beam,
            StimulusKind.Heard => AwarenessInput.Hearing,
            _ => AwarenessInput.None,
        };

        /// <summary>0..1: clarity for the vision inputs, <c>clamp01(dB above threshold / dbScale) x clamp01(salience)</c> for hearing.</summary>
        private float QualityOf(AwarenessInput input, in Stimulus stimulus) =>
            StimulusQuality.Of(input, in stimulus, _hearingDbScale);

        private static ref AwarenessChannel ChannelOf(ref AwarenessEntry entry, AwarenessInput input)
        {
            switch (input)
            {
                case AwarenessInput.Light:
                    return ref entry.Light;
                case AwarenessInput.Beam:
                    return ref entry.Beam;
                case AwarenessInput.Hearing:
                    return ref entry.Hearing;
                default:
                    return ref entry.Vision;
            }
        }

        /// <summary>
        /// Opens or extends the input window of a stimulus. A new window that began before the last tick (the stimulus arrived a frame late) is
        /// integrated for that part at once, so nothing is lost to the order of the world's and the model's updates.
        /// </summary>
        private void Feed(ref AwarenessEntry entry, AwarenessInput input, float quality, float time)
        {
            ref AwarenessChannel channel = ref ChannelOf(ref entry, input);
            float cursor = _ticked ? _lastNow : time; // integrated up to here
            float until = time + _stimulusTimeout;

            if (channel.Quality > 0f && channel.Until > cursor)
            {
                // The previous stimulus still has time to run: the new value takes over, the window grows.
                channel.Quality = channel.SampleTime == time ? Mathf.Max(channel.Quality, quality) : quality;
                channel.SampleTime = time;
                if (until > channel.Until)
                    channel.Until = until;
                return;
            }

            // A late stimulus whose time falls inside the previous window (already integrated up to its end): only the part after it is new.
            float start = channel.Quality > 0f && channel.Until > time ? channel.Until : time;
            channel.Quality = quality;
            channel.SampleTime = time;
            channel.From = time;
            channel.Until = until;
            float lag = Mathf.Min(cursor, until) - start;
            if (lag <= 0f || quality <= 0f)
                return;

            channel.From = cursor;
            _step = default;
            _step.Now = cursor;
            _step.Dt = lag;
            switch (input)
            {
                case AwarenessInput.Light:
                    _step.Light.Seconds = lag;
                    _step.Light.Quality = quality;
                    break;
                case AwarenessInput.Beam:
                    _step.Beam.Seconds = lag;
                    _step.Beam.Quality = quality;
                    break;
                case AwarenessInput.Hearing:
                    _step.Hearing.Seconds = lag;
                    _step.Hearing.Quality = quality;
                    break;
                default:
                    _step.Vision.Seconds = lag;
                    _step.Vision.Quality = quality;
                    break;
            }

            Advance(ref entry, in _step);
        }

        /// <summary>Fills <see cref="_step"/> for one entry (nothing is returned or copied).</summary>
        private void BuildStep(in AwarenessEntry entry, float t0, float t1)
        {
            _step = default;
            _step.Now = t1;
            _step.Dt = t1 - t0;
            float start = float.MaxValue;
            float end = float.MinValue;
            Overlap(in entry.Vision, t0, t1, ref _step.Vision, ref start, ref end);
            Overlap(in entry.Light, t0, t1, ref _step.Light, ref start, ref end);
            Overlap(in entry.Beam, t0, t1, ref _step.Beam, ref start, ref end);
            Overlap(in entry.Hearing, t0, t1, ref _step.Hearing, ref start, ref end);
            if (start == float.MaxValue)
            {
                _step.PassiveAfter = _step.Dt;
            }
            else
            {
                _step.PassiveBefore = Mathf.Max(0f, start - t0);
                _step.PassiveAfter = Mathf.Max(0f, t1 - end);
            }
        }

        private static void Overlap(in AwarenessChannel channel, float t0, float t1, ref AwarenessInputStep result, ref float start, ref float end)
        {
            if (channel.Quality <= 0f)
                return;
            float a = Mathf.Max(t0, channel.From);
            float b = Mathf.Min(t1, channel.Until);
            if (b <= a)
                return;
            start = Mathf.Min(start, a);
            end = Mathf.Max(end, b);
            result.Seconds = b - a;
            result.Quality = channel.Quality;
        }

        private static bool HasOpenWindow(in AwarenessEntry entry, float now) =>
            (entry.Vision.Quality > 0f && entry.Vision.Until > now)
            || (entry.Light.Quality > 0f && entry.Light.Until > now)
            || (entry.Beam.Quality > 0f && entry.Beam.Until > now)
            || (entry.Hearing.Quality > 0f && entry.Hearing.Until > now);

        /// <summary>The entries as a read-only list (one object per model). Indexing copies an entry; walk it with a for loop, not foreach.</summary>
        private sealed class EntryView : IReadOnlyList<AwarenessEntry>
        {
            private readonly AwarenessModelBase _owner;

            public EntryView(AwarenessModelBase owner) => _owner = owner;

            public int Count => _owner._count;

            public AwarenessEntry this[int index]
            {
                get
                {
                    if ((uint)index >= (uint)_owner._count)
                        throw new ArgumentOutOfRangeException(nameof(index));
                    return _owner._items[index];
                }
            }

            public IEnumerator<AwarenessEntry> GetEnumerator()
            {
                for (int i = 0; i < _owner._count; i++)
                    yield return _owner._items[i];
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}
