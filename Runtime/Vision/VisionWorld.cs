using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// Scene service for vision (the vision part of the future PerceptionWorld, design 7.0). Once per <see cref="Tick"/> it takes every
    /// viewer that is due and every target point of every visible target, and one Burst job tests each viewer x point pair: distance,
    /// main or peripheral cone with the vertical limits, ignored factions, own target. The points that are in a cone are the
    /// <see cref="VisionCandidate"/>s the line-of-sight step works on: right after the scan job, in the same tick, one ray per candidate point
    /// goes out in a <c>RaycastCommand</c> batch (see-through blockers continue in the next batches), and the results are read in
    /// <see cref="Collect"/> (see <see cref="TryGetLos"/>). One per scene.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    [AddComponentMenu("Fixer33/Perception/Vision World")]
    public sealed partial class VisionWorld : MonoBehaviour
    {
        public enum ScanMode
        {
            /// <summary>
            /// The job runs on worker threads and is never waited for in <see cref="Tick"/> (LateUpdate): its candidates are readable after
            /// <see cref="Collect"/> (the world's Update next frame, before the game's scripts).
            /// </summary>
            Scheduled,

            /// <summary>The job runs at once on the calling thread: the candidates are readable right after <see cref="Tick"/>. For tests and tools.</summary>
            Immediate,
        }

        private const int ParallelBatchSize = 4;

        private static VisionWorld _instance;

        [SerializeField] private ScanMode _scanMode = ScanMode.Scheduled;

        [Tooltip("Line of sight: rays per tick (follow-up rays first). A viewer whose rays do not fit is scanned in the next tick instead, first in line. " +
                 "The first viewer of a tick always fits, however many rays it needs, unless follow-up rays took the whole budget.")]
        [SerializeField, Min(1)] private int _maxRaysPerFrame = 512;

        [Tooltip("Line of sight: how many see-through blockers (glass, foliage) a ray may pass. Each one costs one more frame before the result arrives.")]
        [SerializeField, Range(0, 16)] private int _maxHops = 3;

        // Lists start with room for a mid-sized scene, so a world that stays under it never grows one after its first frames.
        private readonly List<VisionViewer> _batchViewers = new(64);
        private readonly List<VisionTarget> _batchTargets = new(32);
        private NativeArray<ViewerData> _viewerData;
        private NativeArray<PointData> _pointData;
        private NativeArray<ulong> _targetFactionBits;
        private NativeArray<TargetKindData> _targetKinds;
        private NativeArray<VisionCandidate> _candidates;
        private NativeArray<int> _counts;
        private NativeArray<byte> _accepted;
        private int _pointCount;
        private int _stamp;
        private JobHandle _handle;
        private bool _pending;
        private bool _resultsReady;
        private bool _useManualClock;
        private float _manualTime;

        public static VisionWorld Instance => _instance;

        public ScanMode Mode
        {
            get => _scanMode;
            set => _scanMode = value;
        }

        /// <summary>
        /// The time every vision calculation uses: <c>Time.time</c> in play, or the manual clock after <see cref="SetManualTime"/>
        /// (tests and tools; <see cref="UseRealTime"/> goes back).
        /// </summary>
        public float Now => _useManualClock ? _manualTime : Time.time;

        public bool IsManualClock => _useManualClock;

        /// <summary>Switches to a manual clock at <paramref name="seconds"/>: time only moves when the caller moves it.</summary>
        public void SetManualTime(float seconds)
        {
            _useManualClock = true;
            _manualTime = seconds;
        }

        /// <summary>Moves the manual clock forward (switches to it first if it was not on).</summary>
        public void AdvanceManualTime(float seconds)
        {
            if (!_useManualClock)
                SetManualTime(Time.time);
            _manualTime += seconds;
        }

        public void UseRealTime() => _useManualClock = false;

        /// <summary>Makes this world the one <see cref="Instance"/> returns (OnEnable does it in play; edit-mode tests call it).</summary>
        internal void MakeCurrent() => _instance = this;

        // ---- results of the latest batch -----------------------------------------------------------------------------------------------

        /// <summary>
        /// True when the candidates of the latest <see cref="Tick"/> can be read: always in <see cref="ScanMode.Immediate"/>; in Scheduled
        /// mode after <see cref="Collect"/> and until the next Tick. False before the first Tick.
        /// </summary>
        public bool ResultsReady => _resultsReady;

        /// <summary>Viewers in the latest batch (the ones that were due).</summary>
        public int ViewerCount => _batchViewers.Count;

        /// <summary>Targets in the latest batch (visible ones: <see cref="VisionTarget.Visibility"/> above 0).</summary>
        public int TargetCount => _batchTargets.Count;

        /// <summary>Target points in the latest batch.</summary>
        public int PointCount => _pointCount;

        /// <summary>The viewer a <see cref="VisionCandidate.Viewer"/> index of the latest batch means.</summary>
        public VisionViewer GetViewer(int index) => _batchViewers[index];

        /// <summary>The target a <see cref="VisionCandidate.Target"/> index of the latest batch means.</summary>
        public VisionTarget GetTarget(int index) => _batchTargets[index];

        /// <summary>
        /// The candidates of <paramref name="viewer"/> in the latest batch: the points of the visible targets that are in its main or
        /// peripheral cone (ordered as the targets and their points are in <see cref="VisionTarget.All"/>). A view into the world's
        /// memory, valid until the next <see cref="Tick"/>. False (and an empty slice) when the results are not ready or the viewer was not
        /// in the batch (not due, no profile, not enabled).
        /// </summary>
        public bool TryGetCandidates(VisionViewer viewer, out NativeSlice<VisionCandidate> candidates)
        {
            candidates = default;
            if (!_resultsReady || viewer == null || viewer.BatchStamp != _stamp)
                return false;

            int index = viewer.BatchIndex;
            if (index < 0 || index >= _batchViewers.Count || _batchViewers[index] != viewer)
                return false;

            candidates = _candidates.Slice(index * _pointCount, _counts[index]);
            return true;
        }

        /// <summary>Copies the candidates of <paramref name="viewer"/> into <paramref name="results"/> (cleared first, no allocation once it has room); false as <see cref="TryGetCandidates"/>.</summary>
        public bool CopyCandidates(VisionViewer viewer, List<VisionCandidate> results)
        {
            results.Clear();
            if (!TryGetCandidates(viewer, out NativeSlice<VisionCandidate> slice))
                return false;

            for (int i = 0; i < slice.Length; i++)
                results.Add(slice[i]);
            return true;
        }

        /// <summary>Tests and tools: batches taken (a tick with no due viewer takes none), and viewer scans done in them.</summary>
        internal int BatchesTaken;

        internal int ViewersScanned;

        /// <summary>Tests only: native buffers created or grown so far. After warm-up it stays flat.</summary>
        internal int NativeAllocations;

        // ---- frame loop ----------------------------------------------------------------------------------------------------------------

        private void OnEnable()
        {
            if (_instance == null)
                _instance = this;
        }

        private void OnDisable()
        {
            ReleaseBuffers();
            if (_instance == this)
                _instance = null;
        }

        private void OnDestroy() => ReleaseBuffers();

        /// <summary>Start of the frame (before the game's scripts): finishes the batch scheduled by the last <see cref="Tick"/>.</summary>
        private void Update() => Collect();

        private void LateUpdate()
        {
            Tick();
            VisionDebugDraw.Frame(this);
        }

        /// <summary>
        /// Waits for the batch in flight (scheduled by the last <see cref="Tick"/>; it ran during the frame, so it is nearly always done)
        /// and makes its candidates readable. Does nothing when no batch is pending.
        /// </summary>
        public void Collect()
        {
            if (!_pending)
                return;

            _handle.Complete();
            _handle = default;
            _pending = false;
            _resultsReady = true;
            CommitLos();
        }

        /// <summary>
        /// Once per frame (LateUpdate calls it; tests call it). Finishes the previous batch, then takes every viewer that is due now
        /// (<see cref="VisionViewer.ScanInterval"/>, staggered; viewers the ray budget left out last time first) and every point of every
        /// visible target, and runs the scan job over them, then the ray build job and the <c>RaycastCommand</c> batch of line of sight
        /// (scheduled, or at once in <see cref="ScanMode.Immediate"/>, where see-through follow-ups are cast at once too). The previous batch's
        /// candidates are replaced.
        /// </summary>
        public void Tick()
        {
            Collect();
            _resultsReady = false;
            float now = Now;
            _stamp++;
            _batchTime = now;
            _batchViewers.Clear();
            _batchTargets.Clear();
            _pointCount = 0;
            _newRayCapacity = 0;
            _batchHopRays = 0;
            RaysLastBatch = 0;

            CollectDueViewers(now);
            PruneStaleHops();
            PruneStaleLight();
            PruneStaleSight();
            PrepareSight(); // lamps and flashlights in the due viewers' cones: their rays are queued before the budget is shared out
            int due = _batchViewers.Count;
            int hopRays = math.min(_pendingHops.Count, _maxRaysPerFrame);
            int lightRays = LightRaysForTick(hopRays); // shadow rays of the light step go after the follow-ups of see-through blockers
            int sightRays = SightRaysForTick(hopRays + lightRays); // then the rays to the lamps themselves (seeing light)
            int followRays = hopRays + lightRays + sightRays;
            if (due == 0 && followRays == 0)
            {
                _resultsReady = true; // an empty batch: nothing was due
                return;
            }

            int count = 0;
            if (due > 0)
            {
                IReadOnlyList<VisionTarget> targets = VisionTarget.All;
                int pointCapacity = 0;
                for (int i = 0; i < targets.Count; i++)
                {
                    VisionTarget target = targets[i];
                    if (target == null || target.Visibility <= 0f)
                        continue;

                    target.SnapshotStamp = _stamp;
                    target.SnapshotIndex = _batchTargets.Count;
                    _batchTargets.Add(target);
                    pointCapacity += target.PointCount;
                    if (target.PointCount > VisionTargetLos.MaxPoints && !target.PointLimitWarned)
                    {
                        target.PointLimitWarned = true;
                        Debug.LogWarning($"Vision target '{target.name}' has {target.PointCount} points; line of sight tests the first " +
                                         $"{VisionTargetLos.MaxPoints} only.", target);
                    }
                }

                EnsureCapacity(due, _batchTargets.Count, pointCapacity);
                BatchesTaken++;
                ViewersScanned += due;

                for (int t = 0; t < _batchTargets.Count; t++)
                {
                    VisionTarget target = _batchTargets[t];
                    Faction faction = target.Faction;
                    _targetFactionBits[t] = faction != null ? IdMask.Bit(faction.Id) : 0UL;
                    VisionCategory category = target.Category;
                    _targetKinds[t] = new TargetKindData
                    {
                        IsObject = target.IsObject ? (byte)1 : (byte)0,
                        CategoryBits = target.IsObject && category != null ? category.MaskBit : 0UL,
                    };
                    int pointTotal = target.PointCount;
                    for (int p = 0; p < pointTotal; p++)
                    {
                        if (!target.TryGetPoint(p, out Vector3 position, out _))
                            continue;
                        _pointData[count++] = new PointData { Position = position, Target = t, Point = p };
                    }
                }

                _pointCount = count;

                for (int i = 0; i < due; i++)
                {
                    VisionViewer viewer = _batchViewers[i];
                    VisionTarget self = viewer.Self;
                    int selfIndex = self != null && self.SnapshotStamp == _stamp ? self.SnapshotIndex : -1;
                    Transform eye = viewer.Eye;
                    _viewerData[i] = ViewerData.Make(viewer.Profile, eye.position, eye.rotation, viewer.IgnoredMask, selfIndex,
                        viewer.IgnoreObjects, viewer.ObjectCategoryMask);
                    viewer.NoteScanned();
                }
            }

            // Rays: the follow-ups of earlier ticks first, then one per candidate. Their number is only known once the scan job has run, so the
            // buffer holds the most the budget allows (all of it when it is not tight) and the build job fills what it needs.
            int newCapacity = 0;
            if (due > 0)
            {
                if (count == 0)
                {
                    for (int i = 0; i < due; i++)
                    {
                        _counts[i] = 0;
                        _accepted[i] = 1;
                    }
                }
                else
                {
                    int limit = math.max(0, _maxRaysPerFrame - followRays);
                    newCapacity = (int)math.min((long)due * count, math.max(limit, count));
                }
            }

            int capacity = followRays + newCapacity;
            _newRayCapacity = newCapacity;
            EnsureRayCapacity(capacity, newCapacity);
            _rayTotal[0] = 0;
            RaycastCommand template = new RaycastCommand(Vector3.zero, Vector3.forward, new QueryParameters(~0, false, QueryTriggerInteraction.Ignore, false), 1f);
            FillHopCommands(hopRays, in template);
            FillLightCommands(hopRays, lightRays, in template);
            FillSightCommands(hopRays + lightRays, sightRays, in template);
            _batchHopRays = followRays;

            var scanJob = new VisionScanJob
            {
                Viewers = _viewerData,
                Points = _pointData,
                TargetFactionBits = _targetFactionBits,
                TargetKinds = _targetKinds,
                Candidates = _candidates,
                Counts = _counts,
                PointCount = count,
            };

            VisionRayBuildJob buildJob = default;
            if (newCapacity > 0)
            {
                buildJob = new VisionRayBuildJob
                {
                    Viewers = _viewerData,
                    Candidates = _candidates,
                    Counts = _counts,
                    Commands = _rayCommands.GetSubArray(0, capacity),
                    RayCandidate = _rayCandidate,
                    Accepted = _accepted,
                    RayTotal = _rayTotal,
                    Template = template,
                    ViewerCount = due,
                    PointCount = count,
                    Offset = followRays,
                    Limit = math.max(0, _maxRaysPerFrame - followRays),
                };
            }

            if (_scanMode == ScanMode.Immediate)
            {
                if (count > 0)
                    scanJob.Run(due);
                if (newCapacity > 0)
                    buildJob.Run();
                if (capacity > 0)
                    ScheduleRays(capacity, default).Complete();
                _resultsReady = true;
                CommitLos();
                DrainHopsInline();
                return;
            }

            JobHandle handle = default;
            if (count > 0)
                handle = scanJob.Schedule(due, ParallelBatchSize);
            if (newCapacity > 0)
                handle = buildJob.Schedule(handle);
            if (capacity > 0)
                handle = ScheduleRays(capacity, handle);

            _handle = handle;
            _pending = true;
            if (count == 0)
                _resultsReady = true; // no point to test: every viewer has no candidate
            JobHandle.ScheduleBatchedJobs();
        }

        private void CollectDueViewers(float now)
        {
            IReadOnlyList<VisionViewer> viewers = VisionViewer.All;

            // Viewers the ray budget left out go first, in the order they were left out (a queue), so every viewer is served in the end.
            for (int i = 0; i < _deferredViewers.Count; i++)
            {
                VisionViewer viewer = _deferredViewers[i];
                if (viewer != null && viewer.IsRegistered && viewer.Profile != null && viewer.BatchStamp != _stamp && viewer.IsDue(now))
                    AddToBatch(viewer);
            }

            _deferredViewers.Clear();

            for (int i = 0; i < viewers.Count; i++)
            {
                VisionViewer viewer = viewers[i];
                if (viewer == null || viewer.Profile == null || viewer.BatchStamp == _stamp || !viewer.IsDue(now))
                    continue;

                AddToBatch(viewer);
            }
        }

        private void AddToBatch(VisionViewer viewer)
        {
            viewer.BatchStamp = _stamp;
            viewer.BatchIndex = _batchViewers.Count;
            _batchViewers.Add(viewer);
        }

        private void EnsureCapacity(int viewers, int targets, int points)
        {
            if (!_viewerData.IsCreated || _viewerData.Length < viewers)
            {
                if (_viewerData.IsCreated)
                    _viewerData.Dispose();
                if (_counts.IsCreated)
                    _counts.Dispose();
                if (_accepted.IsCreated)
                    _accepted.Dispose();
                int capacity = math.max(16, math.ceilpow2(viewers));
                _viewerData = new NativeArray<ViewerData>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                _counts = new NativeArray<int>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                _accepted = new NativeArray<byte>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                NativeAllocations++;
            }

            if (!_targetFactionBits.IsCreated || _targetFactionBits.Length < targets)
            {
                if (_targetFactionBits.IsCreated)
                    _targetFactionBits.Dispose();
                _targetFactionBits = new NativeArray<ulong>(math.max(16, math.ceilpow2(targets)), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                NativeAllocations++;
            }

            if (!_targetKinds.IsCreated || _targetKinds.Length < targets)
            {
                if (_targetKinds.IsCreated)
                    _targetKinds.Dispose();
                _targetKinds = new NativeArray<TargetKindData>(math.max(16, math.ceilpow2(targets)), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                NativeAllocations++;
            }

            if (!_pointData.IsCreated || _pointData.Length < points)
            {
                if (_pointData.IsCreated)
                    _pointData.Dispose();
                _pointData = new NativeArray<PointData>(math.max(64, math.ceilpow2(points)), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                NativeAllocations++;
            }

            long candidates = (long)viewers * points;
            if (!_candidates.IsCreated || _candidates.Length < candidates)
            {
                if (_candidates.IsCreated)
                    _candidates.Dispose();
                long capacity = math.max(256L, math.ceilpow2(candidates));
                _candidates = new NativeArray<VisionCandidate>((int)math.min(int.MaxValue, capacity), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                NativeAllocations++;
            }
        }

        /// <summary>Waits for a batch in flight and frees the native buffers (OnDisable, OnDestroy; tests call it when OnDisable does not run).</summary>
        internal void ReleaseBuffers()
        {
            if (_pending)
                _handle.Complete();
            _handle = default;
            _pending = false;
            _resultsReady = false;
            _batchViewers.Clear();
            _batchTargets.Clear();
            _pointCount = 0;
            _newRayCapacity = 0;
            _batchHopRays = 0;
            AbandonAllHops();
            AbandonAllLight();
            AbandonAllSight();
            _deferredViewers.Clear();
            if (_viewerData.IsCreated)
                _viewerData.Dispose();
            if (_pointData.IsCreated)
                _pointData.Dispose();
            if (_targetFactionBits.IsCreated)
                _targetFactionBits.Dispose();
            if (_targetKinds.IsCreated)
                _targetKinds.Dispose();
            if (_candidates.IsCreated)
                _candidates.Dispose();
            if (_counts.IsCreated)
                _counts.Dispose();
            if (_accepted.IsCreated)
                _accepted.Dispose();
            if (_rayCommands.IsCreated)
                _rayCommands.Dispose();
            if (_rayHits.IsCreated)
                _rayHits.Dispose();
            if (_rayCandidate.IsCreated)
                _rayCandidate.Dispose();
            if (_rayTotal.IsCreated)
                _rayTotal.Dispose();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _instance = null;
    }
}
