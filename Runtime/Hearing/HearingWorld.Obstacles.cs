using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Dynamic obstacles (design 6.7): doors, windows, garage doors and movable walls (<see cref="PerceptionMaterial.Dynamic"/>) are
    /// re-measured in their current pose, like NavMeshObstacle carving.
    /// <para>
    /// Main thread (<see cref="Tick"/>, budget <see cref="DynamicBudgetMs"/>): pose checks, then per queued region only a capture: the
    /// colliders of every enabled obstacle that overlaps it (box, sphere, capsule) copied into plain data, and the cache block of each cell
    /// (the static voxels are cached per cell: pre-warmed around every obstacle at load, in slices under the budget for obstacles registered
    /// later). Worker: the region's voxels (<see cref="RegionVoxelJob"/>: cached statics, then the captured shapes with the bake's coverage
    /// rule), the face bake of the region (<see cref="FaceBakeJob"/>), then a <see cref="GridStampJob"/> that writes the grid. The stamp
    /// runs after every fill in flight and every fill started later runs after it (<see cref="GridWriteHandle"/>); the main thread never
    /// waits for either. A region with a mesh collider among its obstacles (measured with physics queries) or with static voxels that are
    /// not cached yet is rasterized on the main thread as before (<see cref="MainThreadRasterizedRegions"/>).
    /// </para>
    /// </summary>
    public sealed partial class HearingWorld
    {
        /// <summary>Minimum spare cell bricks and mask slots; the load sizes the pools from the obstacles' swing boxes and never goes below these.</summary>
        private const int SpareCellBricks = 16;

        private const int SpareMaskSlots = 32;

        /// <summary>Extra room on top of the exact count the load computes (25%).</summary>
        private const float SpareHeadroom = 1.25f;

        /// <summary>A region (and a merge of regions) is at most this many cells long on any axis (2 bricks); bigger ones are split.</summary>
        private const int RegionCapCells = 16;

        /// <summary>A region that has waited this many frames for pool growth stops new fills from starting until the pool has grown.</summary>
        private const int DrainAfterFrames = 2;

        /// <summary>Tests only: spare bricks and mask slots allocated at load (-1 = sized from the obstacles); 0 makes the first stamp in air grow the pool.</summary>
        internal static int SpareSlotsOverride = -1;

        private int _spareCells = SpareCellBricks;
        private int _spareMasks = SpareMaskSlots;
        private int _cellSlotsBase;
        private int _maskSlotsBase;
        private int _needCells;
        private int _needMasks;
        private int _growthWaitFrames;
        private bool _draining;
        private readonly Stack<PendingStamp> _stampPool = new();
        private double _regionCostMs; // running average of what re-measuring one region took on the main thread
        private readonly List<Collider> _sizingColliders = new();

        [Tooltip("Main-thread time per frame for re-measuring dynamic obstacles (doors, windows), ms. Regions beyond it wait for the next frame " +
                 "(at least one runs per frame).")]
        [SerializeField, Min(0f)] private float _dynamicBudgetMs = 1f;

        private OutsideLookup _outside;
        private NativeArray<BoundaryCell> _boundaryCells;
        private JobHandle _stampHandle;
        private JobHandle _fillsInFlight;
        private int _cellSlotsUsed;
        private int _cellSlotsCapacity;
        private int[] _mirrorBrickMap = Array.Empty<int>();
        private int[] _mirrorMoveSlots = Array.Empty<int>();

        private readonly List<ObstacleState> _obstacles = new();
        private readonly Dictionary<PerceptionMaterial, ObstacleState> _obstacleIndex = new();
        private readonly HashSet<PerceptionMaterial> _registrySet = new();
        private int _seenDynamicVersion = -1;
        private readonly List<CellBox> _regions = new();
        private readonly List<PendingStamp> _stamps = new();
        private bool _waitingForGrowth;
        private bool _transformsSynced;
        private GeometryVoxelizer _voxelizer;
        private readonly Dictionary<int3, int> _staticCache = new();
        private readonly List<VoxelShape> _shapeStaging = new();
        private readonly List<ObstacleState> _overlapping = new();
        private JobHandle _cacheReaders; // the region voxel jobs in flight: they read the static cache, which must not grow meanwhile
        private NativeList<float> _cacheLoss;
        private NativeList<float> _cacheFraction;
        private readonly Queue<CellBox> _prewarm = new();
        private HearingGridData.BakeSettings _settings;
        private readonly List<int2> _newCells = new();
        private readonly List<int2> _newMasks = new();

        /// <summary>Main-thread time per frame for re-measuring dynamic obstacles, ms (at least one region runs per frame).</summary>
        public float DynamicBudgetMs
        {
            get => _dynamicBudgetMs;
            set => _dynamicBudgetMs = Mathf.Max(0f, value);
        }

        /// <summary>
        /// Raised on the main thread when a stamp is scheduled, with the bricks whose cells or move masks it rewrites (inclusive). Fills started
        /// from now on see the new grid (they run after <see cref="GridWriteHandle"/>). Listener fields (6.8) refill when it touches them.
        /// </summary>
        public event Action<int3, int3> GridChanged;

        /// <summary>Goes up with every stamp scheduled (each <see cref="GridChanged"/>).</summary>
        public int GridVersion { get; private set; }

        /// <summary>
        /// The latest stamp job (default when none). Every fill must run after it, and the next stamp runs after every fill in flight:
        /// <see cref="StartFill"/> does both, so anything that fills through it (emitter fills, refills, listener fields) is safe.
        /// </summary>
        internal JobHandle GridWriteHandle => _stampHandle;

        /// <summary>True while a stamp job may still be writing the grid (never waits).</summary>
        public bool IsStamping => !_stampHandle.IsCompleted;

        /// <summary>Outside every volume (static lookup built at load; safe to call while a stamp job runs).</summary>
        public bool IsOutsideCell(int3 cell) => !_outside.IsCreated || _outside.IsOutside(cell);

        // ---- tests and tools ------------------------------------------------------------------------------------------------------------
        internal int StampsScheduled;
        internal int QueuedObstacleRegions => _regions.Count;

        /// <summary>Obstacles waiting to be measured again because another stamp overlaid them in a pose they were not measured in.</summary>
        internal int DirtyObstacles
        {
            get
            {
                int count = 0;
                foreach (ObstacleState state in _obstacles)
                    count += state.Dirty ? 1 : 0;
                return count;
            }
        }

        internal int TrackedObstacles => _obstacles.Count;
        internal bool WaitingForGrowth => _waitingForGrowth;
        internal int PoolGrowths;
        internal int DeferredWalks;

        /// <summary>True while a region waits for pool growth long enough that new fills are held back (see <see cref="DrainAfterFrames"/>).</summary>
        internal bool Draining => _draining;

        /// <summary>Spare cell bricks and mask slots the load allocated (before any stamp used them), and their size in bytes.</summary>
        internal int LoadSpareCells;

        internal int LoadSpareMasks;
        internal long LoadSpareBytes;

        /// <summary>Longest side, in cells, of any region processed since this was last reset (the region cap keeps it at most 16).</summary>
        internal int LargestRegionExtent;

        internal int RegionsProcessed;

        /// <summary>Native arrays the stamp pool created (flat once warm).</summary>
        internal int StampArrayAllocations;
        internal int CellSlotsFree => _cellSlotsCapacity - _cellSlotsUsed;
        internal int MaskSlotsFree => _moves.Capacity - _moves.UsedSlots;

        /// <summary>Bytes of the static voxel cache (per cell, after the first rasterization).</summary>
        internal long StaticVoxelCacheBytes => (_cacheLoss.IsCreated ? _cacheLoss.Length : 0) * 8L;

        internal int StaticVoxelCacheCells => _staticCache.Count;

        /// <summary>Pre-warm slices (a few cells each) still waiting to be rasterized into the static cache.</summary>
        internal int PrewarmSlicesPending => _prewarm.Count;

        /// <summary>Main-thread ms the load spent pre-warming the static voxel cache, and ms for the whole obstacle part of the load.</summary>
        internal double LoadPrewarmMs;
        internal double LoadObstaclesMs;

        /// <summary>Timing of the latest region: main-thread rasterize ms (and whether statics came from the cache); worker ms only in Immediate mode.</summary>
        internal ObstacleTiming LastObstacleTiming;

        /// <summary>Main-thread ms of the latest pose check (includes Physics.SyncTransforms and the old / new cell boxes when something settled).</summary>
        internal double LastPoseCheckMs;

        /// <summary>Main-thread ms of the latest Physics.SyncTransforms done for a re-measure.</summary>
        internal double LastSyncMs;

        /// <summary>Regions whose voxels a worker built (<see cref="RegionVoxelJob"/>).</summary>
        internal int VoxelJobRegions;

        /// <summary>Regions rasterized on the main thread (an obstacle with a mesh collider, or static voxels not cached yet).</summary>
        internal int MainThreadRasterizedRegions;

        internal struct ObstacleTiming
        {
            /// <summary>Main-thread ms to get the region's voxels ready (capture, or rasterization on the old path), including the copies.</summary>
            public double RasterizeMs;

            /// <summary>Main-thread ms of the capture alone (colliders into plain data); 0 on the main-thread path.</summary>
            public double CaptureMs;

            /// <summary>True when a worker built the voxels (<see cref="RegionVoxelJob"/>).</summary>
            public bool VoxelJob;

            /// <summary>Main-thread ms of the whole region (capture, scheduling the jobs, refill and change notifications); Scheduled mode.</summary>
            public double RegionMs;

            /// <summary>Worker ms of the voxel job (Immediate mode only).</summary>
            public double VoxelMs;
            public double SlotsMs;
            public double StaticMs;
            public double OverlayMs;
            public double CopyMs;
            public bool StaticCached;
            public double FaceMs;
            public double StampMs;
            public int Cells;
            public int Voxels;
        }

        /// <summary>A stopwatch that does not allocate (a Stopwatch object per frame would show in the GC numbers).</summary>
        private struct MsTimer
        {
            private long _start;

            public static MsTimer Start() => new() { _start = Stopwatch.GetTimestamp() };
            public double ElapsedMs => (Stopwatch.GetTimestamp() - _start) * 1000.0 / Stopwatch.Frequency;
            public void Restart() => _start = Stopwatch.GetTimestamp();
        }

        private readonly struct CellBox
        {
            public readonly int3 Min;
            public readonly int3 Max;

            public CellBox(int3 min, int3 max)
            {
                Min = min;
                Max = max;
            }

            public bool Touches(in CellBox other) => math.all(Min <= other.Max + 1) && math.all(Max >= other.Min - 1);
            public CellBox Union(in CellBox other) => new(math.min(Min, other.Min), math.max(Max, other.Max));
            public int3 Size => Max - Min + 1;
        }

        private sealed class ObstacleState
        {
            public PerceptionMaterial Material;
            public Transform Transform;
            public readonly List<Collider> Colliders = new();
            public readonly List<Watch> Watched = new();
            public int ColliderVersion;
            public bool HasBox;
            public CellBox Box;
            public float LastChange;
            public float LastMeasure;

            /// <summary>
            /// Another obstacle's region was stamped with this one overlaid in a pose it was not measured in: it is re-measured once still
            /// even if it ends at its measured pose (the stamped cells hold the shape of the pose it was overlaid in).
            /// </summary>
            public bool Dirty;

            public bool HasDirtyBox;
            public CellBox DirtyBox;
        }

        /// <summary>A transform whose pose decides the obstacle's shape: the material's own and every cached collider's.</summary>
        private sealed class Watch
        {
            public Transform Transform;
            public Vector3 SeenPosition;
            public Quaternion SeenRotation;
            public Vector3 SeenScale;
            public Vector3 MeasuredPosition;
            public Quaternion MeasuredRotation;
            public Vector3 MeasuredScale;
        }

        /// <summary>
        /// The arrays of one region's face bake and stamp. Pooled: the persistent arrays grow when a region needs more (never past what the
        /// region cap allows) and are reused by every later region; the fields the jobs get are views of the right length.
        /// </summary>
        private sealed class PendingStamp
        {
            public JobHandle Handle;
            public NativeArray<float> Loss;
            public NativeArray<float> Fraction;
            public NativeArray<byte> Faces;
            public NativeArray<int> FaceStats;
            public NativeArray<int2> NewCells;
            public NativeArray<int2> NewMasks;
            public NativeArray<int> Stats;
            public NativeArray<int> Blocks;
            public NativeArray<VoxelShape> Shapes;

            private NativeArray<int> _blocks;
            private NativeArray<VoxelShape> _shapes;
            private NativeArray<float> _loss;
            private NativeArray<float> _fraction;
            private NativeArray<byte> _faces;
            private NativeArray<int2> _newCells;
            private NativeArray<int2> _newMasks;

            /// <summary>Sizes the views for a region (growing the roots when needed) and copies the new slots in.</summary>
            public void Prepare(int voxels, int faceBytes, List<int2> newCells, List<int2> newMasks, int maxVoxels, ref int allocations)
            {
                Grow(ref _loss, voxels, maxVoxels, ref allocations);
                Grow(ref _fraction, voxels, maxVoxels, ref allocations);
                Grow(ref _faces, faceBytes, int.MaxValue, ref allocations);
                Grow(ref _newCells, newCells.Count, int.MaxValue, ref allocations);
                Grow(ref _newMasks, newMasks.Count, int.MaxValue, ref allocations);
                if (!FaceStats.IsCreated)
                {
                    FaceStats = new NativeArray<int>(2, Allocator.Persistent);
                    Stats = new NativeArray<int>(2, Allocator.Persistent);
                    allocations += 2;
                }

                FaceStats[0] = FaceStats[1] = 0;
                Stats[0] = Stats[1] = 0;
                Loss = _loss.GetSubArray(0, voxels);
                Fraction = _fraction.GetSubArray(0, voxels);
                Faces = _faces.GetSubArray(0, faceBytes);
                NewCells = _newCells.GetSubArray(0, newCells.Count);
                NewMasks = _newMasks.GetSubArray(0, newMasks.Count);
                for (int i = 0; i < newCells.Count; i++)
                    NewCells[i] = newCells[i];
                for (int i = 0; i < newMasks.Count; i++)
                    NewMasks[i] = newMasks[i];
            }

            /// <summary>Sizes the cached-block view (one entry per cell of the voxel region) and the captured shapes.</summary>
            public void PrepareVoxelInputs(int cells, int shapes, ref int allocations)
            {
                Grow(ref _blocks, cells, int.MaxValue, ref allocations);
                Grow(ref _shapes, shapes, int.MaxValue, ref allocations);
                Blocks = _blocks.GetSubArray(0, cells);
                Shapes = _shapes.GetSubArray(0, shapes);
            }

            private static void Grow<T>(ref NativeArray<T> array, int need, int max, ref int allocations) where T : struct
            {
                if (array.IsCreated && array.Length >= need)
                    return;
                int length = Mathf.Max(1, need);
                if (array.IsCreated)
                {
                    length = Mathf.Max(length, Mathf.Min(max, array.Length + array.Length / 2));
                    array.Dispose();
                }

                array = new NativeArray<T>(length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                allocations++;
            }

            public void Dispose()
            {
                if (_blocks.IsCreated)
                    _blocks.Dispose();
                if (_shapes.IsCreated)
                    _shapes.Dispose();
                if (_loss.IsCreated)
                    _loss.Dispose();
                if (_fraction.IsCreated)
                    _fraction.Dispose();
                if (_faces.IsCreated)
                    _faces.Dispose();
                if (_newCells.IsCreated)
                    _newCells.Dispose();
                if (_newMasks.IsCreated)
                    _newMasks.Dispose();
                if (FaceStats.IsCreated)
                    FaceStats.Dispose();
                if (Stats.IsCreated)
                    Stats.Dispose();
            }
        }

        // ---- load / dispose -------------------------------------------------------------------------------------------------------------
        private NativeArray<byte> AllocateCells(byte[] baked)
        {
            int brickBytes = HearingGridData.BrickCells * HearingGridData.CellStride;
            int stored = baked.Length / brickBytes;
            _cellSlotsUsed = stored;
            _cellSlotsBase = stored;
            _cellSlotsCapacity = stored + _spareCells;
            var cells = new NativeArray<byte>(_cellSlotsCapacity * brickBytes, Allocator.Persistent); // spare bricks start zeroed
            NativeArray<byte>.Copy(baked, cells, baked.Length);
            return cells;
        }

        private void LoadObstacles(HearingGridData grid)
        {
            _maskSlotsBase = _moves.UsedSlots;
            _outside = OutsideLookup.Build(_view);
            _boundaryCells = _boundary.Cells.AsArray(); // the list never changes size after load: one alias for fills and stamps
            _mirrorBrickMap = (int[])grid.BrickMap.Clone();
            _mirrorMoveSlots = _moves.BrickSlots.ToArray();
            _voxelizer ??= new GeometryVoxelizer();
            _cacheLoss = new NativeList<float>(0, Allocator.Persistent);
            _cacheFraction = new NativeList<float>(0, Allocator.Persistent);

            // Every obstacle at once (loading time): measured, the static voxels around its reach cached, rasterized and stamped right here.
            var timer = MsTimer.Start();
            SyncObstacleRegistry(Now);
            var prewarm = MsTimer.Start();
            ProcessAllPrewarmNow();
            LoadPrewarmMs = prewarm.ElapsedMs;
            ProcessAllRegionsNow();
            LoadObstaclesMs = timer.ElapsedMs;
        }

        private void DisposeObstacles()
        {
            CompleteGridWrites();
            _cacheReaders.Complete();
            _cacheReaders = default;
            _fillsInFlight.Complete();
            _fillsInFlight = default;
            CollectStamps();
            _regions.Clear();
            _prewarm.Clear();
            _obstacles.Clear();
            _obstacleIndex.Clear();
            _seenDynamicVersion = -1;
            _waitingForGrowth = false;
            _draining = false;
            _growthWaitFrames = 0;
            ClearDeferredFills();
            while (_stampPool.Count > 0)
                _stampPool.Pop().Dispose();
            _staticCache.Clear();
            if (_cacheLoss.IsCreated)
                _cacheLoss.Dispose();
            if (_cacheFraction.IsCreated)
                _cacheFraction.Dispose();
            _outside.Dispose();
            _outside = default;
            _boundaryCells = default;
            _voxelizer?.Dispose();
            _voxelizer = null;
            _cellSlotsUsed = 0;
            _cellSlotsCapacity = 0;
        }

        // ---- per frame ------------------------------------------------------------------------------------------------------------------
        private void TickObstacles(float now)
        {
            CollectStamps();
            if (!IsReady)
                return;

            _transformsSynced = false;
            SyncObstacleRegistry(now);
            long poseStart = Stopwatch.GetTimestamp();
            CheckPoses(now);
            LastPoseCheckMs = (Stopwatch.GetTimestamp() - poseStart) * 1000.0 / Stopwatch.Frequency;
            if (_regions.Count == 0 && _prewarm.Count == 0)
                return;

            var timer = MsTimer.Start();
            int done = 0;
            if (_regions.Count > 0)
            {
                // A region that needs a bigger pool waits until nothing is in flight. Fills that keep starting could keep that from ever
                // happening: after DrainAfterFrames frames of waiting no new fill starts (they queue, see ScheduleFill and
                // UpdateListenerFields) until the pool has grown.
                if (!_waitingForGrowth || TryGrowPool())
                {
                    // Another region only starts when the average one still fits in the budget (a door costs 0.3-0.8 ms: two of them in one
                    // frame would be the worst frame of the game); one runs per frame at least.
                    while (_regions.Count > 0 && (done == 0 || timer.ElapsedMs + _regionCostMs < _dynamicBudgetMs))
                    {
                        double regionStarted = timer.ElapsedMs;
                        if (!ProcessRegion(_regions[0], _fillMode == FillMode.Immediate))
                        {
                            _waitingForGrowth = true;
                            _growthWaitFrames++;
                            if (!TryGrowPool())
                            {
                                NoteGrowthWait();
                                break;
                            }

                            continue;
                        }

                        _regions.RemoveAt(0);
                        done++;
                        double cost = timer.ElapsedMs - regionStarted;
                        _regionCostMs = _regionCostMs <= 0.0 ? cost : _regionCostMs * 0.75 + cost * 0.25;
                    }
                }
                else
                {
                    _growthWaitFrames++;
                    NoteGrowthWait();
                }
            }

            if (!_draining && _deferredFills.Count > 0)
                DispatchDeferredFills(); // after the stamps above: they run after the stamp in turn

            // What is left of the budget goes to pre-warming the static cache (a slice at a time; one per frame at least when nothing else ran).
            int slices = 0;
            while (_prewarm.Count > 0 && ((slices == 0 && done == 0) || timer.ElapsedMs < _dynamicBudgetMs))
            {
                if (!PrewarmSlice(_prewarm.Dequeue()))
                    break; // stamps in flight read the cache: next frame
                slices++;
            }
        }

        private void NoteGrowthWait()
        {
            if (_growthWaitFrames >= DrainAfterFrames && _fillMode == FillMode.Scheduled)
                _draining = true;
        }

        /// <summary>
        /// Processes every queued obstacle region now (no budget) and waits for the stamps. Blocks: for tests, tools and loading screens
        /// (like <see cref="CompleteAllFills"/>).
        /// </summary>
        public void CompleteObstacleUpdates()
        {
            if (!IsReady)
                return;
            _transformsSynced = false;
            SyncObstacleRegistry(Now);
            ProcessAllPrewarmNow();
            ProcessAllRegionsNow();
            CompleteGridWrites();
            CollectStamps();
            if (!_draining)
                DispatchDeferredFills();
        }

        private void ProcessAllRegionsNow()
        {
            while (_regions.Count > 0)
            {
                if (!ProcessRegion(_regions[0], true))
                {
                    CompleteGridWrites();
                    foreach (NoiseEvent noise in _events)
                        noise.Complete();
                    CompleteListenerFillJobs();
                    _fillsInFlight.Complete();
                    _fillsInFlight = default;
                    CollectStamps();
                    GrowPool();
                    continue;
                }

                _regions.RemoveAt(0);
            }
        }

        /// <summary>Waits for the latest stamp (and the fills before it). Only where waiting is allowed: Immediate mode, tools, shutdown.</summary>
        private void CompleteGridWrites()
        {
            _stampHandle.Complete();
            _stampHandle = default;
        }

        /// <summary>True when no stamp is writing the grid any more (it is then synced, so the main thread may read the grid). Never waits.</summary>
        private bool TryCompleteGridWrites()
        {
            if (!_stampHandle.IsCompleted)
                return false;
            _stampHandle.Complete();
            _stampHandle = default;
            return true;
        }

        private void CollectStamps()
        {
            for (int i = _stamps.Count - 1; i >= 0; i--)
            {
                PendingStamp stamp = _stamps[i];
                if (!stamp.Handle.IsCompleted)
                    continue;
                stamp.Handle.Complete();
                stamp.Handle = default;
                _stampPool.Push(stamp);
                _stamps.RemoveAt(i);
            }

            if (_fillsInFlight.IsCompleted)
            {
                _fillsInFlight.Complete();
                _fillsInFlight = default;
            }
        }

        private void SyncObstacleRegistry(float now)
        {
            if (_seenDynamicVersion == PerceptionMaterial.DynamicVersion)
                return;
            _seenDynamicVersion = PerceptionMaterial.DynamicVersion;

            _registrySet.Clear();
            IReadOnlyList<PerceptionMaterial> registered = PerceptionMaterial.DynamicObstacles;
            for (int i = 0; i < registered.Count; i++)
            {
                if (registered[i] != null)
                    _registrySet.Add(registered[i]);
            }

            // Gone (disabled or destroyed): re-measure where it was, as if it opened.
            for (int i = _obstacles.Count - 1; i >= 0; i--)
            {
                ObstacleState state = _obstacles[i];
                if (state.Material != null && _registrySet.Contains(state.Material))
                    continue;
                if (state.HasBox)
                    Enqueue(state.Box);
                _obstacleIndex.Remove(state.Material);
                _obstacles.RemoveAt(i);
            }

            foreach (PerceptionMaterial material in _registrySet)
            {
                if (_obstacleIndex.ContainsKey(material))
                    continue;
                var state = new ObstacleState { Material = material, Transform = material.transform };
                LoadColliders(state);
                _obstacles.Add(state);
                _obstacleIndex.Add(material, state);
                Remeasure(state, now);
                QueuePrewarm(state);
            }
        }

        private static void LoadColliders(ObstacleState state)
        {
            state.Material.GetColliders(state.Colliders);
            state.ColliderVersion = state.Material.ColliderVersion;
            state.Watched.Clear();
            state.Watched.Add(new Watch { Transform = state.Transform });
            foreach (Collider collider in state.Colliders)
            {
                if (collider == null)
                    continue;
                Transform transform = collider.transform;
                bool known = false;
                foreach (Watch watch in state.Watched)
                    known |= watch.Transform == transform;
                if (!known)
                    state.Watched.Add(new Watch { Transform = transform });
            }
        }

        private void CheckPoses(float now)
        {
            for (int i = 0; i < _obstacles.Count; i++)
            {
                ObstacleState state = _obstacles[i];
                PerceptionMaterial material = state.Material;
                if (state.Transform == null || material == null)
                    continue;

                if (state.ColliderVersion != material.ColliderVersion)
                {
                    // Colliders added or removed (RefreshColliders): re-read them and measure at once, old and new shape.
                    LoadColliders(state);
                    Remeasure(state, now);
                    QueuePrewarm(state);
                    continue;
                }

                // Every cached collider's transform counts, so an animated child collider triggers a re-measure too.
                bool moved = false;
                bool changed = false;
                foreach (Watch watch in state.Watched)
                {
                    if (watch.Transform == null)
                        continue;
                    watch.Transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
                    Vector3 scale = watch.Transform.lossyScale;
                    if ((position - watch.SeenPosition).sqrMagnitude > 1e-8f || Quaternion.Angle(rotation, watch.SeenRotation) > 0.01f
                        || (scale - watch.SeenScale).sqrMagnitude > 1e-8f)
                    {
                        watch.SeenPosition = position;
                        watch.SeenRotation = rotation;
                        watch.SeenScale = scale;
                        moved = true;
                    }

                    changed |= DiffersFromMeasured(watch, material, position, rotation, scale);
                }

                if (moved)
                    state.LastChange = now;

                if (now < state.LastChange || now < state.LastMeasure)
                {
                    // The clock went back (a manual clock set after load): restart the timers from now.
                    state.LastChange = Mathf.Min(state.LastChange, now);
                    state.LastMeasure = Mathf.Min(state.LastMeasure, now);
                }

                // A dirty obstacle (overlaid in another pose by someone else's stamp) is measured once it is still, even at its old pose.
                if (!changed && !state.Dirty)
                    continue;

                bool settled = now - state.LastChange >= material.StationaryTime;
                bool periodic = changed && material.UpdateWhileMoving > 0f && now - state.LastMeasure >= material.UpdateWhileMoving;
                if (settled || periodic)
                    Remeasure(state, now);
            }
        }

        private static bool DiffersFromMeasured(Watch watch, PerceptionMaterial material, Vector3 position, Quaternion rotation, Vector3 scale) =>
            (position - watch.MeasuredPosition).magnitude > material.MoveThreshold
            || Quaternion.Angle(rotation, watch.MeasuredRotation) > material.RotateThreshold
            || (scale - watch.MeasuredScale).magnitude > material.MoveThreshold;

        /// <summary>True when any watched transform is beyond the move / rotate thresholds from the pose the obstacle was last measured in.</summary>
        private static bool PoseDiffersFromMeasured(ObstacleState state)
        {
            foreach (Watch watch in state.Watched)
            {
                if (watch.Transform == null)
                    continue;
                watch.Transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
                if (DiffersFromMeasured(watch, state.Material, position, rotation, watch.Transform.lossyScale))
                    return true;
            }

            return false;
        }

        /// <summary>Notes that a region was stamped with this obstacle overlaid at the cells of <paramref name="bounds"/> in a pose it was not measured in.</summary>
        private void MarkDirty(ObstacleState state, Bounds bounds)
        {
            CellBox box = BoundsToCells(bounds);
            state.DirtyBox = state.HasDirtyBox ? state.DirtyBox.Union(box) : box;
            state.HasDirtyBox = true;
            state.Dirty = true;
        }

        /// <summary>Queues the cells under the obstacle at its last measured pose and now, and makes now the measured pose.</summary>
        private void Remeasure(ObstacleState state, float now)
        {
            if (!_transformsSynced)
            {
                long syncStart = Stopwatch.GetTimestamp();
                Physics.SyncTransforms();
                LastSyncMs = (Stopwatch.GetTimestamp() - syncStart) * 1000.0 / Stopwatch.Frequency;
                _transformsSynced = true;
            }

            foreach (Watch watch in state.Watched)
            {
                if (watch.Transform == null)
                    continue;
                watch.Transform.GetPositionAndRotation(out Vector3 position, out Quaternion rotation);
                Vector3 scale = watch.Transform.lossyScale;
                watch.MeasuredPosition = watch.SeenPosition = position;
                watch.MeasuredRotation = watch.SeenRotation = rotation;
                watch.MeasuredScale = watch.SeenScale = scale;
            }

            state.LastMeasure = now;
            state.LastChange = now;

            bool hadBox = state.HasBox;
            CellBox old = state.Box;
            state.HasBox = TryCellBox(state, out state.Box);
            // Old and new pose (and the cells another stamp overlaid it in): the queue merges what touches (a door swinging) within the
            // region cap and keeps what is far apart (a jump) separate.
            if (hadBox)
                Enqueue(old);
            if (state.HasBox)
                Enqueue(state.Box);
            if (state.HasDirtyBox)
                Enqueue(state.DirtyBox);
            state.Dirty = false;
            state.HasDirtyBox = false;
        }

        /// <summary>The cells the obstacle's colliders touch, with the voxel arithmetic the voxelizer uses.</summary>
        private bool TryCellBox(ObstacleState state, out CellBox box)
        {
            box = default;
            if (!TryBounds(state, out Bounds bounds))
                return false;

            box = BoundsToCells(bounds);
            return true;
        }

        private CellBox BoundsToCells(Bounds bounds)
        {
            int n = _grid.BakedSubdivisions;
            float voxel = _grid.BakedGeometryCellSize;
            Vector3 origin = _grid.Origin;
            Vector3Int lo = Vector3Int.FloorToInt((bounds.min - origin) / voxel);
            Vector3Int hi = Vector3Int.CeilToInt((bounds.max - origin) / voxel) - Vector3Int.one;
            return new CellBox(FloorDiv(new int3(lo.x, lo.y, lo.z), n), FloorDiv(new int3(hi.x, hi.y, hi.z), n));
        }

        private static int3 FloorDiv(int3 v, int n) => (int3)math.floor((float3)v / n);

        private static bool TryBounds(ObstacleState state, out Bounds bounds) => TryBounds(state.Colliders, out bounds);

        private static bool TryBounds(List<Collider> colliders, out Bounds bounds)
        {
            bounds = default;
            bool any = false;
            foreach (Collider collider in colliders)
            {
                if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy)
                    continue;
                if (any)
                {
                    bounds.Encapsulate(collider.bounds);
                }
                else
                {
                    bounds = collider.bounds;
                    any = true;
                }
            }

            return any;
        }

        private static bool ExceedsCap(in CellBox box) => math.any(box.Size > RegionCapCells);

        /// <summary>
        /// Queues a region, merged with every queued region it overlaps or touches as long as the merged box stays within
        /// <see cref="RegionCapCells"/> cells on every axis (otherwise they stay separate). A region bigger than the cap is split first.
        /// </summary>
        private void Enqueue(CellBox box)
        {
            if (ExceedsCap(box))
            {
                EnqueueChunks(box);
                return;
            }

            for (int i = _regions.Count - 1; i >= 0; i--)
            {
                if (!_regions[i].Touches(box))
                    continue;
                CellBox union = box.Union(_regions[i]);
                if (ExceedsCap(union))
                    continue;
                box = union;
                _regions.RemoveAt(i);
                i = _regions.Count; // the grown box may touch earlier ones now
            }

            _regions.Add(box);
        }

        /// <summary>Splits a region bigger than the cap into chunks aligned to <see cref="RegionCapCells"/> cells (2 bricks) and queues them.</summary>
        private void EnqueueChunks(CellBox box)
        {
            // Cells outside the grid are never stamped (the face box is clamped to it): do not make chunks for them.
            int3 lo = math.max(box.Min, 0);
            int3 hi = math.min(box.Max, _view.CellDims - 1);
            if (math.any(hi < lo))
                return;

            int3 first = lo / RegionCapCells;
            int3 last = hi / RegionCapCells;
            for (int z = first.z; z <= last.z; z++)
            for (int y = first.y; y <= last.y; y++)
            for (int x = first.x; x <= last.x; x++)
            {
                int3 cell = new int3(x, y, z) * RegionCapCells;
                Enqueue(new CellBox(math.max(lo, cell), math.min(hi, cell + (RegionCapCells - 1))));
            }
        }

        // ---- one region -----------------------------------------------------------------------------------------------------------------
        /// <summary>
        /// Rasterizes the region (main thread) and starts its face bake and stamp (worker; run at once when <paramref name="runNow"/>).
        /// Returns false when the spare pool cannot hold the bricks it may need (the region waits for <see cref="TryGrowPool"/>).
        /// </summary>
        private bool ProcessRegion(CellBox region, bool runNow)
        {
            int3 dims = _view.CellDims;
            // Faces live on their lower cell: the region's cells and the ring below them. Voxels: one more ring above (both anchors).
            int3 fMin = math.max(region.Min - 1, 0);
            int3 fMax = math.min(region.Max, dims - 1);
            if (math.any(fMax < fMin))
                return true;
            int3 fSize = fMax - fMin + 1;

            var slotTimer = MsTimer.Start();
            if (!ReserveSlots(fMin, fMax))
                return false;
            double slotsMs = slotTimer.ElapsedMs;
            var regionTimer = MsTimer.Start();

            RegionsProcessed++;
            LargestRegionExtent = math.max(LargestRegionExtent, math.cmax(region.Size));

            var timer = MsTimer.Start();
            int n = _grid.BakedSubdivisions;
            float voxel = _grid.BakedGeometryCellSize;
            Vector3 origin = _grid.Origin;
            int3 vSize = fSize + 1;
            var regionMin = new Vector3Int(fMin.x * n, fMin.y * n, fMin.z * n);
            var regionSize = new Vector3Int(vSize.x * n, vSize.y * n, vSize.z * n);
            int count = vSize.x * vSize.y * vSize.z * n * n * n;
            int cellCount = vSize.x * vSize.y * vSize.z;

            // Capture every enabled obstacle near the region (its colliders, any layer): box, sphere and capsule colliders become plain data.
            Vector3 boxMin = origin + (Vector3)regionMin * voxel;
            var regionBounds = new Bounds();
            regionBounds.SetMinMax(boxMin, boxMin + (Vector3)regionSize * voxel);
            bool analytic = CaptureObstacles(regionBounds, voxel);

            long side = (RegionCapCells + 2) * n; // the voxels of the biggest region the cap allows (its face box plus the rings)
            int maxVoxels = (int)math.min(int.MaxValue, side * side * side);
            PendingStamp stamp = _stampPool.Count > 0 ? _stampPool.Pop() : new PendingStamp();
            stamp.Prepare(count, fSize.x * fSize.y * fSize.z * HearingGridData.CellStride, _newCells, _newMasks, maxVoxels, ref StampArrayAllocations);
            stamp.PrepareVoxelInputs(cellCount, analytic ? _shapeStaging.Count : 0, ref StampArrayAllocations);
            bool cached = TryBuildBlocks(fMin, vSize, stamp.Blocks);
            bool voxelJob = analytic && cached;
            double captureMs = 0.0;
            double staticMs = 0.0;
            double overlayMs = 0.0;

            if (voxelJob)
            {
                for (int i = 0; i < _shapeStaging.Count; i++)
                    stamp.Shapes[i] = _shapeStaging[i];
                captureMs = timer.ElapsedMs;
                VoxelJobRegions++;
            }
            else
            {
                // Main-thread path (a mesh collider among the obstacles, or static voxels not cached yet): rasterize like the bake does.
                MainThreadRasterizedRegions++;
                if (cached)
                {
                    _voxelizer.Prepare(regionMin, regionSize);
                    new RegionVoxelJob
                    {
                        Blocks = stamp.Blocks,
                        CacheLoss = _cacheLoss.AsArray(),
                        CacheFraction = _cacheFraction.AsArray(),
                        Shapes = stamp.Shapes,
                        CellCount = vSize,
                        RegionSize = new int3(regionSize.x, regionSize.y, regionSize.z),
                        RegionMin = new int3(regionMin.x, regionMin.y, regionMin.z),
                        Subdivisions = n,
                        Origin = origin,
                        VoxelSize = voxel,
                        SubSamples = _settings.SubSamples,
                        Loss = _voxelizer.Loss.GetSubArray(0, count),
                        Fraction = _voxelizer.Fraction.GetSubArray(0, count),
                    }.Run();
                }
                else
                {
                    RasterizeAndCacheStatic(fMin, vSize, regionMin, regionSize, origin, voxel, n);
                }

                staticMs = timer.ElapsedMs;
                for (int i = 0; i < _overlapping.Count; i++)
                    _voxelizer.RasterizeColliders(_settings, origin, voxel, _overlapping[i].Colliders);
                overlayMs = timer.ElapsedMs;
                NativeArray<float>.Copy(_voxelizer.Loss, stamp.Loss, count);
                NativeArray<float>.Copy(_voxelizer.Fraction, stamp.Fraction, count);
            }

            double rasterizeMs = timer.ElapsedMs;

            RegionVoxelJob regionVoxels = default;
            if (voxelJob)
            {
                regionVoxels = new RegionVoxelJob
                {
                    Blocks = stamp.Blocks,
                    CacheLoss = _cacheLoss.AsArray(),
                    CacheFraction = _cacheFraction.AsArray(),
                    Shapes = stamp.Shapes,
                    CellCount = vSize,
                    RegionSize = new int3(regionSize.x, regionSize.y, regionSize.z),
                    RegionMin = new int3(regionMin.x, regionMin.y, regionMin.z),
                    Subdivisions = n,
                    Origin = origin,
                    VoxelSize = voxel,
                    SubSamples = _settings.SubSamples,
                    Loss = stamp.Loss,
                    Fraction = stamp.Fraction,
                };
            }

            var face = new FaceBakeJob
            {
                Loss = stamp.Loss,
                Fraction = stamp.Fraction,
                RegionSize = new int3(regionSize.x, regionSize.y, regionSize.z),
                CellCount = fSize,
                Subdivisions = n,
                DbPerUnit = _settings.DbPerUnit,
                Cells = stamp.Faces,
                Stats = stamp.FaceStats,
            };

            var write = new GridStampJob
            {
                BrickMap = _brickMap,
                Cells = _cells,
                MoveSlots = _moves.BrickSlots,
                Masks = _moves.Masks,
                BoundaryOf = _moves.BoundaryOf,
                Boundary = _boundaryCells,
                BoundaryIndex = _boundary.Index,
                Outside = _outside,
                Faces = stamp.Faces,
                BoxMin = fMin,
                BoxSize = fSize,
                NewCellSlots = stamp.NewCells,
                NewMaskSlots = stamp.NewMasks,
                BrickDims = _view.BrickDims,
                DbPerUnit = _view.DbPerUnit,
                Stats = stamp.Stats,
            };

            var timing = new ObstacleTiming
            {
                RasterizeMs = rasterizeMs,
                CaptureMs = captureMs,
                VoxelJob = voxelJob,
                SlotsMs = slotsMs,
                StaticMs = staticMs,
                OverlayMs = overlayMs - staticMs,
                CopyMs = rasterizeMs - overlayMs,
                StaticCached = cached,
                Cells = fSize.x * fSize.y * fSize.z,
                Voxels = count,
            };
            if (runNow)
            {
                CompleteGridWrites();
                _fillsInFlight.Complete();
                _fillsInFlight = default;
                if (voxelJob)
                {
                    timer.Restart();
                    regionVoxels.Run();
                    timing.VoxelMs = timer.ElapsedMs;
                }

                timer.Restart();
                face.Run();
                timing.FaceMs = timer.ElapsedMs;
                timer.Restart();
                write.Run();
                timing.StampMs = timer.ElapsedMs;
                ImmediateWorkerMs += timing.VoxelMs + timing.FaceMs + timing.StampMs;
                _stampPool.Push(stamp);
            }
            else
            {
                // The voxel job reads only the cache and the captured shapes; the face bake reads only its own voxels. The stamp waits for
                // it, for every fill in flight and for the previous stamp.
                JobHandle voxelHandle = default;
                if (voxelJob)
                {
                    voxelHandle = regionVoxels.Schedule();
                    _cacheReaders = JobHandle.CombineDependencies(_cacheReaders, voxelHandle);
                }

                JobHandle faceHandle = face.Schedule(voxelHandle);
                JobHandle before = JobHandle.CombineDependencies(faceHandle, _fillsInFlight, _stampHandle);
                stamp.Handle = write.Schedule(before);
                _stampHandle = stamp.Handle;
                _fillsInFlight = default; // the stamp depends on them: the next stamp does through it
                _stamps.Add(stamp);
                JobHandle.ScheduleBatchedJobs();
            }

            LastObstacleTiming = timing;
            StampsScheduled++;
            GridVersion++;

            // Masks change one cell around the faces: refill what reached those bricks; tell listener fields.
            int3 brickMin = math.max(fMin - 1, 0) >> 3;
            int3 brickMax = math.min(fMax + 1, dims - 1) >> 3;
            RequestRefillTouching(brickMin, brickMax);
            MarkListenerFieldsTouching(brickMin, brickMax);
            GridChanged?.Invoke(brickMin, brickMax);
            LastObstacleTiming.RegionMs = slotsMs + regionTimer.ElapsedMs;
            return true;
        }

        /// <summary>
        /// Captures every enabled obstacle that overlaps <paramref name="regionBounds"/> into <see cref="_shapeStaging"/> (box, sphere and capsule
        /// colliders as plain data, with their loss per voxel) and <see cref="_overlapping"/>, and marks the ones overlaid in a pose they were not
        /// measured in. Returns false when any of them has another kind of collider (a mesh: measured with physics queries on the main thread).
        /// </summary>
        private bool CaptureObstacles(in Bounds regionBounds, float voxel)
        {
            _shapeStaging.Clear();
            _overlapping.Clear();
            bool analytic = true;
            for (int i = 0; i < _obstacles.Count; i++)
            {
                ObstacleState state = _obstacles[i];
                int start = _shapeStaging.Count;
                bool any = false;
                bool statesAnalytic = true;
                Bounds bounds = default;
                List<Collider> colliders = state.Colliders;
                for (int c = 0; c < colliders.Count; c++)
                {
                    Collider collider = colliders[c];
                    if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy)
                        continue;

                    Bounds colliderBounds = collider.bounds;
                    if (any)
                    {
                        bounds.Encapsulate(colliderBounds);
                    }
                    else
                    {
                        bounds = colliderBounds;
                        any = true;
                    }

                    if (!statesAnalytic)
                        continue;
                    if (!VoxelShape.TryFrom(collider, colliderBounds, out VoxelShape shape))
                    {
                        statesAnalytic = false;
                        continue;
                    }

                    PerceptionMaterial perception = PerceptionMaterial.Find(collider);
                    PerceptionMaterialData materialData = perception != null ? perception.Data : null;
                    float suppression = materialData != null ? materialData.SoundSuppression : _settings.DefaultSuppression;
                    shape.PerVoxel = _settings.DbPerMetre(suppression) * voxel;
                    _shapeStaging.Add(shape);
                }

                if (!any || !bounds.Intersects(regionBounds))
                {
                    _shapeStaging.RemoveRange(start, _shapeStaging.Count - start);
                    continue;
                }

                _overlapping.Add(state);
                analytic &= statesAnalytic;
                // Overlaid in a pose it was not measured in: these cells now hold that pose, so it is measured again once still.
                if (PoseDiffersFromMeasured(state))
                    MarkDirty(state, bounds);
            }

            return analytic;
        }

        /// <summary>
        /// Every air brick of the face box gets a cell slot (it may be written), and every free-air brick (no masks) next to one gets a
        /// mask slot. Decided here from the main thread's mirror of the brick map; the stamp job applies it.
        /// </summary>
        private bool ReserveSlots(int3 fMin, int3 fMax)
        {
            _newCells.Clear();
            _newMasks.Clear();
            int3 bricks = _view.BrickDims;
            int3 bMin = fMin >> 3;
            int3 bMax = fMax >> 3;
            for (int z = bMin.z; z <= bMax.z; z++)
            for (int y = bMin.y; y <= bMax.y; y++)
            for (int x = bMin.x; x <= bMax.x; x++)
            {
                int brick = x + y * bricks.x + z * bricks.x * bricks.y;
                if (_mirrorBrickMap[brick] != HearingGridData.BrickAir)
                    continue;
                _newCells.Add(new int2(brick, _cellSlotsUsed + _newCells.Count));

                for (int i = 0; i < 27; i++)
                {
                    int3 nb = new int3(x, y, z) + new int3(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1);
                    if (math.any(nb < 0) || math.any(nb >= bricks))
                        continue;
                    int linear = nb.x + nb.y * bricks.x + nb.z * bricks.x * bricks.y;
                    if (_mirrorMoveSlots[linear] != MoveTable.FreeBrick || Contains(_newMasks, linear))
                        continue;
                    _newMasks.Add(new int2(linear, _moves.UsedSlots + _newMasks.Count));
                }
            }

            if (_cellSlotsUsed + _newCells.Count > _cellSlotsCapacity || _moves.UsedSlots + _newMasks.Count > _moves.Capacity)
            {
                _needCells = _newCells.Count; // what the region needs: the growth is at least that much
                _needMasks = _newMasks.Count;
                return false;
            }

            foreach (int2 entry in _newCells)
                _mirrorBrickMap[entry.x] = entry.y;
            foreach (int2 entry in _newMasks)
                _mirrorMoveSlots[entry.x] = entry.y;
            _cellSlotsUsed += _newCells.Count;
            _moves.UsedSlots += _newMasks.Count;
            return true;
        }

        private static bool Contains(List<int2> list, int brick)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].x == brick)
                    return true;
            }

            return false;
        }

        // ---- pre-warming the static voxel cache -----------------------------------------------------------------------------------------
        private const int PrewarmSliceCells = 4;

        /// <summary>
        /// Queues, in slices of a few cells, every cell the obstacle's colliders could reach: its bounds grown by its largest extent in every
        /// direction (a door swinging about any hinge; the horizontal diagonal counts for yaw) plus <see cref="PerceptionMaterial.SweepMargin"/>,
        /// plus the rings the region logic uses (faces on the cell below, voxels one cell above).
        /// </summary>
        private void QueuePrewarm(ObstacleState state)
        {
            if (!TryBounds(state, out Bounds bounds) || !TrySwingCells(bounds, state.Material.SweepMargin, _view.CellDims, out int3 lo, out int3 hi))
                return;

            for (int z = lo.z; z <= hi.z; z += PrewarmSliceCells)
            for (int y = lo.y; y <= hi.y; y += PrewarmSliceCells)
            for (int x = lo.x; x <= hi.x; x += PrewarmSliceCells)
            {
                var min = new int3(x, y, z);
                _prewarm.Enqueue(new CellBox(min, math.min(min + (PrewarmSliceCells - 1), hi)));
            }
        }

        /// <summary>
        /// The cells an obstacle can ever reach (<paramref name="bounds"/> grown by its largest extent in every direction plus the sweep
        /// margin), with the rings the region logic uses: <paramref name="lo"/> / <paramref name="hi"/> inclusive, clamped to the grid
        /// (<c>hi</c> may be one past the last cell: the voxel ring). False when the box is empty. The pre-warm and the pool sizing use the same box.
        /// </summary>
        private bool TrySwingCells(Bounds bounds, Vector3 margin, int3 dims, out int3 lo, out int3 hi)
        {
            Vector3 size = bounds.size;
            float reach = Mathf.Max(size.y, Mathf.Sqrt(size.x * size.x + size.z * size.z));
            bounds.Expand(new Vector3(2f * (reach + margin.x), 2f * (reach + margin.y), 2f * (reach + margin.z)));
            CellBox box = BoundsToCells(bounds);
            lo = math.max(box.Min - 1, 0);
            hi = math.min(box.Max, dims - 1) + 1;
            return !math.any(hi < lo);
        }

        // ---- spare pool sizing at load ----------------------------------------------------------------------------------------------
        /// <summary>
        /// Sizes the spare pools (cell bricks and mask slots the stamps take from) from the obstacles that exist at load: the cell spare is
        /// the number of air bricks in the union of their swing boxes (the boxes the static voxel pre-warm uses), the mask spare the number
        /// of free-air bricks the stamp would give mask slots to when those air bricks get slots (the same rule <see cref="ReserveSlots"/> uses),
        /// both plus 25% and never below the defaults. Obstacles that exist at load then never make the pool grow.
        /// </summary>
        private void SizeSparePools(HearingGridData grid)
        {
            _spareCells = SpareCellBricks;
            _spareMasks = SpareMaskSlots;
            if (SpareSlotsOverride >= 0)
            {
                _spareCells = _spareMasks = SpareSlotsOverride;
                return;
            }

            IReadOnlyList<PerceptionMaterial> obstacles = PerceptionMaterial.DynamicObstacles;
            if (obstacles.Count == 0)
                return;

            Vector3Int brickDims = grid.BrickDims;
            var bricks = new int3(brickDims.x, brickDims.y, brickDims.z);
            int3 dims = bricks * HearingGridData.BrickSize;
            int[] map = grid.BrickMap;
            var swing = new bool[map.Length];
            Physics.SyncTransforms(); // collider bounds are read below

            for (int i = 0; i < obstacles.Count; i++)
            {
                PerceptionMaterial material = obstacles[i];
                if (material == null)
                    continue;
                material.GetColliders(_sizingColliders);
                if (!TryBounds(_sizingColliders, out Bounds bounds) || !TrySwingCells(bounds, material.SweepMargin, dims, out int3 lo, out int3 hi))
                    continue;

                int3 bMin = math.min(lo, dims - 1) >> 3;
                int3 bMax = math.min(hi, dims - 1) >> 3;
                for (int z = bMin.z; z <= bMax.z; z++)
                for (int y = bMin.y; y <= bMax.y; y++)
                for (int x = bMin.x; x <= bMax.x; x++)
                    swing[x + y * bricks.x + z * bricks.x * bricks.y] = true;
            }

            _sizingColliders.Clear();
            int cellsNeeded = 0;
            int masksNeeded = 0;
            var masked = new bool[map.Length];
            for (int brick = 0; brick < map.Length; brick++)
            {
                if (!swing[brick] || map[brick] != HearingGridData.BrickAir)
                    continue;

                cellsNeeded++;
                int3 b = new int3(brick % bricks.x, brick / bricks.x % bricks.y, brick / (bricks.x * bricks.y));
                for (int i = 0; i < 27; i++)
                {
                    int3 nb = b + new int3(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1);
                    if (math.any(nb < 0) || math.any(nb >= bricks))
                        continue;
                    int linear = nb.x + nb.y * bricks.x + nb.z * bricks.x * bricks.y;
                    if (masked[linear] || !IsFreeAirBrick(map, bricks, nb))
                        continue;
                    masked[linear] = true;
                    masksNeeded++;
                }
            }

            _spareCells = Mathf.Max(SpareCellBricks, Mathf.CeilToInt(cellsNeeded * SpareHeadroom));
            _spareMasks = Mathf.Max(SpareMaskSlots, Mathf.CeilToInt(masksNeeded * SpareHeadroom));
        }

        /// <summary>True for a brick that has no move masks at load (<see cref="MoveTable.FreeBrick"/>): air with air all around it.</summary>
        private static bool IsFreeAirBrick(int[] map, int3 bricks, int3 brick)
        {
            if (map[brick.x + brick.y * bricks.x + brick.z * bricks.x * bricks.y] != HearingGridData.BrickAir)
                return false;
            for (int i = 0; i < 27; i++)
            {
                int3 n = brick + new int3(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1);
                if (math.any(n < 0) || math.any(n >= bricks))
                    return false;
                if (map[n.x + n.y * bricks.x + n.z * bricks.x * bricks.y] != HearingGridData.BrickAir)
                    return false;
            }

            return true;
        }

        private void ProcessAllPrewarmNow()
        {
            CompleteGridWrites(); // the voxel jobs of earlier stamps read the cache
            while (_prewarm.Count > 0)
                PrewarmSlice(_prewarm.Dequeue());
        }

        /// <summary>
        /// Rasterizes the static voxels of the slice's cells that are not cached yet, and caches them. False (and the slice goes to the back
        /// of the queue) while region voxel jobs are reading the cache: it must not grow under them.
        /// </summary>
        private bool PrewarmSlice(CellBox slice)
        {
            int3 vSize = slice.Max - slice.Min + 1;
            bool missing = false;
            for (int z = slice.Min.z; z <= slice.Max.z && !missing; z++)
            for (int y = slice.Min.y; y <= slice.Max.y && !missing; y++)
            for (int x = slice.Min.x; x <= slice.Max.x && !missing; x++)
                missing = !_staticCache.ContainsKey(new int3(x, y, z));
            if (!missing)
                return true;
            if (!CacheWritable())
            {
                _prewarm.Enqueue(slice);
                return false;
            }

            int n = _grid.BakedSubdivisions;
            var regionMin = new Vector3Int(slice.Min.x * n, slice.Min.y * n, slice.Min.z * n);
            var regionSize = new Vector3Int(vSize.x * n, vSize.y * n, vSize.z * n);
            RasterizeAndCacheStatic(slice.Min, vSize, regionMin, regionSize, _grid.Origin, _grid.BakedGeometryCellSize, n);
            return true;
        }

        /// <summary>
        /// Fills <paramref name="blocks"/> (one per cell of the voxel region) with each cell's block in the static cache
        /// (<see cref="RegionVoxelJob.Air"/> for an empty cell). False as soon as a cell is not cached.
        /// </summary>
        private bool TryBuildBlocks(int3 vMin, int3 vSize, NativeArray<int> blocks)
        {
            int cellCount = vSize.x * vSize.y * vSize.z;
            for (int i = 0; i < cellCount; i++)
            {
                int3 cell = vMin + new int3(i % vSize.x, i / vSize.x % vSize.y, i / (vSize.x * vSize.y));
                if (!_staticCache.TryGetValue(cell, out int block))
                    return false;
                blocks[i] = block;
            }

            return true;
        }

        /// <summary>
        /// True when the static cache may grow: no region voxel job is reading it (syncs them first). Never waits.
        /// </summary>
        private bool CacheWritable()
        {
            if (!_cacheReaders.IsCompleted)
                return false;
            _cacheReaders.Complete();
            _cacheReaders = default;
            return true;
        }

        /// <summary>
        /// Static voxels of the region into the voxelizer, rasterized exactly as the bake does (bake layers, dynamic materials skipped), and
        /// the cells that were not cached yet stored (unless region voxel jobs are reading the cache right now: they are stored by a later
        /// region or pre-warm slice).
        /// </summary>
        private void RasterizeAndCacheStatic(int3 vMin, int3 vSize, Vector3Int regionMin, Vector3Int regionSize, Vector3 origin, float voxel, int n)
        {
            _voxelizer.Rasterize(_settings, origin, voxel, regionMin, regionSize, false);
            if (!CacheWritable())
                return;

            int cellCount = vSize.x * vSize.y * vSize.z;
            var blocks = new NativeArray<int>(cellCount, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < cellCount; i++)
            {
                int3 cell = vMin + new int3(i % vSize.x, i / vSize.x % vSize.y, i / (vSize.x * vSize.y));
                blocks[i] = _staticCache.TryGetValue(cell, out int block) ? CacheJob.Cached : CacheJob.Store;
            }

            new CacheJob
            {
                Loss = _voxelizer.Loss,
                Fraction = _voxelizer.Fraction,
                Blocks = blocks,
                CellCount = vSize,
                RegionSize = new int3(regionSize.x, regionSize.y, regionSize.z),
                Subdivisions = n,
                CacheLoss = _cacheLoss,
                CacheFraction = _cacheFraction,
            }.Run();

            for (int i = 0; i < cellCount; i++)
            {
                if (blocks[i] == CacheJob.Cached)
                    continue;
                int3 cell = vMin + new int3(i % vSize.x, i / vSize.x % vSize.y, i / (vSize.x * vSize.y));
                _staticCache[cell] = blocks[i];
            }

            blocks.Dispose();
        }

        /// <summary>Stores the region's voxels of the cells marked <see cref="Store"/> in the cache (writing back their block index, or <see cref="RegionVoxelJob.Air"/> when the cell is empty).</summary>
        [BurstCompile(CompileSynchronously = true)]
        private struct CacheJob : IJob
        {
            public const int Air = RegionVoxelJob.Air;
            public const int Store = -2;
            public const int Cached = -3;

            public NativeArray<float> Loss;
            public NativeArray<float> Fraction;
            public NativeArray<int> Blocks;
            public int3 CellCount;
            public int3 RegionSize;
            public int Subdivisions;
            public NativeList<float> CacheLoss;
            public NativeList<float> CacheFraction;

            public void Execute()
            {
                int n = Subdivisions;
                int per = n * n * n;
                for (int i = 0; i < Blocks.Length; i++)
                {
                    if (Blocks[i] != Store)
                        continue;

                    int3 cell = new int3(i % CellCount.x, i / CellCount.x % CellCount.y, i / (CellCount.x * CellCount.y));
                    int3 o = cell * n;
                    bool any = false;
                    for (int v = 0; v < per && !any; v++)
                        any = Loss[Index(o, v, n)] != 0f || Fraction[Index(o, v, n)] != 0f;
                    if (!any)
                    {
                        Blocks[i] = Air;
                        continue;
                    }

                    int start = CacheLoss.Length;
                    Blocks[i] = start / per;
                    CacheLoss.ResizeUninitialized(start + per);
                    CacheFraction.ResizeUninitialized(start + per);
                    for (int v = 0; v < per; v++)
                    {
                        int index = Index(o, v, n);
                        CacheLoss[start + v] = Loss[index];
                        CacheFraction[start + v] = Fraction[index];
                    }
                }
            }

            private int Index(int3 o, int v, int n)
            {
                int z = v / (n * n);
                int rest = v - z * n * n;
                int y = rest / n;
                int3 p = o + new int3(rest - y * n, y, z);
                return p.x + RegionSize.x * (p.y + RegionSize.y * p.z);
            }
        }

        // ---- spare pool ----------------------------------------------------------------------------------------------------------------
        /// <summary>Grows the spare pool when nothing is in flight (fills and stamps hold the arrays by value). Never waits.</summary>
        private bool TryGrowPool()
        {
            if (!_stampHandle.IsCompleted || !_fillsInFlight.IsCompleted)
                return false;
            foreach (NoiseEvent noise in _events)
            {
                if (noise.Slot.HasPending && !noise.Slot.Pending.Handle.IsCompleted)
                    return false;
            }

            if (!ListenerFillsIdle())
                return false;

            CompleteGridWrites();
            _fillsInFlight.Complete();
            _fillsInFlight = default;
            foreach (NoiseEvent noise in _events)
            {
                if (noise.Slot.HasPending)
                    noise.Slot.Pending.Handle.Complete();
            }

            CompleteListenerFillJobs(); // all done already (checked above): syncs their handles
            CollectStamps();
            GrowPool();
            return true;
        }

        /// <summary>
        /// Grows both spare pools: the spare part at least doubles and always holds what the waiting region needs (and the default minimum).
        /// Nothing may be in flight (the arrays are replaced).
        /// </summary>
        private void GrowPool()
        {
            int brickBytes = HearingGridData.BrickCells * HearingGridData.CellStride;
            int cellSpare = Mathf.Max(SpareCellBricks, 2 * (_cellSlotsCapacity - _cellSlotsBase), _cellSlotsUsed - _cellSlotsBase + _needCells);
            int cellCapacity = _cellSlotsBase + cellSpare;
            var cells = new NativeArray<byte>(cellCapacity * brickBytes, Allocator.Persistent);
            NativeArray<byte>.Copy(_cells, cells, _cells.Length);
            _cells.Dispose();
            _cells = cells;
            _cellSlotsCapacity = cellCapacity;

            int maskSpare = Mathf.Max(SpareMaskSlots, 2 * (_moves.Capacity - _maskSlotsBase), _moves.UsedSlots - _maskSlotsBase + _needMasks);
            int maskCapacity = _maskSlotsBase + maskSpare;
            var masks = new NativeArray<uint>(maskCapacity * HearingGridData.BrickCells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            var boundaryOf = new NativeArray<int>(maskCapacity * HearingGridData.BrickCells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            NativeArray<uint>.Copy(_moves.Masks, masks, _moves.Masks.Length);
            NativeArray<int>.Copy(_moves.BoundaryOf, boundaryOf, _moves.BoundaryOf.Length);
            _moves.Masks.Dispose();
            _moves.BoundaryOf.Dispose();
            _moves.Masks = masks;
            _moves.BoundaryOf = boundaryOf;
            _moves.Capacity = maskCapacity;

            _view.Cells = _cells;
            _view.MoveMasks = _moves.Masks;
            _view.BoundaryOf = _moves.BoundaryOf;
            _waitingForGrowth = false;
            _growthWaitFrames = 0;
            _draining = false; // the fills held back since start now (TickObstacles / CompleteObstacleUpdates dispatch them)
            PoolGrowths++;
        }

        // ---- reads for tests and the editor view ---------------------------------------------------------------------------------------
        /// <summary>
        /// A byte of the runtime grid (0-2 faces, 3 fill), for tools such as the grid view. False while a stamp job is writing the grid
        /// (never waits).
        /// </summary>
        public bool TryReadCell(int3 cell, int index, out byte value)
        {
            value = 0;
            if (!IsReady || !TryCompleteGridWrites())
                return false;
            value = _view.Read(cell, index);
            return true;
        }

        /// <summary>Tests: a byte of the runtime grid, waiting for stamps first.</summary>
        internal byte ReadRuntimeCell(int3 cell, int index)
        {
            CompleteGridWrites();
            return _view.Read(cell, index);
        }

        internal int RuntimeBrickSlot(int3 cell)
        {
            CompleteGridWrites();
            return _view.Slot(cell);
        }

        internal int RuntimeMoveSlot(int3 cell)
        {
            CompleteGridWrites();
            return _view.InBounds(cell) ? _moves.BrickSlots[_view.BrickLinear(cell)] : MoveTable.OutsideBrick;
        }

        internal bool RuntimeBoundary(int3 cell, out BoundaryCell entry)
        {
            CompleteGridWrites();
            entry = default;
            if (!_boundary.Index.TryGetValue(_view.CellLinear(cell), out int k))
                return false;
            entry = _boundaryCells[k];
            return true;
        }
    }
}
