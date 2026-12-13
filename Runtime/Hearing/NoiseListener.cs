using System;
using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    public enum SenseState
    {
        Awake,

        /// <summary>Threshold plus <see cref="NoiseListener.AsleepExtraDb"/>: only loud noises get through.</summary>
        Asleep,

        /// <summary>Incapacitated: hears nothing, is not sampled and does not make fills bigger.</summary>
        Deaf,
    }

    /// <summary>
    /// Lightweight ears (design 6.6). Every <see cref="SampleInterval"/> (staggered per listener) it asks the <see cref="HearingWorld"/>
    /// which active noises reach its ear and keeps them in <see cref="Heard"/>, loudest first. It reports everything it hears; what that
    /// means is for the game or an awareness layer, fed through <see cref="NoiseStarted"/>, <see cref="NoiseEnded"/> and an optional
    /// <see cref="IStimulusSink"/>.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Noise Listener")]
    public sealed class NoiseListener : MonoBehaviour
    {
        public const float DefaultMaskingMarginDb = 10f;

        /// <summary>Default sleep penalty, dB (calibrated in the believability presets: a footstep 3 m away must not wake a sleeper).</summary>
        public const float DefaultAsleepExtraDb = 30f;

        private static readonly List<NoiseListener> Enabled = new();

        [Tooltip("Quietest level this listener hears, dB. Senses used Low 40, Medium 20, High 5, Perfect 0.")]
        [SerializeField] private float _thresholdDb = 20f;

        [SerializeField] private Vector3 _earOffset = new(0f, 1.5f, 0f);

        [Tooltip("Awake hears normally. Asleep adds the extra threshold below. Deaf hears nothing and costs nothing.")]
        [SerializeField] private SenseState _state = SenseState.Awake;

        [Tooltip("Added to the threshold while asleep, dB. 30 on a 20 dB threshold gives 50 dB, about what wakes a sleeper (WHO: 40-55 dBA).")]
        [SerializeField, Min(0f)] private float _asleepExtraDb = DefaultAsleepExtraDb;

        [Tooltip("A continuous noise at the ear (a generator) hides everything quieter than itself minus this margin, dB.")]
        [SerializeField, Min(0f)] private float _maskingMarginDb = DefaultMaskingMarginDb;

        [Tooltip("Events of these factions are skipped (cheap culling; relevance is the game's job), unless their category is listed below. Up to 64 factions.")]
        [SerializeField] private List<Faction> _ignoredFactions = new();

        [Tooltip("Categories heard even from an ignored faction (an AI ignores its own footsteps but still hears its shout). Up to 64 categories.")]
        [SerializeField] private List<NoiseCategory> _alwaysHearCategories = new();

        [Tooltip("Seconds between samples, 0 = every frame. Each listener starts at its own offset so samples spread over frames.")]
        [SerializeField, Min(0f)] private float _sampleInterval;

        [Tooltip("Optional: receives every heard noise as a stimulus on every sample (an awareness model).")]
        [SerializeReference] private IStimulusSink _sink;

        [Tooltip("Listener field (design 6.8): Auto follows the world's setting, Always keeps one even above the world's listener limit, " +
                 "Never hears every noise through the noises' own fills.")]
        [SerializeField] private ListenerFieldOverride _listenerField = ListenerFieldOverride.Auto;

        [Tooltip("How far off, in metres, the perceived position of a noise is when it is only just above the threshold (0 = exact). It shrinks to 0 as the noise gets louder (see the fade below).")]
        [SerializeField, Min(0f)] private float _positionErrorAtThreshold = 2f;

        [Tooltip("The error is gone once a noise is this many dB above the effective threshold when first heard; in between it shrinks linearly.")]
        [SerializeField, Min(0f)] private float _positionErrorFadeDb = 15f;

        [SerializeField] private bool _drawDebug = true;

        private readonly List<HeardNoise> _heard = new();
        private readonly PerceivedCache _perceivedCache = new();
        private readonly Dictionary<int, float> _firstHeard = new();
        private readonly List<int> _staleKeys = new();
        private HashSet<int> _heardIds = new();
        private HashSet<int> _scratchIds = new();
        private readonly List<int> _endedIds = new();
        private int _prunedVersion = -1;
        private bool _phaseSet;
        private bool _registered;
        private float _nextSample;
        private static readonly Comparison<HeardNoise> Louder = (a, b) => b.LevelDb.CompareTo(a.LevelDb);

        /// <summary>A noise this listener did not hear in the previous sample is heard now (once per event while it stays audible).</summary>
        public event Action<HeardNoise> NoiseStarted;

        /// <summary>A noise heard in the previous sample is no longer heard (over, out of reach, masked, or this listener went deaf).</summary>
        public event Action<int> NoiseEnded;

        public static IReadOnlyList<NoiseListener> All => Enabled;

        /// <summary>
        /// Goes up whenever the set of listeners or anything that decides what they can hear changes (enabled, threshold, state, sleep
        /// penalty, ignored factions, always-heard categories). The world re-checks its continuous noises only then.
        /// </summary>
        public static int ListenersVersion { get; private set; }

        public float ThresholdDb
        {
            get => _thresholdDb;
            set
            {
                if (_thresholdDb != value)
                    ListenersVersion++;
                _thresholdDb = value;
            }
        }
        public Vector3 EarPosition => transform.position + _earOffset;
        public IReadOnlyList<HeardNoise> Heard => _heard;
        public bool HearsAnything => _heard.Count > 0;

        public float AsleepExtraDb
        {
            get => _asleepExtraDb;
            set
            {
                ListenersVersion++;
                _asleepExtraDb = Mathf.Max(0f, value);
            }
        }
        public float MaskingMarginDb { get => _maskingMarginDb; set => _maskingMarginDb = Mathf.Max(0f, value); }

        /// <summary>
        /// Perceived-position error of a noise just above the threshold, metres (0 = exact). When a noise is first heard its perceived position
        /// is moved by a random horizontal vector of at most <c>error * (1 - clamp01(margin / <see cref="PositionErrorFadeDb"/>))</c>, margin
        /// being the dB above the effective threshold then; the offset stays the same for the life of the event.
        /// </summary>
        public float PositionErrorAtThreshold { get => _positionErrorAtThreshold; set => _positionErrorAtThreshold = Mathf.Max(0f, value); }

        /// <summary>Margin above the threshold, dB, at which the perceived-position error has faded to nothing.</summary>
        public float PositionErrorFadeDb { get => _positionErrorFadeDb; set => _positionErrorFadeDb = Mathf.Max(0f, value); }

        /// <summary>
        /// Seed of this listener's position errors (with the event id it decides the offset). Defaults to a number from the order listeners
        /// were first used in, so it is repeatable for a scripted run; set it to pin it. No global random state is used.
        /// </summary>
        public uint PositionErrorSeed
        {
            get
            {
                if (_errorSeed == 0)
                    _errorSeed = ++_nextErrorSeed;
                return _errorSeed;
            }
            set => _errorSeed = value;
        }

        private uint _errorSeed;
        private static uint _nextErrorSeed;

        public float SampleInterval
        {
            get => _sampleInterval;
            set
            {
                _sampleInterval = Mathf.Max(0f, value);
                _phaseSet = false;
            }
        }

        /// <summary>Optional receiver of every heard noise on every sample.</summary>
        public IStimulusSink Sink { get => _sink; set => _sink = value; }

        public IReadOnlyList<Faction> IgnoredFactions => _ignoredFactions;
        public IReadOnlyList<NoiseCategory> AlwaysHearCategories => _alwaysHearCategories;

        /// <summary>
        /// Whether this listener keeps a listener field (one fill from its ear that every noise near it is looked up in, design 6.8):
        /// Auto follows <see cref="HearingWorld.ListenerFields"/>, Always ignores the world's listener limit (not <c>Off</c>), Never opts out.
        /// </summary>
        public ListenerFieldOverride ListenerField
        {
            get => _listenerField;
            set
            {
                if (_listenerField == value)
                    return;
                _listenerField = value;
                ListenersVersion++;
            }
        }

        /// <summary>How many samples this listener has taken (for tests and tools).</summary>
        public int SamplesTaken { get; private set; }

        /// <summary>
        /// Awake, Asleep or Deaf. Going deaf clears <see cref="Heard"/> at once (and ends what was heard); going back to awake or asleep
        /// is picked up by the next sample.
        /// </summary>
        public SenseState State
        {
            get => _state;
            set
            {
                if (_state == value)
                    return;

                _state = value;
                ListenersVersion++;
                if (value == SenseState.Deaf)
                    EndEverything(true);
            }
        }

        public bool IsDeaf => _state == SenseState.Deaf;

        /// <summary>The threshold of the listener's own ear now: <see cref="ThresholdDb"/> plus the sleep penalty (masking comes on top, per noise).</summary>
        public float EffectiveThresholdDb => _thresholdDb + (_state == SenseState.Asleep ? _asleepExtraDb : 0f);

        /// <summary>The loudest heard noise, if any.</summary>
        public bool TryGetLoudest(out HeardNoise noise)
        {
            noise = default;
            if (_heard.Count == 0)
                return false;
            noise = _heard[0];
            return true;
        }

        /// <summary>Events of this faction are skipped, unless their category is always heard.</summary>
        public void IgnoreFaction(Faction faction)
        {
            if (faction == null || _ignoredFactions.Contains(faction))
                return;
            _ignoredFactions.Add(faction);
            ListenersVersion++;
        }

        public void StopIgnoringFaction(Faction faction)
        {
            if (_ignoredFactions.Remove(faction))
            {
                ListenersVersion++;
            }
        }

        /// <summary>This category is heard even from an ignored faction.</summary>
        public void AlwaysHear(NoiseCategory category)
        {
            if (category == null || _alwaysHearCategories.Contains(category))
                return;
            _alwaysHearCategories.Add(category);
            ListenersVersion++;
        }

        public void StopAlwaysHearing(NoiseCategory category)
        {
            if (_alwaysHearCategories.Remove(category))
            {
                ListenersVersion++;
            }
        }

        /// <summary>
        /// True when events of this faction and category are skipped (faction ignored, category not in the always-heard list). Compared by reference,
        /// like <see cref="StealthZone.Affects"/>: no 64-id limit and no stale bit when a destroyed asset's id is reused. A destroyed faction or
        /// category never matches. The masks the sampler job culls with are only a cheap first cut; this is the exact answer.
        /// </summary>
        internal bool Ignores(Faction faction, NoiseCategory category)
        {
            if (faction == null || !ListsFaction(faction))
                return false;
            if (category == null)
                return true;
            for (int i = 0; i < _alwaysHearCategories.Count; i++)
            {
                NoiseCategory listed = _alwaysHearCategories[i];
                if (listed != null && ReferenceEquals(listed, category))
                    return false;
            }

            return true;
        }

        private bool ListsFaction(Faction faction)
        {
            for (int i = 0; i < _ignoredFactions.Count; i++)
            {
                Faction listed = _ignoredFactions[i];
                if (listed != null && ReferenceEquals(listed, faction))
                    return true;
            }

            return false;
        }

        /// <summary>False for a deaf listener and for one that ignores this faction and category: it does not make a fill bigger.</summary>
        internal bool CanHear(Faction faction, NoiseCategory category) => _state != SenseState.Deaf && !Ignores(faction, category);

        /// <summary>
        /// Made again for every sample from the live listed assets (a destroyed one has no bit, so a reused id never filters an unrelated faction).
        /// It can only let too much through: a faction id above 64 has no bit (not culled), a listed category id above 64 matches every event
        /// category; <see cref="Ignores"/> decides.
        /// </summary>
        private void BuildMasks(out ulong ignored, out ulong always)
        {
            ignored = 0;
            for (int i = 0; i < _ignoredFactions.Count; i++)
            {
                Faction faction = _ignoredFactions[i];
                if (faction == null)
                    continue;
                int id = faction.Id;
                IdMask.WarnIfOver(id, faction);
                ignored |= IdMask.Bit(id);
            }

            always = 0;
            for (int i = 0; i < _alwaysHearCategories.Count; i++)
            {
                NoiseCategory category = _alwaysHearCategories[i];
                if (category == null)
                    continue;
                int id = category.Id;
                IdMask.WarnIfOver(id, category);
                always |= IdMask.Wide(id);
            }
        }

        private void OnValidate()
        {
            ListenersVersion++;
        }

        /// <summary>
        /// The lowest effective threshold of all enabled listeners that are not deaf (fills stop where nobody could hear), or the fallback.
        /// </summary>
        public static float LowestThreshold(float fallback)
        {
            if (Enabled.Count == 0)
                return fallback;

            float lowest = float.MaxValue;
            for (int i = 0; i < Enabled.Count; i++)
            {
                if (Enabled[i]._state != SenseState.Deaf)
                    lowest = Mathf.Min(lowest, Enabled[i].EffectiveThresholdDb);
            }

            return lowest == float.MaxValue ? fallback : lowest;
        }

        private void OnEnable() => Register();

        /// <summary>Adds this listener to <see cref="All"/> (OnEnable does it; edit-mode tests call it themselves).</summary>
        internal void Register()
        {
            if (Enabled.Contains(this))
                return;
            Enabled.Add(this);
            _registered = true;
            ListenersVersion++;
        }

        internal void Unregister()
        {
            _registered = false;
            if (Enabled.Remove(this))
                ListenersVersion++;
        }

        /// <summary>In <see cref="All"/> (enabled).</summary>
        internal bool IsRegistered => _registered;

        private void OnDisable()
        {
            Unregister();
            _heard.Clear();
            _heardIds.Clear();
            _perceivedCache.Clear();
            _firstHeard.Clear();
            _phaseSet = false;
        }

        private void OnDestroy() => _perceivedCache.Dispose();

        private void Update() => UpdateSampling();

        /// <summary>
        /// What Update does: samples when the interval is due (every call when <see cref="SampleInterval"/> is 0). The phase of the first
        /// sample is spread by instance id so listeners do not all sample in the same frame. Returns true when it sampled. With batched
        /// sampling (design 6.10) the world samples every due listener in one job from <see cref="HearingWorld.Tick"/>: this does nothing.
        /// </summary>
        internal bool UpdateSampling()
        {
            HearingWorld world = HearingWorld.Instance;
            if (world != null && world.IsBatchingSamples)
                return false;

            if (!IsDue(world != null ? world.Now : Time.time))
                return false;

            Refresh();
            return true;
        }

        /// <summary>
        /// True when this listener's sample interval has run out at <paramref name="now"/> (every call when it is 0); moves its next sample
        /// time on. The world's batched sampling asks this once per frame instead of <see cref="UpdateSampling"/>.
        /// </summary>
        internal bool IsDue(float now)
        {
            if (_sampleInterval > 0f)
            {
                if (!_phaseSet)
                {
                    _phaseSet = true;
                    _nextSample = now + StaggerPhase() * _sampleInterval;
                }

                if (now < _nextSample)
                    return false;

                // Stay on this listener's grid of sample times even after a long frame.
                _nextSample += (Mathf.Floor((now - _nextSample) / _sampleInterval) + 1f) * _sampleInterval;
            }

            return true;
        }

        /// <summary>0..1, fixed per listener (a hash of the instance id).</summary>
        internal float StaggerPhase() => Mathf.Min(0.999f, (uint)GetInstanceID() * 2654435761u / 4294967296f);

        /// <summary>Samples the world now, whatever the interval says (Update samples when it is due).</summary>
        public void Refresh()
        {
            SamplesTaken++;
            HearingWorld world = HearingWorld.Instance;
            if (world == null || _state == SenseState.Deaf)
            {
                EndEverything(true);
                return;
            }

            world.CollectBatchedSamples(); // a batch in flight reads the same caches and views: it is collected first
            world.Sample(MakeQuery(), _heard, _perceivedCache);
            _heard.Sort(Louder);
            ForgetEndedEvents(world);
            Notify();
        }

        /// <summary>What the world needs to sample this listener now.</summary>
        internal ListenerQuery MakeQuery()
        {
            BuildMasks(out ulong ignoredMask, out ulong alwaysMask);
            return new ListenerQuery
            {
                Ear = EarPosition,
                ThresholdDb = EffectiveThresholdDb,
                MaskingMarginDb = _maskingMarginDb,
                IgnoredFactions = ignoredMask,
                AlwaysHearCategories = alwaysMask,
                FirstHeard = _firstHeard,
                Listener = this,
                PositionErrorAtThreshold = _positionErrorAtThreshold,
                PositionErrorFadeDb = _positionErrorFadeDb,
                PositionErrorSeed = PositionErrorSeed,
            };
        }

        /// <summary>The perceived-position cache of this listener (the batched job reads it, the collector writes it).</summary>
        internal PerceivedCache Cache => _perceivedCache;

        /// <summary>When this listener first heard each event, for habituation (the world adds entries).</summary>
        internal Dictionary<int, float> FirstHeard => _firstHeard;

        /// <summary>Batched sampling: the list the world's collector writes this listener's hits into (cleared first).</summary>
        internal List<HeardNoise> BeginBatchResults()
        {
            _heard.Clear();
            return _heard;
        }

        /// <summary>Batched sampling: everything <see cref="Refresh"/> does after the world has filled <see cref="Heard"/>.</summary>
        internal void EndBatchResults(HearingWorld world)
        {
            SamplesTaken++;
            _heard.Sort(Louder);
            ForgetEndedEvents(world);
            Notify();
        }

        /// <summary>Raises NoiseStarted for new ids and NoiseEnded for ids that dropped out, then feeds the sink.</summary>
        private void Notify()
        {
            _scratchIds.Clear();
            for (int i = 0; i < _heard.Count; i++)
            {
                int id = _heard[i].EventId;
                _scratchIds.Add(id);
                if (!_heardIds.Contains(id))
                    NoiseStarted?.Invoke(_heard[i]);
            }

            if (_heardIds.Count > 0)
            {
                _endedIds.Clear();
                foreach (int id in _heardIds)
                {
                    if (!_scratchIds.Contains(id))
                        _endedIds.Add(id);
                }

                for (int i = 0; i < _endedIds.Count; i++)
                    NoiseEnded?.Invoke(_endedIds[i]);
            }

            (_heardIds, _scratchIds) = (_scratchIds, _heardIds);

            if (_sink != null)
            {
                for (int i = 0; i < _heard.Count; i++)
                    _sink.Receive(_heard[i].ToStimulus());
            }
        }

        /// <summary>Forgets what was heard (the sampler found nothing, or the listener is deaf); optionally tells subscribers each noise ended.</summary>
        private void EndEverything(bool notify)
        {
            _heard.Clear();
            if (_heardIds.Count == 0)
                return;

            _endedIds.Clear();
            foreach (int id in _heardIds)
                _endedIds.Add(id);
            _heardIds.Clear();
            if (!notify)
                return;
            for (int i = 0; i < _endedIds.Count; i++)
                NoiseEnded?.Invoke(_endedIds[i]);
        }

        private void ForgetEndedEvents(HearingWorld world)
        {
            if ((_perceivedCache.Count == 0 && _firstHeard.Count == 0) || _prunedVersion == world.EventsVersion)
                return;

            _prunedVersion = world.EventsVersion;
            _perceivedCache.RemoveInactive(world, _staleKeys);
            _staleKeys.Clear();
            foreach (int id in _firstHeard.Keys)
            {
                if (!world.IsActive(id))
                    _staleKeys.Add(id);
            }

            foreach (int id in _staleKeys)
                _firstHeard.Remove(id);
        }

        private void OnDrawGizmos()
        {
            if (!_drawDebug)
                return;

            Vector3 ear = EarPosition;
            Gizmos.color = _state == SenseState.Deaf ? Color.gray : _heard.Count > 0 ? Color.red : new Color(0.3f, 0.6f, 1f);
            Gizmos.DrawWireSphere(ear, 0.25f);

            foreach (HeardNoise noise in _heard)
            {
                Gizmos.color = Color.yellow;
                Gizmos.DrawLine(ear, noise.PerceivedPosition);
                Gizmos.DrawWireCube(noise.PerceivedPosition, Vector3.one * 0.3f);
                if (!noise.SourceInPlainLine)
                {
                    Gizmos.color = new Color(1f, 1f, 1f, 0.25f);
                    Gizmos.DrawLine(noise.PerceivedPosition, noise.ExactPosition);
                }
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Enabled.Clear();
            _nextErrorSeed = 0;
        }
    }
}
