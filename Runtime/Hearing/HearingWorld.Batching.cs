using System.Collections.Generic;
using System.Diagnostics;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>World setting for batched sampling (design 6.10).</summary>
    public enum BatchedSamplingMode
    {
        /// <summary>Every listener samples itself, on the main thread, in its own Update.</summary>
        Off,

        /// <summary>Batched while at least <see cref="HearingWorld.BatchedSamplingMinListeners"/> listeners can hear (enabled, not deaf).</summary>
        Auto,

        /// <summary>Always batched.</summary>
        On,
    }

    /// <summary>
    /// Batched sampling (design 6.10): with many listeners, every listener due this frame is sampled in one parallel Burst job scheduled in
    /// <see cref="HearingWorld.Tick"/>; the main thread only prepares the queries and, one frame later, turns the hits into
    /// <see cref="HeardNoise"/> (<see cref="HearingWorld.CollectBatchedSamples"/>, called by the world's Update before the game's scripts).
    /// </summary>
    public sealed partial class HearingWorld
    {
        [Header("Batched sampling (many listeners)")]
        [Tooltip("Off: every listener samples itself in its Update. Auto: all listeners due this frame are sampled in one parallel job while at least 'Min Listeners' can hear. On: always. " +
                 "Results arrive one frame after the sample is taken, at the start of the next frame.")]
        [SerializeField] private BatchedSamplingMode _batchedSampling = BatchedSamplingMode.Auto;

        [Tooltip("Auto mode: batched sampling is used while at least this many listeners can hear (enabled, not deaf).")]
        [SerializeField, Min(1)] private int _batchedSamplingMinListeners = 4;

        /// <summary>Everything one listener of a batch needs: its query (with pointers into its listener field) and its perceived-position cache.</summary>
        internal struct BatchListener
        {
            public NoiseSampler.Query Query;
            public UnsafeParallelHashMap<int, PerceivedCache.Entry>.ReadOnly Cache;
        }

        private NativeArray<NoiseSampler.EventView> _batchViews;
        private NativeArray<BatchListener> _batchQueries;
        private NativeArray<NoiseSampler.Hit> _batchHits;
        private NativeArray<int> _batchCounts;
        private int _batchViewCount;
        private readonly List<NoiseListener> _batchListeners = new();
        private readonly List<NoiseEvent> _batchEvents = new();
        private JobHandle _batchHandle;
        private bool _batchPending;
        private bool _batchHasJob;
        private bool _collecting;
        private float _batchTime;
        private int _batchModeVersion = -1;
        private BatchedSamplingMode _batchModeSeen = (BatchedSamplingMode)(-1);
        private int _batchMinSeen = -1;
        private bool _batching;

        /// <summary>Tests only: the batch job waits for this handle (holds a batch in flight deterministically).</summary>
        internal JobHandle BatchDependency;

        /// <summary>Tests and tools: batches scheduled, batch jobs (not empty batches), and listener samples taken through batches.</summary>
        internal int BatchesScheduled;

        internal int BatchJobsScheduled;
        internal int BatchedListenerSamples;

        /// <summary>Tests and tools: main-thread ms of the latest collection (hits to <see cref="HeardNoise"/>, notifications).</summary>
        internal double LastCollectMs;

        /// <summary>Tests and tools: main-thread ms of the latest schedule, split into preparing the queries and handing the job over.</summary>
        internal double LastBatchPrepMs, LastBatchScheduleMs;

        public BatchedSamplingMode BatchedSampling
        {
            get => _batchedSampling;
            set => _batchedSampling = value;
        }

        /// <summary>Auto mode: batched sampling is used while at least this many listeners can hear.</summary>
        public int BatchedSamplingMinListeners
        {
            get => _batchedSamplingMinListeners;
            set => _batchedSamplingMinListeners = Mathf.Max(1, value);
        }

        /// <summary>
        /// True while listeners are sampled in batches: the setting is On, or Auto with at least <see cref="BatchedSamplingMinListeners"/>
        /// enabled listeners that are not deaf. Their <see cref="NoiseListener.UpdateSampling"/> then does nothing.
        /// </summary>
        public bool IsBatchingSamples
        {
            get
            {
                if (!IsReady)
                    return false;
                int version = NoiseListener.ListenersVersion;
                if (version != _batchModeVersion || _batchModeSeen != _batchedSampling || _batchMinSeen != _batchedSamplingMinListeners)
                {
                    _batchModeVersion = version;
                    _batchModeSeen = _batchedSampling;
                    _batchMinSeen = _batchedSamplingMinListeners;
                    _batching = _batchedSampling == BatchedSamplingMode.On || (_batchedSampling == BatchedSamplingMode.Auto && CountHearingListeners() >= _batchedSamplingMinListeners);
                }

                return _batching;
            }
        }

        /// <summary>True from the moment a batch is scheduled until it is collected.</summary>
        internal bool BatchPending => _batchPending;

        /// <summary>True while a batch job may still be running (never waits).</summary>
        internal bool BatchRunning => _batchPending && _batchHasJob && !_batchHandle.IsCompleted;

        /// <summary>Tests only: field buffers given back to the pools so far (held ones count when they are released).</summary>
        internal int PoolReturns => (_pools?.ReturnsDone ?? 0) + (_listenerPools?.ReturnsDone ?? 0);

        /// <summary>Tests only: field buffers kept back from the pools until the batch is collected.</summary>
        internal int HeldBuffers => (_pools?.HeldCount ?? 0) + (_listenerPools?.HeldCount ?? 0);

        private static int CountHearingListeners()
        {
            IReadOnlyList<NoiseListener> listeners = NoiseListener.All;
            int count = 0;
            for (int i = 0; i < listeners.Count; i++)
            {
                if (listeners[i] != null && !listeners[i].IsDeaf)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Called at the end of <see cref="Tick"/>: every listener due now (see <see cref="NoiseListener.SampleInterval"/>) goes into one parallel
        /// job that does what a direct sample does (event and listener fields, envelope, wave, masking, effective threshold, faction filter) and
        /// the first-hear perceived-position walks. It waits for the latest stamp, the next stamp waits for it, and the fields it reads are held
        /// back from the pools until <see cref="CollectBatchedSamples"/>. Nothing waits. In <see cref="FillMode.Immediate"/> the job runs at once.
        /// </summary>
        private unsafe void ScheduleBatchedSamples(float now)
        {
            if (_batchPending || _collecting || !IsReady)
                return;

            IReadOnlyList<NoiseListener> all = NoiseListener.All;
            _batchListeners.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                NoiseListener listener = all[i];
                if (listener != null && !listener.IsDeaf && listener.IsDue(now))
                    _batchListeners.Add(listener);
            }

            int due = _batchListeners.Count;
            if (due == 0)
                return;

            long prepStarted = Stopwatch.GetTimestamp();
            LastBatchPrepMs = LastBatchScheduleMs = 0;
            BatchesScheduled++;
            _batchTime = now;
            _batchPending = true;
            _batchHasJob = false;
            _batchViewCount = 0;
            _batchEvents.Clear();

            for (int i = 0; i < _events.Count; i++)
                _events[i].TryComplete();
            if (_events.Count == 0 || !PrepareEventViews())
                return; // nothing to hear: the collector reports silence to the listeners that were due

            int views = _eventViews.Length;
            EnsureBatchCapacity(due, views);
            UnsafeUtility.MemCpy(_batchViews.GetUnsafePtr(), _eventViews.GetUnsafeReadOnlyPtr(), (long)views * UnsafeUtility.SizeOf<NoiseSampler.EventView>());
            var snapshot = (NoiseSampler.EventView*)_batchViews.GetUnsafeReadOnlyPtr();
            for (int i = 0; i < views; i++)
                _batchEvents.Add(_events[snapshot[i].ListIndex]);

            for (int i = 0; i < due; i++)
            {
                NoiseListener listener = _batchListeners[i];
                ListenerQuery listenerQuery = listener.MakeQuery();
                NoiseSampler.Query query = BuildQuery(listenerQuery, out _, out _, out _);
                PerceivedCache cache = listener.Cache;
                cache.Lock(); // the job reads it: no clear or free until collected
                _batchQueries[i] = new BatchListener { Query = query, Cache = cache.AsReadOnly() };
            }

            long prepDone = Stopwatch.GetTimestamp();
            LastBatchPrepMs = (prepDone - prepStarted) * 1000.0 / Stopwatch.Frequency;
            _batchViewCount = views;
            _batchHasJob = true;
            BatchJobsScheduled++;
            var job = new BatchSampleJob
            {
                Views = _batchViews,
                Listeners = _batchQueries,
                Hits = _batchHits,
                Counts = _batchCounts,
                Grid = _view,
                ViewCount = views,
                OpenUnits = Mathf.FloorToInt(_openCellLossDb / Mathf.Max(0.01f, _view.DbPerUnit)),
            };

            if (_fillMode == FillMode.Immediate)
            {
                CompleteGridWrites(); // Immediate mode may wait: a stamp still writing the grid finishes first
                long started = Stopwatch.GetTimestamp();
                job.Run(due);
                ImmediateWorkerMs += (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                _batchHandle = default;
                return;
            }

            // After the latest stamp (design 6.7); the next stamp waits for this job in turn (it joins the jobs in flight).
            _batchHandle = job.Schedule(due, 1, JobHandle.CombineDependencies(BatchDependency, _stampHandle));
            _fillsInFlight = JobHandle.CombineDependencies(_fillsInFlight, _batchHandle);
            _pools.HoldReturns = true; // the job reads fields: none goes back to a pool (cleared, handed out again) until it is collected
            if (_listenerPools != null)
                _listenerPools.HoldReturns = true;
            JobHandle.ScheduleBatchedJobs();
            LastBatchScheduleMs = (Stopwatch.GetTimestamp() - prepDone) * 1000.0 / Stopwatch.Frequency;
        }

        private void EnsureBatchCapacity(int listeners, int views)
        {
            if (!_batchViews.IsCreated || _batchViews.Length < views)
            {
                if (_batchViews.IsCreated)
                    _batchViews.Dispose();
                _batchViews = new NativeArray<NoiseSampler.EventView>(math.max(64, math.ceilpow2(views)), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }

            if (!_batchQueries.IsCreated || _batchQueries.Length < listeners)
            {
                if (_batchQueries.IsCreated)
                    _batchQueries.Dispose();
                if (_batchCounts.IsCreated)
                    _batchCounts.Dispose();
                int capacity = math.max(16, math.ceilpow2(listeners));
                _batchQueries = new NativeArray<BatchListener>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                _batchCounts = new NativeArray<int>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }

            long hits = (long)listeners * views;
            if (!_batchHits.IsCreated || _batchHits.Length < hits)
            {
                if (_batchHits.IsCreated)
                    _batchHits.Dispose();
                _batchHits = new NativeArray<NoiseSampler.Hit>((int)math.min(int.MaxValue, math.max(1024L, hits * 2)), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }
        }

        /// <summary>
        /// Start of the frame (the world's Update, before the game's scripts): waits for the batch scheduled by the last <see cref="Tick"/>
        /// (it ran during the frame, so it is nearly always done), gives back the field buffers held for it and turns its hits into
        /// <see cref="NoiseListener.Heard"/>, habituation, <see cref="NoiseListener.NoiseStarted"/> / <see cref="NoiseListener.NoiseEnded"/>,
        /// stimulus sinks and perceived caches. Also called by <see cref="NoiseListener.Refresh"/>. Does nothing when no batch is pending.
        /// </summary>
        internal unsafe void CollectBatchedSamples()
        {
            if (!_batchPending || _collecting)
                return;

            _collecting = true;
            long collectStarted = Stopwatch.GetTimestamp();
            if (_batchHasJob)
                _batchHandle.Complete();
            bool hadJob = _batchHasJob;
            _batchHandle = default;
            _batchHasJob = false;
            _batchPending = false;
            int due = _batchListeners.Count;
            if (hadJob)
            {
                for (int i = 0; i < due; i++)
                    _batchListeners[i].Cache.Unlock(); // a clear or free asked for meanwhile happens now
            }

            _pools?.ReleaseHeld();
            _listenerPools?.ReleaseHeld();

            var views = (NoiseSampler.EventView*)(hadJob ? _batchViews.GetUnsafeReadOnlyPtr() : null);
            var hits = (NoiseSampler.Hit*)(hadJob ? _batchHits.GetUnsafeReadOnlyPtr() : null);
            for (int i = 0; i < due; i++)
            {
                NoiseListener listener = _batchListeners[i];
                if (listener == null || !listener.IsRegistered || listener.IsDeaf)
                    continue; // gone, disabled or deaf since the sample was taken

                List<HeardNoise> results = listener.BeginBatchResults();
                int count = hadJob ? _batchCounts[i] : 0;
                NoiseSampler.Hit* mine = hits + (long)i * _batchViewCount;
                int3 earCell = hadJob ? _batchQueries[i].Query.EarCell : default;
                Vector3 ear = hadJob ? (Vector3)_batchQueries[i].Query.Ear : default;
                PerceivedCache cache = listener.Cache;
                for (int h = 0; h < count; h++)
                {
                    NoiseSampler.Hit hit = mine[h];
                    NoiseEvent noise = _batchEvents[hit.View];
                    if (listener.Ignores(noise.Faction, noise.Category))
                        continue; // the job's masks are a first cut: the exact reference check decides

                    var perceived = (position: (Vector3)hit.Perceived, plain: hit.Plain != 0);
                    if (hit.Walked != 0)
                        cache.Set(noise.Id, hit.WalkKey, earCell, perceived, hit.PositionError);

                    NoiseSampler.EventView view = views[hit.View];
                    float salience = HabituatedSalience(noise, listener.FirstHeard, _batchTime);
                    results.Add(MakeHeard(noise, hit, perceived.position, perceived.plain, view.Position, view.Level, salience, ear, _batchTime));
                }

                BatchedListenerSamples++;
                listener.EndBatchResults(this);
            }

            _batchListeners.Clear();
            _batchEvents.Clear();
            LastCollectMs = (Stopwatch.GetTimestamp() - collectStarted) * 1000.0 / Stopwatch.Frequency;
            _collecting = false;
        }

        /// <summary>
        /// Drops a batch without reporting it: waits for the job, unlocks the caches, gives the held buffers back. Only where waiting is
        /// allowed (the grid is disposed).
        /// </summary>
        private void AbandonBatchedSamples()
        {
            if (_batchPending)
            {
                if (_batchHasJob)
                    _batchHandle.Complete();
                if (_batchHasJob)
                {
                    for (int i = 0; i < _batchListeners.Count; i++)
                    {
                        if (_batchListeners[i] != null)
                            _batchListeners[i].Cache.Unlock();
                    }
                }
            }

            _batchHandle = default;
            _batchHasJob = false;
            _batchPending = false;
            _batchListeners.Clear();
            _batchEvents.Clear();
            _pools?.ReleaseHeld();
            _listenerPools?.ReleaseHeld();
            DisposeBatchBuffers();
        }

        private void DisposeBatchBuffers()
        {
            if (_batchViews.IsCreated)
                _batchViews.Dispose();
            if (_batchQueries.IsCreated)
                _batchQueries.Dispose();
            if (_batchHits.IsCreated)
                _batchHits.Dispose();
            if (_batchCounts.IsCreated)
                _batchCounts.Dispose();
        }
    }

    /// <summary>
    /// One parallel job over the listeners due in a frame (design 6.10): <see cref="NoiseSampler.Sample"/> for each, then the perceived-position
    /// walks of the hits that are not in the listener's cache (<see cref="NoiseSampler.ResolvePerceived"/>). Reads the grid, the event and
    /// listener fields (raw pointers, held back from the pools meanwhile) and the listeners' caches; writes only its own slice of the hits.
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    internal unsafe struct BatchSampleJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<NoiseSampler.EventView> Views;
        [ReadOnly] public NativeArray<HearingWorld.BatchListener> Listeners;
        [NativeDisableParallelForRestriction] public NativeArray<NoiseSampler.Hit> Hits;
        public NativeArray<int> Counts;
        public HearingGridView Grid;
        public int ViewCount;
        public int OpenUnits;

        public void Execute(int index)
        {
            HearingWorld.BatchListener listener = Listeners[index];
            NoiseSampler.Query query = listener.Query;
            var views = (NoiseSampler.EventView*)Views.GetUnsafeReadOnlyPtr();
            NoiseSampler.Hit* hits = (NoiseSampler.Hit*)Hits.GetUnsafePtr() + (long)index * ViewCount;
            int count = NoiseSampler.Sample(views, ViewCount, &query, hits);
            HearingGridView grid = Grid;
            for (int h = 0; h < count; h++)
                NoiseSampler.ResolvePerceived(&grid, views, &query, hits + h, listener.Cache, OpenUnits);
            Counts[index] = count;
        }
    }
}
