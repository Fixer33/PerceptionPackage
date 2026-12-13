using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Scene service for grid hearing (the hearing part of the future PerceptionWorld). Holds the baked grid in native memory,
    /// spreads every released noise with a Burst job and answers listeners. One per scene.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    [AddComponentMenu("Fixer33/Perception/Hearing World")]
    public sealed partial class HearingWorld : MonoBehaviour
    {
        public enum FillMode
        {
            /// <summary>
            /// The fill runs as a job on a worker thread and is never waited for: the noise is heard once the job is done
            /// (usually the next frame; a few frames for a gunshot). The main thread only pays to schedule it.
            /// </summary>
            Scheduled,

            /// <summary>The fill runs at once on the calling thread (Burst), and its time is measured. For tests and profiling.</summary>
            Immediate,
        }

        private static HearingWorld _instance;

        [SerializeField] private HearingGridData _grid;
        [SerializeField] private FillMode _fillMode = FillMode.Scheduled;

        [Tooltip("Threshold used to size fills when no listener is registered, dB.")]
        [SerializeField] private float _defaultThresholdDb = 20f;

        [Tooltip("Faces with less loss than this count as open when finding where a noise seems to come from, dB.")]
        [SerializeField, Min(0f)] private float _openCellLossDb = 3f;

        [Tooltip("Stop each fill as soon as every listener that could hear it is reached (much cheaper). Off = fill to the hearing limit, " +
                 "so a listener that walks in while the noise lasts can still hear it, and the debug field shows the whole spread.")]
        [SerializeField] private bool _stopAtListeners = true;

        [Tooltip("Background noise of the whole scene in dB at the ear: a quiet-room floor for believable tuning. Listeners hear nothing " +
                 "more than their masking margin below it. 0 = off.")]
        [SerializeField, Min(0f)] private float _ambientDb;

        private readonly List<NoiseEvent> _events = new();
        private readonly List<(int3 cell, float maxAttenuation)> _targetScratch = new();
        private NativeArray<int3> _noTargets;
        private NativeArray<float> _noTargetLimits;
        private FillPools _pools;
        private int _seenSwaps;
        private NativeArray<int> _brickMap;
        private NativeArray<byte> _cells;
        private MoveTable _moves;
        private NativeList<NoiseSampler.EventView> _eventViews;
        private NativeArray<NoiseSampler.Hit> _hits;
        private bool _viewsDirty;
        private readonly HashSet<int> _activeIds = new();
        private readonly Dictionary<NoiseProfile, EnvelopeEntry> _envelopes = new();
        private bool _dynamicDirty;
        private bool _useManualClock;
        private float _manualTime;

        private readonly List<NativeArray<float>> _retiredTables = new();
        private readonly List<NoiseProfile> _pruneScratch = new();
        private bool _pruneEnvelopes;
        private int _ticksSincePrune;
        private const int PruneEveryTicks = 120;

        private sealed class EnvelopeEntry
        {
            public NativeArray<float> Table;
            public int Version = -1;
        }

        /// <summary>Tests only: envelope tables the world holds now (one per profile, plus replaced ones live events still read).</summary>
        internal int EnvelopeTableCount => _envelopes.Count + _retiredTables.Count;

        /// <summary>Tests only: how many times a continuous event's eligible threshold was recomputed by <see cref="Tick"/> (wake-up check).</summary>
        internal int EligibilityChecks;

        /// <summary>Goes up whenever a noise event starts or ends (listeners prune their caches only then).</summary>
        public int EventsVersion { get; private set; }

        /// <summary>True while the event with this id is active.</summary>
        public bool IsActive(int eventId) => _activeIds.Contains(eventId);

        /// <summary>Tests only: scheduled fills (first fills and refills) wait for this handle (holds a fill back deterministically).</summary>
        internal JobHandle FillDependency;

        /// <summary>
        /// Native containers created by the fill pools (new fields, heaps, stats, exits, targets) plus growths of pooled ones while in use.
        /// After warm-up it stays flat: emitting allocates no native memory.
        /// </summary>
        internal int NativeAllocations => (_pools?.NativeAllocations ?? 0) + (_listenerPools?.NativeAllocations ?? 0);

        /// <summary>Fields in use (in flight or read by events) and fields waiting in the pool.</summary>
        internal int PooledFieldsInUse => _pools?.InUse ?? 0;

        internal int PooledFieldsFree => _pools?.Free ?? 0;

        /// <summary>The ear-cell scratch list a fill started with <see cref="FillRequest.UseTargets"/> reads its targets from.</summary>
        internal List<(int3 cell, float maxAttenuation)> TargetScratch => _targetScratch;
        private VolumeBoundary _boundary;
        private HearingGridView _view;
        private NoiseEvent _lastEvent;

        public static HearingWorld Instance => _instance;

        /// <summary>
        /// The time every hearing calculation uses: <c>Time.time</c> in play, or the manual clock after <see cref="SetManualTime"/>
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

        /// <summary>Scene-wide background noise, dB (0 = off). A listener hears nothing quieter than this minus its masking margin.</summary>
        public float AmbientDb
        {
            get => _ambientDb;
            set => _ambientDb = Mathf.Max(0f, value);
        }

        /// <summary>Makes this world the one <see cref="Instance"/> returns (OnEnable does it in play; edit-mode tests call it).</summary>
        internal void MakeCurrent() => _instance = this;

        public HearingGridData Grid => _grid;
        public HearingGridView View => _view;
        public bool IsReady => _view.IsCreated;
        public IReadOnlyList<NoiseEvent> ActiveEvents => _events;
        public NoiseEvent LastEvent => _lastEvent;

        public FillMode Mode
        {
            get => _fillMode;
            set => _fillMode = value;
        }

        public bool StopAtListeners
        {
            get => _stopAtListeners;
            set => _stopAtListeners = value;
        }

        public float DefaultThresholdDb
        {
            get => _defaultThresholdDb;
            set => _defaultThresholdDb = value;
        }

        private void OnEnable()
        {
            if (_instance == null)
                _instance = this;
            LoadGrid(_grid);
        }

        private void OnDisable()
        {
            ClearEvents();
            DisposeGrid();
            if (_instance == this)
                _instance = null;
        }

        /// <summary>Loads (or reloads after a bake) the grid into native memory. Active noises are dropped.</summary>
        public void LoadGrid(HearingGridData grid)
        {
            ClearEvents();
            DisposeGrid();
            _grid = grid;
            if (grid == null || !grid.IsBaked)
                return;

            _settings = grid.BakedSettings; // what the data was baked with, not the live asset fields
            _noTargets = new NativeArray<int3>(0, Allocator.Persistent);
            _noTargetLimits = new NativeArray<float>(0, Allocator.Persistent);
            _brickMap = new NativeArray<int>(grid.BrickMap, Allocator.Persistent);
            _pools = new FillPools(_brickMap.Length);
            _listenerPools = new FillPools(_brickMap.Length); // own pools: listener fields never count as event fields
            _seenSwaps = _pools.Swaps;
            SizeSparePools(grid); // from the dynamic obstacles that exist now (design 6.7)
            _cells = AllocateCells(grid.Cells);
            Vector3Int bricks = grid.BrickDims;
            _view = new HearingGridView
            {
                BrickMap = _brickMap,
                Cells = _cells,
                BrickDims = new int3(bricks.x, bricks.y, bricks.z),
                CellDims = new int3(bricks.x, bricks.y, bricks.z) * HearingGridData.BrickSize,
                Origin = grid.Origin,
                CellSize = grid.BakedCellSize,
                DbPerUnit = _settings.DbPerUnit,
            };

            _boundary = VolumeBoundary.Build(_view, grid, _settings.DbPerUnit);
            _moves = MoveTable.Build(_view, _boundary, _spareMasks);
            LoadSpareCells = _spareCells;
            LoadSpareMasks = _spareMasks;
            LoadSpareBytes = (long)_spareCells * HearingGridData.BrickCells * HearingGridData.CellStride
                             + (long)_spareMasks * HearingGridData.BrickCells * (sizeof(uint) + sizeof(int));
            _view.MoveSlots = _moves.BrickSlots;
            _view.MoveMasks = _moves.Masks;
            _view.BoundaryOf = _moves.BoundaryOf;
            LoadObstacles(grid); // static outside lookup, spare pool, and every dynamic obstacle measured now (design 6.7)
        }

        /// <summary>Releases a pulse noise with a profile (a continuous profile goes through <see cref="EmitContinuous"/>).</summary>
        public NoiseEvent Emit(Vector3 position, NoiseProfile profile, Object emitter = null, Object instigator = null,
            float levelOverrideDb = float.NaN, Faction faction = null)
        {
            if (profile == null || !IsReady)
                return null;
            if (profile.Mode == NoiseMode.Continuous)
            {
                UnityEngine.Debug.LogWarning($"[Perception] '{profile.name}' is a continuous profile: use EmitContinuous / NoiseEmitter.StartContinuous.", profile);
                return null;
            }

            float db = float.IsNaN(levelOverrideDb) ? profile.LevelDb : levelOverrideDb;
            return EmitCore(position, BuildSpec(profile, db, faction, false), emitter, instigator);
        }

        /// <summary>
        /// Releases a pulse noise without a profile: a flat envelope of <paramref name="duration"/> seconds, no faction or category, and the
        /// wave arrives at once (speed 0). Returns null when nothing can hear it (no grid, or quieter than every listener's threshold).
        /// </summary>
        public unsafe NoiseEvent Emit(Vector3 position, float sourceDb, float maxRadius, float duration, float salience = 0.5f,
            Object emitter = null, Object instigator = null)
        {
            if (!IsReady)
                return null;

            return EmitCore(position, new NoiseSpec
            {
                LevelDb = sourceDb,
                SizingDb = sourceDb,
                MaxRadius = maxRadius,
                EnvelopeSeconds = Mathf.Max(0.05f, duration), // like a pulse profile: a zero-length noise would end before anyone heard it
                Salience = salience,
                LossScale = 1f,
            }, emitter, instigator);
        }

        /// <summary>
        /// Starts a continuous noise (it plays until <see cref="StopContinuous"/>). Its field is sized for
        /// <c>max(profile level, level) - lowest effective threshold</c> and ignores "stop at listeners".
        /// </summary>
        public NoiseEvent EmitContinuous(Vector3 position, NoiseProfile profile, Object emitter = null, Object instigator = null,
            float levelOverrideDb = float.NaN, Faction faction = null)
        {
            if (profile == null || !IsReady)
                return null;

            float db = float.IsNaN(levelOverrideDb) ? profile.LevelDb : levelOverrideDb;
            return EmitCore(position, BuildSpec(profile, db, faction, true), emitter, instigator);
        }

        /// <summary>Starts the release of a continuous noise: it fades over the profile's release time once the stop reaches an ear, then ends.</summary>
        public void StopContinuous(NoiseEvent noise)
        {
            if (noise == null || !noise.IsPlaying)
                return;

            noise.StopTime = Now;
            _dynamicDirty = true;
        }

        /// <summary>Changes the live level of a continuous noise (voice amplitude, an engine revving). Call it every frame if you like.</summary>
        public void SetLevel(NoiseEvent noise, float levelDb)
        {
            if (noise == null || !noise.IsContinuous)
                return;

            // Above the level the latest fill was sized for the field is too small: the next Tick refills it.
            if (levelDb > noise.FieldSizedDb)
                noise.NeedsRefill = true;
            noise.SourceDb = levelDb;
            _dynamicDirty = true;
        }

        /// <summary>
        /// A continuous emitter pushes its position every frame. Stores it on the event and marks <see cref="NoiseEvent.NeedsRefill"/> when
        /// the source is in another cell than the latest fill started from; <see cref="Tick"/> then refills into a second field (swapped in
        /// when its job is done, at most one in flight per event) and moves <see cref="NoiseEvent.FieldPosition"/> with it.
        /// </summary>
        public void MoveContinuous(NoiseEvent noise, Vector3 position)
        {
            if (noise == null || !noise.IsContinuous)
                return;

            noise.Position = position;
            if (IsReady && !math.all(_view.WorldToCell(position) == noise.StartCell))
                noise.NeedsRefill = true;
        }

        private unsafe NoiseSpec BuildSpec(NoiseProfile profile, float levelDb, Faction faction, bool continuous) => new()
        {
            Profile = profile,
            LevelDb = levelDb,
            SizingDb = continuous ? Mathf.Max(profile.LevelDb, levelDb) : levelDb,
            MaxRadius = profile.MaxRadius,
            Continuous = continuous,
            EnvelopeSeconds = profile.EnvelopeSeconds,
            Table = GetEnvelopeTable(profile),
            ReleaseSeconds = profile.ReleaseSeconds,
            Speed = profile.PropagationSpeed,
            Salience = profile.Salience,
            HalfLife = profile.HabituationHalfLife,
            Faction = faction,
            Category = profile.Category,
            LossScale = profile.MaterialLossScale,
            DownwardOnly = profile.DownwardOnly,
        };

        /// <summary>
        /// The 32-sample envelope table of a profile, owned by the world. When the profile's curve changes it gets a NEW table: events
        /// already playing keep reading the old one (consistent <c>EnvLen</c> and gains) until they end and it is pruned.
        /// </summary>
        private unsafe float* GetEnvelopeTable(NoiseProfile profile)
        {
            if (!_envelopes.TryGetValue(profile, out EnvelopeEntry entry))
            {
                entry = new EnvelopeEntry();
                _envelopes.Add(profile, entry);
            }

            if (entry.Version != profile.Version || !entry.Table.IsCreated)
            {
                if (entry.Table.IsCreated)
                    _retiredTables.Add(entry.Table);
                entry.Table = new NativeArray<float>(NoiseProfile.EnvelopeSamples, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                profile.WriteEnvelopeTable(entry.Table);
                entry.Version = profile.Version;
                _pruneEnvelopes = true;
            }

            return (float*)entry.Table.GetUnsafeReadOnlyPtr();
        }

        private unsafe bool TableInUse(float* table)
        {
            for (int i = 0; i < _events.Count; i++)
            {
                if (_events[i].EnvelopeTable == table)
                    return true;
            }

            return false;
        }

        /// <summary>Disposes the tables of destroyed profiles and replaced tables that no live event reads any more.</summary>
        private unsafe void PruneEnvelopeTables()
        {
            _pruneEnvelopes = false;
            _ticksSincePrune = 0;
            for (int i = _retiredTables.Count - 1; i >= 0; i--)
            {
                NativeArray<float> table = _retiredTables[i];
                if (TableInUse((float*)table.GetUnsafeReadOnlyPtr()))
                    continue;
                table.Dispose();
                _retiredTables.RemoveAt(i);
            }

            _pruneScratch.Clear();
            foreach (KeyValuePair<NoiseProfile, EnvelopeEntry> pair in _envelopes)
            {
                // Unity null: the profile object was destroyed.
                if (pair.Key == null && !TableInUse((float*)pair.Value.Table.GetUnsafeReadOnlyPtr()))
                    _pruneScratch.Add(pair.Key);
            }

            foreach (NoiseProfile dead in _pruneScratch)
            {
                _envelopes[dead].Table.Dispose();
                _envelopes.Remove(dead);
            }

            _pruneScratch.Clear();
        }

        private NoiseEvent EmitCore(Vector3 position, in NoiseSpec spec, Object emitter, Object instigator)
        {
            float sizingDb = spec.SizingDb;
            float maxRadius = spec.MaxRadius;

            // Size the fill by what listeners can hear: their EFFECTIVE threshold (asleep adds dB); deaf listeners and listeners that
            // ignore this faction do not count. A pulse stops at the listeners in reach; a continuous noise fills to the lowest threshold
            // of all of them (listeners move while it plays).
            float threshold = float.MaxValue;
            bool fillTargets = false;
            _targetScratch.Clear();

            // Listener fields (design 6.8): a pulse is looked up at its start cell in the field of every listener that covers it.
            // That cell follows the fill job's start rule, which reads the grid: not while a stamp job writes it (then nobody is covered).
            UpdateListenerFields();
            int3 sourceCell = _view.WorldToCell(position);
            bool outdoorSource = _outside.IsOutside(sourceCell);
            int3 lookupCell = sourceCell;
            bool lookupOk = false;
            // A noise that pays only part of the face loss (impacts through floors) cannot be read from the listeners' shared fields: it fills on its own.
            if (!spec.Continuous && spec.LossScale >= 1f && _listenerFieldList.Count > 0)
                lookupOk = outdoorSource || (TryCompleteGridWrites() && FindStartCell(sourceCell, out lookupCell));
            int covered = 0;

            IReadOnlyList<NoiseListener> listeners = NoiseListener.All;
            if (listeners.Count == 0)
            {
                threshold = _defaultThresholdDb;
            }
            else
            {
                bool useTargets = _stopAtListeners && !spec.Continuous;
                bool anyOutdoors = false;
                for (int i = 0; i < listeners.Count; i++)
                {
                    NoiseListener listener = listeners[i];
                    if (!listener.CanHear(spec.Faction, spec.Category))
                        continue;

                    float effective = listener.EffectiveThresholdDb;
                    // Only listeners whose straight-line reach covers them can hear it (a path is never shorter than the straight line).
                    float reach = Mathf.Min(maxRadius, Mathf.Pow(10f, (sizingDb - effective) / 20f));
                    Vector3 ear = listener.EarPosition;
                    if (useTargets && (ear - position).sqrMagnitude > reach * reach)
                        continue;

                    if (lookupOk && IsCovered(listener, _view.WorldToCell(ear), sizingDb - effective, reach))
                    {
                        covered++; // heard through its own field: does not size the fill and is no stop target
                        continue;
                    }

                    if (useTargets)
                    {
                        int3 cell = _view.WorldToCell(ear);
                        if (_outside.IsOutside(cell)) // the static lookup: a stamp job may be writing the grid
                            anyOutdoors = true; // hears the exits: needs the whole fill
                        else
                            _targetScratch.Add((cell, sizingDb - effective));
                    }

                    threshold = Mathf.Min(threshold, effective);
                }

                if (threshold == float.MaxValue && covered == 0)
                {
                    if (!spec.Continuous)
                    {
                        if (IsRecordingExplanations)
                            LogDropped(position, spec, emitter);
                        return null; // nobody can hear it (out of reach, deaf or ignoring it)
                    }
                    threshold = _defaultThresholdDb; // a continuous noise outlives the listeners' state
                }

                fillTargets = useTargets && !anyOutdoors;
            }

            // Every listener that could hear it has it covered: no fill at all, heard through their fields from this frame.
            bool fieldless = threshold == float.MaxValue;
            float maxAttenuation = sizingDb - threshold;
            if (!fieldless && maxAttenuation <= 0f && !spec.Continuous)
            {
                if (covered == 0)
                {
                    if (IsRecordingExplanations)
                        LogDropped(position, spec, emitter);
                    return null;
                }

                fieldless = true; // the rest cannot hear it
            }

            var noise = new NoiseEvent(spec, position, Now, emitter, instigator, _pools);
            noise.OutdoorSource = outdoorSource;
            noise.LookupCell = lookupCell;
            noise.LookupOk = lookupOk;
            noise.EligibleVersion = NoiseListener.ListenersVersion; // the threshold above came from the current listeners
            if (fieldless)
            {
                noise.Fieldless = true;
                noise.FieldThresholdDb = float.MaxValue;
            }
            else
            {
                noise.FieldThresholdDb = threshold;
                ScheduleFill(noise, new FillRequest
                {
                    Position = position,
                    SizingDb = sizingDb,
                    ThresholdDb = threshold,
                    MaxAttenuation = Mathf.Max(0f, maxAttenuation),
                    MaxRadius = maxRadius,
                    UseTargets = fillTargets && _targetScratch.Count > 0,
                    LossScale = noise.MaterialLossScale,
                    DownwardOnly = noise.DownwardOnly,
                });
            }

            _events.Add(noise);
            _activeIds.Add(noise.Id);
            EventsVersion++;
            _lastEvent = noise;
            if (noise.IsComplete || noise.LookupOk)
                _viewsDirty = true; // listener fields can hear it before its own fill is done
            return noise;
        }

        /// <summary>What a fill is for (design 6.3 / 6.4): where from, how far, and which listeners it may stop at.</summary>
        internal struct FillRequest
        {
            public Vector3 Position;

            /// <summary>The level the fill is sized for (recorded on the buffers).</summary>
            public float SizingDb;

            /// <summary>The lowest effective threshold it is sized for (recorded on the buffers).</summary>
            public float ThresholdDb;

            /// <summary>Stop at this much attenuation: <c>SizingDb - ThresholdDb</c>.</summary>
            public float MaxAttenuation;

            /// <summary>Cap on the path length, metres.</summary>
            public float MaxRadius;

            /// <summary>Stop once every listener in <see cref="TargetScratch"/> is reached (a pulse); false = fill to the limit.</summary>
            public bool UseTargets;

            /// <summary>Share of each face's loss the fill pays, 0..1. Always set it (the default 0 means no loss at all); 1 = unscaled, which listener fields always use.</summary>
            public float LossScale;

            /// <summary>The scale applies only to faces crossed going down (-Y moves, in the direction the fill spreads).</summary>
            public bool DownwardOnly;
        }

        /// <summary>
        /// Starts a fill from <paramref name="request"/> on buffers from the pools: scheduled as a job (waits only for
        /// <see cref="FillDependency"/>), or run now in <see cref="FillMode.Immediate"/> (the handle is then already complete).
        /// The caller hands the result to a <see cref="FieldSlot"/> (<see cref="FieldSlot.SetPending"/>), which swaps it in once done.
        /// This is the one entry for emitter fills and refills now, and for listener fields in phase 4.
        /// </summary>
        internal FillBuffers StartFill(in FillRequest request, FillPools pools = null)
        {
            int targetCount = request.UseTargets ? _targetScratch.Count : 0;
            FillBuffers buffers = (pools ?? _pools).Take(targetCount);
            buffers.Position = request.Position;
            buffers.StartCell = _view.WorldToCell(request.Position);
            buffers.OutdoorSource = _outside.IsOutside(buffers.StartCell);
            buffers.SizedDb = request.SizingDb;
            buffers.ThresholdDb = request.ThresholdDb;
            buffers.MaxRadius = request.MaxRadius;
            buffers.MaxAttenuation = request.MaxAttenuation;

            FillScratch scratch = buffers.Scratch;
            for (int i = 0; i < targetCount; i++)
            {
                scratch.TargetCells[i] = _targetScratch[i].cell;
                scratch.TargetLimits[i] = _targetScratch[i].maxAttenuation;
            }

            var job = new NoiseFillJob
            {
                Grid = _view,
                StartCell = buffers.StartCell,
                MaxAttenuation = request.MaxAttenuation,
                MaxPathLength = request.MaxRadius,
                Field = buffers.Field,
                Heap = scratch.Heap,
                Stats = scratch.Stats,
                TargetCells = targetCount > 0 ? scratch.TargetCells.GetSubArray(0, targetCount) : _noTargets,
                TargetMaxAttenuation = targetCount > 0 ? scratch.TargetLimits.GetSubArray(0, targetCount) : _noTargetLimits,
                Boundary = _boundaryCells,
                BoundaryRanges = _boundary.BrickRanges,
                SourcePoint = ((float3)request.Position - _view.Origin) / _view.CellSize,
                OutdoorSource = buffers.OutdoorSource,
                Exits = buffers.Exits,
                MaterialLossScale = request.LossScale,
                DownwardOnly = request.DownwardOnly,
            };

            if (_fillMode == FillMode.Immediate)
            {
                CompleteGridWrites(); // Immediate mode may wait: a stamp still writing the grid finishes first
                var timer = Stopwatch.StartNew();
                job.Run();
                buffers.FillMilliseconds = timer.Elapsed.TotalMilliseconds;
                ImmediateWorkerMs += buffers.FillMilliseconds;
                buffers.Handle = default;
            }
            else
            {
                // After the latest stamp (design 6.7); the next stamp waits for this fill in turn.
                buffers.Handle = job.Schedule(JobHandle.CombineDependencies(FillDependency, _stampHandle));
                _fillsInFlight = JobHandle.CombineDependencies(_fillsInFlight, buffers.Handle);
                JobHandle.ScheduleBatchedJobs();
            }

            return buffers;
        }

        /// <summary>Starts a fill for an event's slot (its first fill or a refill) and notes what it was made for; swaps it in at once in Immediate mode.</summary>
        private void ScheduleFill(NoiseEvent noise, in FillRequest request)
        {
            if (_draining && _fillMode == FillMode.Scheduled)
            {
                DeferFill(noise, request); // the pool is about to grow: no fill may start until it has (see TickObstacles)
                return;
            }

            EmitterFillsStarted++;
            FillBuffers buffers = StartFill(request);
            noise.Slot.SetPending(buffers);
            noise.StartCell = buffers.StartCell;
            noise.FieldSizedDb = request.SizingDb;
            noise.FieldThresholdDb = request.ThresholdDb;
            noise.NeedsRefill = false;
            if (_fillMode == FillMode.Immediate)
                noise.TryComplete();
        }

        // ---- fills held back while the pool grows (design 6.7) ------------------------------------------------------------------------
        private sealed class DeferredFill
        {
            public NoiseEvent Noise;
            public FillRequest Request;
            public readonly List<(int3 cell, float maxAttenuation)> Targets = new();
        }

        private readonly List<DeferredFill> _deferredFills = new();
        private readonly Stack<DeferredFill> _deferredPool = new();

        /// <summary>Tests only: fills waiting for the pool to grow, and how many were ever held back.</summary>
        internal int DeferredFillCount => _deferredFills.Count;

        internal int FillsDeferred;

        /// <summary>Queues an event's first fill (with the stop targets it was made for); <see cref="DispatchDeferredFills"/> starts it in order.</summary>
        private void DeferFill(NoiseEvent noise, in FillRequest request)
        {
            DeferredFill deferred = _deferredPool.Count > 0 ? _deferredPool.Pop() : new DeferredFill();
            deferred.Noise = noise;
            deferred.Request = request;
            deferred.Targets.Clear();
            if (request.UseTargets)
                deferred.Targets.AddRange(_targetScratch);
            _deferredFills.Add(deferred);
            noise.StartCell = _view.WorldToCell(request.Position);
            noise.FieldSizedDb = request.SizingDb;
            noise.FieldThresholdDb = request.ThresholdDb;
            noise.NeedsRefill = false;
            FillsDeferred++;
        }

        /// <summary>Starts the held-back fills in the order they were asked for. A pulse that ended meanwhile gets none.</summary>
        private void DispatchDeferredFills()
        {
            if (_deferredFills.Count == 0)
                return;

            float now = Now;
            for (int i = 0; i < _deferredFills.Count; i++)
            {
                DeferredFill deferred = _deferredFills[i];
                NoiseEvent noise = deferred.Noise;
                _targetScratch.Clear();
                if (deferred.Request.UseTargets)
                    _targetScratch.AddRange(deferred.Targets);

                if (!noise.IsContinuous && now > noise.EndTime)
                {
                    noise.Fieldless = true; // over before its fill could start: nobody hears it any more
                    noise.FieldThresholdDb = float.MaxValue;
                }
                else
                {
                    ScheduleFill(noise, deferred.Request);
                }

                deferred.Noise = null;
                _deferredPool.Push(deferred);
            }

            _deferredFills.Clear();
            _targetScratch.Clear();
        }

        private void ClearDeferredFills()
        {
            foreach (DeferredFill deferred in _deferredFills)
            {
                deferred.Noise = null;
                _deferredPool.Push(deferred);
            }

            _deferredFills.Clear();
        }

        private void LateUpdate() => Tick();

        /// <summary>Start of the frame, before the game's scripts (this component runs early): collects the batched samples scheduled by the last <see cref="Tick"/>.</summary>
        private void Update() => CollectBatchedSamples();

        /// <summary>
        /// Once per frame (LateUpdate calls it; tests call it). Never waits for a job: it
        /// (1) swaps in the fills (first fills and refills) whose jobs are done, so listeners switch to the new field;
        /// (2) ends the events that are over (<see cref="NoiseEvent.EndTime"/> reached on <see cref="Now"/>) and returns their buffers to
        /// the pools; an event with a fill still running (first fill or refill) is kept until its job is done;
        /// (3) starts the refills continuous events asked for (see <see cref="NoiseEvent.NeedsRefill"/>) and the ones a listener waking
        /// up needs: into a second field, at most one in flight per event. In <see cref="FillMode.Immediate"/> a refill runs and is
        /// swapped in right here.
        /// </summary>
        public void Tick()
        {
            long t0 = Stopwatch.GetTimestamp();
            float now = Now;

            // Normally the world's Update has collected the last batch already; a caller that skips it (tests) gets it here when it is done,
            // and no new batch starts while one is still running.
            bool batchBusy = false;
            if (_batchPending && !_collecting)
            {
                if (_batchHandle.IsCompleted)
                    CollectBatchedSamples();
                else
                    batchBusy = true;
            }

            TickObstacles(now); // first: refills it asks for start below, after the stamp
            long t1 = Stopwatch.GetTimestamp();
            UpdateListenerFields(); // collects listener fills, refills moved / stamped ones (after the stamp)
            long t2 = Stopwatch.GetTimestamp();
            float lowest = float.NaN; // lowest threshold of all awake listeners, computed once per tick and only when needed
            for (int i = _events.Count - 1; i >= 0; i--)
            {
                NoiseEvent noise = _events[i];
                noise.TryComplete();
                if (noise.Slot.HasPending)
                    continue; // a fill still running is kept (even past its end time) until its job is done; one refill in flight at most

                if (noise.IsComplete && now > noise.EndTime)
                {
                    _viewsDirty = true;
                    noise.Dispose();
                    _events.RemoveAt(i);
                    _activeIds.Remove(noise.Id);
                    EventsVersion++;
                    _pruneEnvelopes = true;
                    if (_lastEvent == noise)
                        _lastEvent = null;
                    continue;
                }

                if (!noise.IsContinuous || !noise.IsComplete || _draining)
                    continue; // while the pool grows no refill starts: NeedsRefill and the listener check stay as they are

                float threshold = noise.FieldThresholdDb;
                bool refill = noise.NeedsRefill;
                if (!refill)
                {
                    // A listener woke up (or arrived) with a lower threshold than the field was sized for. Only looked at again after
                    // the listeners changed (threshold, state, filters, enabled): not every frame for a listener that cannot hear it.
                    int listenersVersion = NoiseListener.ListenersVersion;
                    if (noise.EligibleVersion != listenersVersion)
                    {
                        noise.EligibleVersion = listenersVersion;
                        if (float.IsNaN(lowest))
                            lowest = NoiseListener.LowestThreshold(_defaultThresholdDb);
                        if (lowest < noise.FieldThresholdDb - ThresholdTolerance)
                        {
                            threshold = EligibleThreshold(noise);
                            refill = threshold < noise.FieldThresholdDb - ThresholdTolerance;
                        }
                    }
                }
                else
                {
                    threshold = EligibleThreshold(noise);
                }

                if (refill)
                    StartRefill(noise, threshold);
            }

            if (_pools != null && _pools.Swaps != _seenSwaps)
                _viewsDirty = true;

            long t3 = Stopwatch.GetTimestamp();
            if (!_batchPending && (_pruneEnvelopes || ++_ticksSincePrune >= PruneEveryTicks))
                PruneEnvelopeTables(); // never while a batch reads the tables

            if (IsRecordingExplanations)
                RecordExplanationsNow();
            long t4 = Stopwatch.GetTimestamp();
            if (!batchBusy && IsBatchingSamples)
                ScheduleBatchedSamples(now); // last: it sees every field swapped in and every event ended above
            long t5 = Stopwatch.GetTimestamp();
            double toMs = 1000.0 / Stopwatch.Frequency;
            LastTick = new TickTimes
            {
                ObstaclesMs = (t1 - t0) * toMs,
                ListenerFieldsMs = (t2 - t1) * toMs,
                EventsMs = (t3 - t2) * toMs,
                OtherMs = (t4 - t3) * toMs,
                SampleMs = (t5 - t4) * toMs,
            };
        }

        /// <summary>Where the latest <see cref="Tick"/> spent its main-thread time (tests and tools).</summary>
        internal struct TickTimes
        {
            public double ObstaclesMs;
            public double ListenerFieldsMs;
            public double EventsMs;
            public double OtherMs;
            public double SampleMs;
            public double TotalMs => ObstaclesMs + ListenerFieldsMs + EventsMs + OtherMs + SampleMs;
        }

        internal TickTimes LastTick;

        /// <summary>Tests and tools: worker time of everything that ran at once in <see cref="FillMode.Immediate"/> (fills, face bakes, stamps), ms, summed.</summary>
        internal double ImmediateWorkerMs;

        private const float ThresholdTolerance = 0.01f;

        /// <summary>The lowest effective threshold of the listeners that can hear this event (deaf and faction-ignoring ones do not count); the default threshold when none.</summary>
        private float EligibleThreshold(NoiseEvent noise)
        {
            EligibilityChecks++;
            float threshold = float.MaxValue;
            IReadOnlyList<NoiseListener> listeners = NoiseListener.All;
            for (int i = 0; i < listeners.Count; i++)
            {
                NoiseListener listener = listeners[i];
                if (listener.CanHear(noise.Faction, noise.Category))
                    threshold = Mathf.Min(threshold, listener.EffectiveThresholdDb);
            }

            return threshold == float.MaxValue ? _defaultThresholdDb : threshold;
        }

        /// <summary>
        /// Fills a continuous event again from where it is now, sized for <c>max(profile level, current level) - threshold</c>, into the
        /// slot's second field. Listeners keep the old field until it is swapped in. Ignores "stop at listeners".
        /// </summary>
        private void StartRefill(NoiseEvent noise, float threshold)
        {
            float sizing = Mathf.Max(noise.ProfileLevelDb, noise.SourceDb);
            ScheduleFill(noise, new FillRequest
            {
                Position = noise.Position,
                SizingDb = sizing,
                ThresholdDb = threshold,
                MaxAttenuation = Mathf.Max(0f, sizing - threshold),
                MaxRadius = noise.MaxPathLength,
                UseTargets = false,
                LossScale = noise.MaterialLossScale,
                DownwardOnly = noise.DownwardOnly,
            });
        }

        /// <summary>
        /// Phase 3 hook (dynamic obstacle stamps): marks every continuous event whose reached bricks overlap the box (brick coordinates,
        /// inclusive) for a refill in the next <see cref="Tick"/>. An event with a fill in flight is marked too (the fill was started
        /// before the change). Returns how many were marked. Pulses in flight keep their field: the sound has already travelled.
        /// </summary>
        public int RequestRefillTouching(int3 brickMin, int3 brickMax)
        {
            int marked = 0;
            for (int i = 0; i < _events.Count; i++)
            {
                NoiseEvent noise = _events[i];
                if (!noise.IsContinuous || noise.NeedsRefill)
                    continue;

                bool touches = noise.Slot.HasPending
                    || (noise.IsComplete && math.all(noise.ReachedMin <= brickMax) && math.all(noise.ReachedMax >= brickMin));
                if (!touches)
                    continue;

                noise.NeedsRefill = true;
                marked++;
            }

            return marked;
        }

        /// <summary>The plain overload: no masking against continuous noises beyond the default margin, no faction filter, no habituation.</summary>
        public void Sample(Vector3 earPosition, float thresholdDb, List<HeardNoise> results, PerceivedCache perceivedCache = null) =>
            Sample(ListenerQuery.Plain(earPosition, thresholdDb), results, perceivedCache);

        /// <summary>
        /// Every active noise heard at the listener's ear (design 6.6): wave arrival and envelope, effective threshold (masking, ambient),
        /// faction filter. <paramref name="perceivedCache"/> (optional, per listener) keeps the perceived position of each event once computed, keyed by event id, field version and ear cell (a refilled event, or a listener in another cell, is walked again).
        /// </summary>
        public unsafe void Sample(in ListenerQuery listener, List<HeardNoise> results, PerceivedCache perceivedCache = null)
        {
            results.Clear();
            if (!IsReady || _events.Count == 0)
                return;

            // Collect fills (first fills and refills) that finished since the last sample (never waits for a running one). A swap bumps
            // the pools' counter: the views point into the buffers, so they are rebuilt before anything is read.
            for (int i = 0; i < _events.Count; i++)
                _events[i].TryComplete();

            if (!PrepareEventViews())
                return;

            float now = Now;
            NoiseSampler.Query query = BuildQuery(listener, out ListenerField listenerField, out FillBuffers own, out int3 ear);
            Vector3 earPosition = listener.Ear;

            int count = NoiseSampler.Sample((NoiseSampler.EventView*)_eventViews.GetUnsafeReadOnlyPtr(), _eventViews.Length, &query,
                (NoiseSampler.Hit*)_hits.GetUnsafePtr());

            for (int h = 0; h < count; h++)
            {
                NoiseSampler.Hit hit = _hits[h];
                NoiseEvent noise = _events[_eventViews[hit.View].ListIndex];
                if (listener.Listener != null && listener.Listener.Ignores(noise.Faction, noise.Category))
                    continue; // the job's masks are a first cut: the exact reference check decides

                (Vector3 position, bool plain) perceived;
                float error = 0f;
                if (hit.Listener != 0)
                {
                    // Through the listener field: walk from the source (or the exit facing it) toward the ear. Cached per listener
                    // field (a negative key, never equal to an event's field version) and ear cell.
                    int key = -listenerField.FieldId;
                    if (perceivedCache == null || !perceivedCache.TryGet(noise.Id, key, ear, out perceived, out error))
                    {
                        if (TryCompleteGridWrites())
                        {
                            perceived = FindPerceivedPositionInListenerField(noise, own, hit.WalkFrom, ear);
                            error = ApplyPositionError(listener, noise, hit, perceivedCache, ref perceived);
                            perceivedCache?.Set(noise.Id, key, ear, perceived, error);
                        }
                        else if (perceivedCache == null)
                        {
                            // A stamp is writing the faces the walk reads and nothing is cached: the hit still counts, from where it was filled.
                            DeferredWalks++;
                            perceived = (noise.FieldPosition, false);
                        }
                        else if (!perceivedCache.TryGetAny(noise.Id, out perceived, out error))
                        {
                            DeferredWalks++;
                            continue;
                        }
                    }
                }
                else if (query.EarOutdoors != 0)
                {
                    perceived = (hit.Perceived, hit.Plain != 0);
                    if (listener.PositionErrorAtThreshold > 0f)
                    {
                        // The base position is cheap here, but the radius must stay what it was when the event was first heard: cache it.
                        // Placing the offset reads the grid, which a stamp job may be writing: then the hit is reported without it (not cached).
                        if (perceivedCache == null || !perceivedCache.TryGet(noise.Id, noise.FieldVersion, ear, out perceived, out error))
                        {
                            perceived = (hit.Perceived, hit.Plain != 0);
                            if (TryCompleteGridWrites())
                            {
                                error = ApplyPositionError(listener, noise, hit, perceivedCache, ref perceived);
                                perceivedCache?.Set(noise.Id, noise.FieldVersion, ear, perceived, error);
                            }
                            else if (perceivedCache != null && perceivedCache.TryGetAny(noise.Id, out perceived, out error))
                            {
                                // an older position of this event is better than none
                            }
                            else
                            {
                                perceived = (hit.Perceived, hit.Plain != 0);
                                error = 0f;
                            }
                        }
                    }
                }
                else if (perceivedCache == null || !perceivedCache.TryGet(noise.Id, noise.FieldVersion, ear, out perceived, out error))
                {
                    if (TryCompleteGridWrites())
                    {
                        perceived = FindPerceivedPosition(noise, ear);
                        error = ApplyPositionError(listener, noise, hit, perceivedCache, ref perceived);
                        perceivedCache?.Set(noise.Id, noise.FieldVersion, ear, perceived, error);
                    }
                    else if (perceivedCache == null)
                    {
                        // No cache to wait with: report the hit from where the field was filled, not in plain line.
                        DeferredWalks++;
                        perceived = (noise.FieldPosition, false);
                    }
                    else if (!perceivedCache.TryGetAny(noise.Id, out perceived, out error))
                    {
                        // The walk reads faces and a stamp job is writing them: a first hear waits one frame (never the main thread).
                        DeferredWalks++;
                        continue;
                    }
                }

                hit.PositionError = error;
                float salience = HabituatedSalience(noise, listener.FirstHeard, now);
                results.Add(MakeHeard(noise, hit, perceived.position, perceived.plain, noise.FieldPosition, noise.SourceDb, salience, earPosition, now));
            }
        }

        /// <summary>
        /// Brings the event views up to date (rebuilt when an event finished, refilled or ended; continuous levels patched in place).
        /// False when there is nothing to sample. Main thread; never while a batch reads them (the batch has its own copy).
        /// </summary>
        private bool PrepareEventViews()
        {
            if (_viewsDirty || !_eventViews.IsCreated || _pools.Swaps != _seenSwaps)
                RebuildEventViews();
            else if (_dynamicDirty)
                PatchContinuousViews();
            _dynamicDirty = false;
            return _eventViews.Length > 0;
        }

        /// <summary>
        /// What the sampler needs to know about one ear: its cell, threshold parts, filters, and the listener field it may be looked up in
        /// (design 6.8; only a field filled within a cell of this ear counts). Collects the listener's finished field first (never waits).
        /// </summary>
        private unsafe NoiseSampler.Query BuildQuery(in ListenerQuery listener, out ListenerField listenerField, out FillBuffers own, out int3 ear)
        {
            Vector3 earPosition = listener.Ear;
            ear = _view.WorldToCell(earPosition);
            listenerField = _listenerFieldList.Count > 0 ? FindListenerField(listener.Listener, ear) : null;
            own = listenerField?.Slot.Current;

            var query = new NoiseSampler.Query
            {
                Ear = earPosition,
                EarCell = ear,
                EarOutdoors = _outside.IsOutside(ear) ? 1 : 0,
                Threshold = listener.ThresholdDb,
                MaskMargin = listener.MaskingMarginDb,
                Ambient = _ambientDb,
                Now = Now,
                IgnoredFactions = listener.IgnoredFactions,
                AlwaysCategories = listener.AlwaysHearCategories,
                CellDims = _view.CellDims,
                BrickDims = _view.BrickDims,
                Origin = _view.Origin,
                CellSize = _view.CellSize,
                ErrorAtThreshold = listener.PositionErrorAtThreshold,
                ErrorFadeDb = listener.PositionErrorFadeDb,
                ErrorSeed = listener.PositionErrorSeed,
            };
            if (own != null)
            {
                query.LReady = 1;
                query.LOutdoor = own.OutdoorSource ? 1 : 0;
                query.LBrickSlots = (int*)own.Field.BrickSlots.GetUnsafeReadOnlyPtr();
                query.LCells = (FieldCell*)own.Field.Cells.GetUnsafeReadOnlyPtr();
                query.LExits = own.Exits.IsCreated && own.Exits.Length > 0 ? (NoiseExit*)own.Exits.GetUnsafeReadOnlyPtr() : null;
                query.LExitCount = own.Exits.IsCreated ? own.Exits.Length : 0;
                query.LBudget = own.MaxAttenuation + ListenerField.CoverTolerance;
                query.LRadius = own.MaxRadius + ListenerField.CoverTolerance;
                query.LReachedMin = own.ReachedMin;
                query.LReachedMax = own.ReachedMax;
                query.LFieldId = listenerField.FieldId;
            }

            return query;
        }

        /// <summary>Salience of an event for a listener after habituation: it halves every half-life, counted from when THIS listener first heard it.</summary>
        private static float HabituatedSalience(NoiseEvent noise, Dictionary<int, float> firstHeardBy, float now)
        {
            float salience = noise.Salience;
            if (noise.HabituationHalfLife > 0f && firstHeardBy != null)
            {
                if (!firstHeardBy.TryGetValue(noise.Id, out float firstHeard))
                {
                    firstHeard = now;
                    firstHeardBy[noise.Id] = now;
                }

                salience *= Mathf.Pow(0.5f, (now - firstHeard) / noise.HabituationHalfLife);
            }

            return salience;
        }

        private static HeardNoise MakeHeard(NoiseEvent noise, in NoiseSampler.Hit hit, Vector3 perceived, bool plain, Vector3 exact, float sourceDb,
            float salience, Vector3 ear, float now)
        {
            float straight = Vector3.Distance(ear, exact);
            return new HeardNoise
            {
                EventId = noise.Id,
                Emitter = noise.Emitter,
                Instigator = noise.Instigator,
                Faction = noise.Faction,
                Category = noise.Category,
                LevelDb = hit.Level,
                DbAboveThreshold = hit.Level - hit.Threshold,
                EffectiveThresholdDb = hit.Threshold,
                Salience = salience,
                PerceivedPosition = perceived,
                ExactPosition = exact, // the position the field and the wave path were measured from (see NoiseEvent.FieldPosition)
                PositionError = hit.PositionError,
                PathLength = hit.Path,
                MaterialLoss = hit.Material,
                StraightLineDb = sourceDb - 20f * Mathf.Log10(Mathf.Max(1f, straight)),
                SourceInPlainLine = plain,
                ArrivalTime = hit.Arrival,
                IsContinuous = hit.Continuous != 0,
                SampleTime = now,
            };
        }

        /// <summary>Pointers to the containers of every finished event, for <see cref="NoiseSampler"/>.</summary>
        private unsafe void RebuildEventViews()
        {
            _viewsDirty = false;
            _seenSwaps = _pools.Swaps;
            if (!_eventViews.IsCreated)
                _eventViews = new NativeList<NoiseSampler.EventView>(64, Allocator.Persistent);
            _eventViews.Clear();
            for (int i = 0; i < _events.Count; i++)
            {
                NoiseEvent noise = _events[i];
                noise.ViewIndex = -1;
                if (noise.Slot.Current == null && !noise.LookupOk)
                    continue; // still filling and no listener field can look it up

                noise.ViewIndex = _eventViews.Length;
                _eventViews.Add(MakeView(noise, i));
            }

            if (!_hits.IsCreated || _hits.Length < _eventViews.Length)
            {
                if (_hits.IsCreated)
                    _hits.Dispose();
                _hits = new NativeArray<NoiseSampler.Hit>(math.max(64, _eventViews.Length * 2), Allocator.Persistent);
            }
        }

        /// <summary>The sampler's view of one event (pointers into its current field; empty pointers while it is still filling).</summary>
        private unsafe NoiseSampler.EventView MakeView(NoiseEvent noise, int listIndex)
        {
            FillBuffers current = noise.Slot.Current;
            return new NoiseSampler.EventView
            {
                Position = noise.FieldPosition,
                Level = noise.SourceDb,
                MaxPath = noise.MaxPathLength,
                Outdoor = noise.OutdoorSource ? 1 : 0,
                ReachedMin = noise.ReachedMin,
                ReachedMax = noise.ReachedMax,
                HasField = current != null ? 1 : 0,
                BrickSlots = current != null ? (int*)current.Field.BrickSlots.GetUnsafeReadOnlyPtr() : null,
                Cells = current != null ? (FieldCell*)current.Field.Cells.GetUnsafeReadOnlyPtr() : null,
                Exits = current != null && current.Exits.IsCreated ? (NoiseExit*)current.Exits.GetUnsafeReadOnlyPtr() : null,
                ExitCount = current != null && current.Exits.IsCreated ? current.Exits.Length : 0,
                LookupCell = noise.LookupCell,
                LookupOk = noise.LookupOk ? 1 : 0,
                ListIndex = listIndex,
                EventId = noise.Id,
                FieldVersion = noise.FieldVersion,
                Start = noise.StartTime,
                Stop = noise.StopTime,
                EnvLen = noise.EnvelopeSeconds,
                Release = noise.ReleaseSeconds,
                InvSpeed = noise.PropagationSpeed > 0f ? 1f / noise.PropagationSpeed : 0f,
                Table = noise.EnvelopeTable,
                Continuous = noise.IsContinuous ? 1 : 0,
                // From the live assets (a destroyed one has no bit, so a reused id never matches a listener's mask); the cut can only let too much through.
                FactionBit = noise.Faction != null ? IdMask.Bit(noise.Faction.Id) : 0UL,
                CategoryBit = noise.Category != null ? IdMask.Wide(noise.Category.Id) : 0UL,
            };
        }

        /// <summary>The live level and stop time of continuous events change every frame: patch them into the views in place.</summary>
        private unsafe void PatchContinuousViews()
        {
            var views = (NoiseSampler.EventView*)_eventViews.GetUnsafePtr();
            for (int i = 0; i < _events.Count; i++)
            {
                NoiseEvent noise = _events[i];
                if (!noise.IsContinuous || noise.ViewIndex < 0)
                    continue;

                views[noise.ViewIndex].Level = noise.SourceDb;
                views[noise.ViewIndex].Stop = noise.StopTime;
            }
        }

        /// <summary>
        /// Moves a freshly walked perceived position by the listener's error (see <see cref="NoiseSampler.OffsetPosition"/>). The radius is the
        /// one this event was first heard with when the cache knows it, else it comes from the margin of this hit; returns it.
        /// </summary>
        private unsafe float ApplyPositionError(in ListenerQuery listener, NoiseEvent noise, in NoiseSampler.Hit hit, PerceivedCache cache,
            ref (Vector3 position, bool plain) perceived)
        {
            if (listener.PositionErrorAtThreshold <= 0f)
                return 0f;

            if (cache == null || !cache.TryGetRadius(noise.Id, out float radius))
                radius = NoiseSampler.ErrorRadius(listener.PositionErrorAtThreshold, listener.PositionErrorFadeDb, hit.Level - hit.Threshold);
            if (radius > 0f)
            {
                HearingGridView view = _view;
                perceived.position = NoiseSampler.OffsetPosition(&view, perceived.position, listener.PositionErrorSeed, noise.Id, radius);
            }

            return radius;
        }

        /// <summary>
        /// Walks the sound path back from the ear toward the source and returns the farthest point the ear has a clear line to:
        /// the source itself when it is in plain line, otherwise the opening the sound came through.
        /// </summary>
        private unsafe (Vector3 position, bool plain) FindPerceivedPosition(NoiseEvent noise, int3 ear)
        {
            int openUnits = Mathf.FloorToInt(_openCellLossDb / Mathf.Max(0.01f, _view.DbPerUnit));
            HearingGridView view = _view;
            NoiseField field = noise.Field;
            float3 position;
            int result = NoiseSampler.Perceive(&view, &field, &ear, openUnits, &position);
            if (result != 0)
                return (noise.FieldPosition, result > 0);
            return (position, false);
        }

        /// <summary>
        /// Perceived position through a listener field (design 6.8): walks from <paramref name="from"/> (the source's start cell, or the exit
        /// of the listener field facing an outdoor source) along the field's parents toward the ear, to the first cell the ear has an open
        /// line to. An outdoor ear's field: the boundary cell where the ear's sound entered (the exit the noise leaves through).
        /// </summary>
        private unsafe (Vector3 position, bool plain) FindPerceivedPositionInListenerField(NoiseEvent noise, FillBuffers field, int from, int3 ear)
        {
            int openUnits = Mathf.FloorToInt(_openCellLossDb / Mathf.Max(0.01f, _view.DbPerUnit));
            HearingGridView view = _view;
            var walk = new NoiseSampler.ListenerWalk
            {
                BrickSlots = (int*)field.Field.BrickSlots.GetUnsafeReadOnlyPtr(),
                Cells = (FieldCell*)field.Field.Cells.GetUnsafeReadOnlyPtr(),
                Exits = field.Exits.IsCreated && field.Exits.Length > 0 ? (NoiseExit*)field.Exits.GetUnsafeReadOnlyPtr() : null,
                ExitCount = field.Exits.IsCreated ? field.Exits.Length : 0,
                OutdoorField = field.OutdoorSource ? 1 : 0,
                From = view.CellFromLinear(from),
                FromIsSource = noise.OutdoorSource ? 0 : 1,
                Ear = ear,
                OpenUnits = openUnits,
            };
            float3 position;
            int result = NoiseSampler.PerceiveInListenerField(&view, &walk, &position);
            if (result > 0)
                return (noise.FieldPosition, true);
            return (position, false);
        }

        /// <summary>
        /// Waits for every running fill (first fills and refills) and swaps them in. Starts no new refill (<see cref="Tick"/> does).
        /// Blocks the main thread: for tests, tools and loading screens only.
        /// </summary>
        public void CompleteAllFills()
        {
            foreach (NoiseEvent noise in _events)
                noise.Complete();
            _viewsDirty = true;
        }

        /// <summary>Ends every event now: waits for running jobs and gives all buffers back to the pools.</summary>
        public void ClearEvents()
        {
            foreach (NoiseEvent noise in _events)
                noise.Dispose();
            _events.Clear();
            _activeIds.Clear();
            ClearDeferredFills();
            EventsVersion++;
            _lastEvent = null;
            _viewsDirty = true;
        }

        private void DisposeGrid()
        {
            AbandonBatchedSamples(); // it reads the grid and the fields
            CompleteListenerFillJobs(); // they read the grid
            DisposeObstacles(); // waits for stamps still running
            if (_brickMap.IsCreated)
                _brickMap.Dispose();
            if (_cells.IsCreated)
                _cells.Dispose();
            _moves.Dispose();
            _moves = default;
            if (_eventViews.IsCreated)
                _eventViews.Dispose();
            if (_hits.IsCreated)
                _hits.Dispose();
            _viewsDirty = true;
            ReleaseListenerFields(); // waits for listener fills still running; before the grid goes
            _pools?.Dispose(); // events are cleared first (LoadGrid, OnDisable): every fill is back
            _pools = null;
            _boundary.Dispose();
            _boundary = default;
            if (_noTargets.IsCreated)
                _noTargets.Dispose();
            if (_noTargetLimits.IsCreated)
                _noTargetLimits.Dispose();
            foreach (EnvelopeEntry entry in _envelopes.Values)
            {
                if (entry.Table.IsCreated)
                    entry.Table.Dispose();
            }

            _envelopes.Clear();
            foreach (NativeArray<float> table in _retiredTables)
            {
                if (table.IsCreated)
                    table.Dispose();
            }

            _retiredTables.Clear();
            _view = default;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _instance = null;
    }
}
