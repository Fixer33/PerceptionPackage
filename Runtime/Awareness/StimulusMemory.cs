using System;
using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using Fixer33.Perception.Vision;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Fixer33.Perception.Awareness
{
    /// <summary>One remembered place: where a stimulus was, how strong, when. It fades linearly to nothing over its lifetime.</summary>
    public struct MemoryPoint
    {
        public Object Source;
        public Vector3 Position;

        /// <summary>0..1 when it was recorded (<see cref="StimulusQuality"/>: clarity, or the weighted loudness of a noise).</summary>
        public float Intensity;

        /// <summary>World time it was recorded.</summary>
        public float Time;

        /// <summary>Seconds until it is gone.</summary>
        public float Lifetime;

        public StimulusSense Sense;
        public StimulusKind Kind;

        public float Age(float now) => now - Time;

        /// <summary>1 when new, 0 when its lifetime is over.</summary>
        public float Remaining01(float now) => Lifetime <= 0f ? 0f : Mathf.Clamp01(1f - (now - Time) / Lifetime);

        /// <summary><see cref="Intensity"/> faded by the time that has passed.</summary>
        public float CurrentIntensity(float now) => Intensity * Remaining01(now);

        public bool IsExpired(float now) => now - Time >= Lifetime;
    }

    /// <summary>
    /// Fading memory of where things were perceived (design 9; CoopHorror's AI memory): a point per source when its stimuli have gone
    /// <see cref="RecordInterval"/> seconds since its last point, or it moved <see cref="RecordDistance"/> metres from it (so a standing target adds a point every
    /// half second, a running one every 2 m). Intensity is the stimulus' quality (clarity, or the loudness of a noise weighted by salience, never raw dB);
    /// a point is gone after its lifetime. Points live in a pre-sized ring buffer (<see cref="Capacity"/>, the oldest is overwritten): no allocation
    /// after the component enabled. Query the newest, the strongest or the nearest point, with or without a source. It is a sink: plug it into a viewer and a
    /// listener (<see cref="Plug()"/>, also on enable). Independent of <see cref="PerceptionAwareness"/>; the 3D heatmap on the hearing grid is later.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Stimulus Memory")]
    public sealed class StimulusMemory : MonoBehaviour, IStimulusSink
    {
        [Tooltip("Seconds between points of one source while it is perceived and standing still.")]
        [SerializeField, Min(0.01f)] private float _recordInterval = 0.5f;

        [Tooltip("A new point is also made when the source is this far from its last point, metres.")]
        [SerializeField, Min(0.01f)] private float _recordDistance = 2f;

        [Tooltip("Seconds a seen point lasts.")]
        [SerializeField, Min(0.1f)] private float _visionLifetime = 10f;

        [Tooltip("Seconds a heard point lasts.")]
        [SerializeField, Min(0.1f)] private float _hearingLifetime = 10f;

        [Tooltip("Hearing: dB above the listener's threshold that count as a full-strength noise (the intensity of a noise is clamp01(dB above threshold / this) x salience).")]
        [SerializeField, Min(1f)] private float _hearingDbScale = StimulusQuality.DefaultHearingDbScale;

        [Tooltip("Stimuli weaker than this (0..1) leave no point.")]
        [SerializeField, Range(0f, 1f)] private float _minIntensity = 0.02f;

        [Tooltip("Points the memory holds (a ring: the oldest is overwritten). Made when the component enables; changing it while playing allocates again.")]
        [SerializeField, Min(1)] private int _capacity = 64;

        [Tooltip("Plug this into the Vision Viewer and the Noise Listener on this GameObject when enabled.")]
        [SerializeField] private bool _plugOnEnable = true;

        [Tooltip("Draw the points as fading spheres in the Scene view while playing.")]
        [SerializeField] private bool _drawDebug;

        private struct LastRecord
        {
            public float Time;
            public Vector3 Position;
        }

        private static readonly List<StimulusMemory> Enabled = new();

        private MemoryPoint[] _ring;
        private int _head; // index of the oldest
        private int _count;

        // The last point of each source, in parallel arrays searched in a line (a handful of sources; no dictionary, no enumerator, no copies).
        private Object[] _lastKeys = new Object[16];
        private LastRecord[] _lastData = new LastRecord[16];
        private int _lastCount;

        private readonly List<VisionViewer> _viewers = new(2);
        private readonly List<NoiseListener> _listeners = new(2);
        private AwarenessClock _clock;
        private float _nextPrune;

        public static IReadOnlyList<StimulusMemory> All => Enabled;

        /// <summary>A point was recorded (a copy of it; nothing is passed when nobody listens).</summary>
        public event Action<MemoryPoint> Recorded;

        /// <summary>How many points have been recorded since the component was made (for tests and tools).</summary>
        public int RecordedCount { get; private set; }

        public float RecordInterval { get => _recordInterval; set => _recordInterval = Mathf.Max(0.01f, value); }
        public float RecordDistance { get => _recordDistance; set => _recordDistance = Mathf.Max(0.01f, value); }
        public float VisionLifetime { get => _visionLifetime; set => _visionLifetime = Mathf.Max(0.1f, value); }
        public float HearingLifetime { get => _hearingLifetime; set => _hearingLifetime = Mathf.Max(0.1f, value); }
        public float HearingDbScale { get => _hearingDbScale; set => _hearingDbScale = Mathf.Max(1f, value); }
        public float MinIntensity { get => _minIntensity; set => _minIntensity = Mathf.Clamp01(value); }
        public bool DrawDebug { get => _drawDebug; set => _drawDebug = value; }

        /// <summary>Size of the ring buffer. Setting it while playing makes a new one (allocates) and keeps the newest points that fit.</summary>
        public int Capacity
        {
            get => _ring != null ? _ring.Length : Mathf.Max(1, _capacity);
            set
            {
                _capacity = Mathf.Max(1, value);
                if (_ring != null && _ring.Length != _capacity)
                    Resize(_capacity);
            }
        }

        // ---- clock -----------------------------------------------------------------------------------------------------------------------

        /// <summary>The time points are aged on: <c>Time.time</c>, or a manual clock for tests. Stimuli carry the worlds' clock: keep them equal.</summary>
        public float Now => _clock.Now;

        public bool IsManualClock => _clock.IsManual;
        public void SetManualTime(float seconds) => _clock.SetManual(seconds);
        public void AdvanceManualTime(float seconds) => _clock.Advance(seconds);
        public void UseRealTime() => _clock.UseReal();

        // ---- recording -------------------------------------------------------------------------------------------------------------------

        /// <summary>A stimulus from a sense (or game code; time 0 = now): remembered when the source has none yet, or its last point is <see cref="RecordInterval"/> old or <see cref="RecordDistance"/> away.</summary>
        public void Receive(in Stimulus stimulus)
        {
            Prepare();
            AwarenessInput input = AwarenessModelBase.InputOf(in stimulus);
            if (input == AwarenessInput.None)
                return;

            float intensity = StimulusQuality.Of(input, in stimulus, _hearingDbScale);
            if (intensity < _minIntensity || intensity <= 0f)
                return;

            Object key = StimulusSources.KeyOf(in stimulus);
            float time = stimulus.Time > 0f ? stimulus.Time : Now;
            int last = FindLast(key);
            if (last >= 0 && input != AwarenessInput.Object)
            {
                ref LastRecord previous = ref _lastData[last];
                float dx = stimulus.Position.x - previous.Position.x;
                float dy = stimulus.Position.y - previous.Position.y;
                float dz = stimulus.Position.z - previous.Position.z;
                if (time - previous.Time < _recordInterval && dx * dx + dy * dy + dz * dz < _recordDistance * _recordDistance)
                    return;
            }

            if (last < 0)
                last = AddLast(key, time);
            ref LastRecord record = ref _lastData[last];
            record.Time = time;
            record.Position = stimulus.Position;

            ref MemoryPoint slot = ref NextSlot(time);
            slot.Source = key;
            slot.Position = stimulus.Position;
            slot.Intensity = intensity;
            slot.Time = time;
            slot.Lifetime = input == AwarenessInput.Hearing ? _hearingLifetime : _visionLifetime;
            slot.Sense = stimulus.Sense;
            slot.Kind = stimulus.Kind;
            RecordedCount++;
            if (Recorded != null)
                Recorded.Invoke(slot);
        }

        /// <summary>Records a point directly (the game saw something the senses did not report).</summary>
        public void Record(Object source, Vector3 position, float intensity, float lifetime)
        {
            Prepare();
            ref MemoryPoint slot = ref NextSlot(Now);
            slot.Source = source != null ? source : StimulusSources.Unknown;
            slot.Position = position;
            slot.Intensity = Mathf.Clamp01(intensity);
            slot.Time = Now;
            slot.Lifetime = Mathf.Max(0.01f, lifetime);
            slot.Sense = StimulusSense.Other;
            slot.Kind = StimulusKind.Unspecified;
            RecordedCount++;
            if (Recorded != null)
                Recorded.Invoke(slot);
        }

        /// <summary>The slot the next point is written into: expired points are dropped first, and when the ring is full the oldest point is overwritten.</summary>
        private ref MemoryPoint NextSlot(float now)
        {
            PruneExpired(now);
            int index;
            if (_count == _ring.Length)
            {
                index = _head;
                _head = (_head + 1) % _ring.Length;
            }
            else
            {
                index = (_head + _count) % _ring.Length;
                _count++;
            }

            _ring[index] = default;
            return ref _ring[index];
        }

        /// <summary>Drops the points that ran out at the oldest end of the ring, and (once a second) the per-source records that are older than any lifetime.</summary>
        private void PruneExpired(float now)
        {
            while (_count > 0 && _ring[_head].IsExpired(now))
            {
                _ring[_head] = default;
                _head = (_head + 1) % _ring.Length;
                _count--;
            }

            if (now >= _nextPrune)
            {
                _nextPrune = now + 1f;
                CompactLast(now);
            }
        }

        private int FindLast(Object key)
        {
            for (int i = 0; i < _lastCount; i++)
            {
                if (ReferenceEquals(_lastKeys[i], key))
                    return i;
            }

            return -1;
        }

        private int AddLast(Object key, float now)
        {
            if (_lastCount == _lastKeys.Length)
            {
                CompactLast(now);
                if (_lastCount == _lastKeys.Length)
                {
                    Array.Resize(ref _lastKeys, _lastCount * 2);
                    Array.Resize(ref _lastData, _lastCount * 2);
                }
            }

            _lastKeys[_lastCount] = key;
            _lastData[_lastCount] = default;
            return _lastCount++;
        }

        /// <summary>Drops the records of destroyed sources and of sources not perceived for longer than any lifetime.</summary>
        private void CompactLast(float now)
        {
            float oldest = now - Mathf.Max(_visionLifetime, _hearingLifetime);
            int kept = 0;
            for (int i = 0; i < _lastCount; i++)
            {
                if (_lastKeys[i] == null || _lastData[i].Time < oldest)
                    continue;
                if (kept != i)
                {
                    _lastKeys[kept] = _lastKeys[i];
                    _lastData[kept] = _lastData[i];
                }

                kept++;
            }

            for (int i = kept; i < _lastCount; i++)
                _lastKeys[i] = null;
            _lastCount = kept;
        }

        // ---- queries ---------------------------------------------------------------------------------------------------------------------

        /// <summary>Points that have not expired yet.</summary>
        public int Count
        {
            get
            {
                if (_ring == null)
                    return 0;
                PruneExpired(Now);
                int live = 0;
                float now = Now;
                for (int i = 0; i < _count; i++)
                {
                    if (!_ring[(_head + i) % _ring.Length].IsExpired(now))
                        live++;
                }

                return live;
            }
        }

        /// <summary>The most recent point (of <paramref name="source"/>, or of any when null); false when there is none.</summary>
        public bool TryGetNewest(out MemoryPoint point, Object source = null)
        {
            float now = Now;
            for (int i = _count - 1; i >= 0; i--)
            {
                ref MemoryPoint candidate = ref _ring[(_head + i) % _ring.Length];
                if (candidate.IsExpired(now) || (!ReferenceEquals(source, null) && !ReferenceEquals(candidate.Source, source)))
                    continue;
                point = candidate;
                return true;
            }

            point = default;
            return false;
        }

        /// <summary>The point with the highest faded intensity (of <paramref name="source"/>, or of any when null); false when there is none.</summary>
        public bool TryGetStrongest(out MemoryPoint point, Object source = null)
        {
            float now = Now;
            point = default;
            float best = 0f;
            bool found = false;
            for (int i = 0; i < _count; i++)
            {
                ref MemoryPoint candidate = ref _ring[(_head + i) % _ring.Length];
                if (candidate.IsExpired(now) || (!ReferenceEquals(source, null) && !ReferenceEquals(candidate.Source, source)))
                    continue;
                float intensity = candidate.CurrentIntensity(now);
                if (!found || intensity > best)
                {
                    best = intensity;
                    point = candidate;
                    found = true;
                }
            }

            return found;
        }

        /// <summary>The point nearest to <paramref name="position"/> within <paramref name="radius"/> (of <paramref name="source"/>, or of any when null); false when there is none.</summary>
        public bool TryGetNearest(Vector3 position, float radius, out MemoryPoint point, Object source = null)
        {
            float now = Now;
            point = default;
            float best = radius * radius;
            bool found = false;
            for (int i = 0; i < _count; i++)
            {
                ref MemoryPoint candidate = ref _ring[(_head + i) % _ring.Length];
                if (candidate.IsExpired(now) || (!ReferenceEquals(source, null) && !ReferenceEquals(candidate.Source, source)))
                    continue;
                float distance = (candidate.Position - position).sqrMagnitude;
                if (distance <= best)
                {
                    best = distance;
                    point = candidate;
                    found = true;
                }
            }

            return found;
        }

        /// <summary>Fills <paramref name="results"/> (cleared first, no allocation once it has room) with the points within <paramref name="radius"/> of <paramref name="position"/>, oldest first.</summary>
        public void GetNear(Vector3 position, float radius, List<MemoryPoint> results, Object source = null)
        {
            results.Clear();
            float now = Now;
            float limit = radius * radius;
            for (int i = 0; i < _count; i++)
            {
                ref MemoryPoint candidate = ref _ring[(_head + i) % _ring.Length];
                if (candidate.IsExpired(now) || (!ReferenceEquals(source, null) && !ReferenceEquals(candidate.Source, source)))
                    continue;
                if ((candidate.Position - position).sqrMagnitude <= limit)
                    results.Add(candidate);
            }
        }

        /// <summary>Fills <paramref name="results"/> (cleared first) with every live point, oldest first.</summary>
        public void GetAll(List<MemoryPoint> results, Object source = null) =>
            GetNear(Vector3.zero, float.MaxValue, results, source);

        /// <summary>Forgets the points and the record of one source. False when it had none.</summary>
        public bool Forget(Object source)
        {
            if (ReferenceEquals(source, null) || _ring == null)
                return false;
            bool removed = false;
            int last = FindLast(source);
            if (last >= 0)
            {
                removed = true;
                _lastKeys[last] = _lastKeys[_lastCount - 1];
                _lastData[last] = _lastData[_lastCount - 1];
                _lastKeys[_lastCount - 1] = null;
                _lastCount--;
            }

            int kept = 0;
            for (int i = 0; i < _count; i++)
            {
                int from = (_head + i) % _ring.Length;
                if (ReferenceEquals(_ring[from].Source, source))
                {
                    removed = true;
                    continue;
                }

                int to = (_head + kept) % _ring.Length;
                if (to != from)
                    _ring[to] = _ring[from];
                kept++;
            }

            for (int i = kept; i < _count; i++)
                _ring[(_head + i) % _ring.Length] = default;
            _count = kept;
            return removed;
        }

        public void Clear()
        {
            if (_ring == null)
                return;
            Array.Clear(_ring, 0, _ring.Length);
            _head = 0;
            _count = 0;
            Array.Clear(_lastKeys, 0, _lastCount);
            _lastCount = 0;
        }

        // ---- wiring and lifecycle --------------------------------------------------------------------------------------------------------

        /// <summary>Plugs this into the viewer and listener on this GameObject, keeping a sink that is there (see <see cref="StimulusSinks"/>). Returns how many were plugged.</summary>
        public int Plug()
        {
            int plugged = 0;
            if (TryGetComponent(out VisionViewer viewer) && Plug(viewer))
                plugged++;
            if (TryGetComponent(out NoiseListener listener) && Plug(listener))
                plugged++;
            return plugged;
        }

        public bool Plug(VisionViewer viewer)
        {
            if (viewer == null || _viewers.Contains(viewer))
                return false;
            StimulusSinks.Plug(viewer, this);
            _viewers.Add(viewer);
            return true;
        }

        public bool Plug(NoiseListener listener)
        {
            if (listener == null || _listeners.Contains(listener))
                return false;
            StimulusSinks.Plug(listener, this);
            _listeners.Add(listener);
            return true;
        }

        public void Unplug()
        {
            for (int i = 0; i < _viewers.Count; i++)
                StimulusSinks.Unplug(_viewers[i], this);
            for (int i = 0; i < _listeners.Count; i++)
                StimulusSinks.Unplug(_listeners[i], this);
            _viewers.Clear();
            _listeners.Clear();
        }

        /// <summary>Makes the ring buffer (one allocation). OnEnable does it, so recording allocates nothing.</summary>
        public void Prepare()
        {
            if (_ring == null)
                _ring = new MemoryPoint[Mathf.Max(1, _capacity)];
        }

        private void Resize(int capacity)
        {
            var bigger = new MemoryPoint[capacity];
            int keep = Mathf.Min(_count, capacity);
            for (int i = 0; i < keep; i++)
                bigger[i] = _ring[(_head + _count - keep + i) % _ring.Length];
            _ring = bigger;
            _head = 0;
            _count = keep;
        }

        private void OnEnable()
        {
            Prepare();
            if (!Enabled.Contains(this))
                Enabled.Add(this);
            if (_plugOnEnable)
                Plug();
        }

        private void OnDisable()
        {
            Unplug();
            Enabled.Remove(this);
            Clear();
        }

        private void Update() => PruneExpired(Now);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Enabled.Clear();

        private void OnDrawGizmos()
        {
            if (!_drawDebug || !Application.isPlaying || _ring == null)
                return;
            float now = Now;
            for (int i = 0; i < _count; i++)
            {
                MemoryPoint point = _ring[(_head + i) % _ring.Length];
                if (point.IsExpired(now))
                    continue;
                float fade = point.Remaining01(now);
                Gizmos.color = point.Sense == StimulusSense.Hearing
                    ? new Color(0.3f, 0.7f, 1f, 0.25f + 0.75f * fade)
                    : new Color(1f, 0.8f, 0.2f, 0.25f + 0.75f * fade);
                Gizmos.DrawWireSphere(point.Position, 0.1f + 0.3f * point.CurrentIntensity(now));
            }
        }
    }
}
