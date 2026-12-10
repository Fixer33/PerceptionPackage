using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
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
    public sealed class HearingWorld : MonoBehaviour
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

        private readonly List<NoiseEvent> _events = new();
        private readonly List<(int3 cell, float maxAttenuation)> _targetScratch = new();
        private NativeArray<int3> _noTargets;
        private NativeArray<float> _noTargetLimits;
        private NativeArray<int> _brickMap;
        private NativeArray<byte> _cells;
        private MoveTable _moves;

        /// <summary>Tests only: scheduled fills wait for this handle (holds a fill back deterministically).</summary>
        internal JobHandle FillDependency;
        private VolumeBoundary _boundary;
        private HearingGridView _view;
        private NoiseEvent _lastEvent;

        public static HearingWorld Instance => _instance;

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

            _noTargets = new NativeArray<int3>(0, Allocator.Persistent);
            _noTargetLimits = new NativeArray<float>(0, Allocator.Persistent);
            _brickMap = new NativeArray<int>(grid.BrickMap, Allocator.Persistent);
            _cells = new NativeArray<byte>(grid.Cells.Length > 0 ? grid.Cells : new byte[1], Allocator.Persistent);
            Vector3Int bricks = grid.BrickDims;
            _view = new HearingGridView
            {
                BrickMap = _brickMap,
                Cells = _cells,
                BrickDims = new int3(bricks.x, bricks.y, bricks.z),
                CellDims = new int3(bricks.x, bricks.y, bricks.z) * HearingGridData.BrickSize,
                Origin = grid.Origin,
                CellSize = grid.BakedCellSize,
                DbPerUnit = grid.DbPerUnit,
            };

            _boundary = VolumeBoundary.Build(_view, grid, grid.DbPerUnit);
            _moves = MoveTable.Build(_view, _boundary);
            _view.MoveSlots = _moves.BrickSlots;
            _view.MoveMasks = _moves.Masks;
            _view.BoundaryOf = _moves.BoundaryOf;
        }

        /// <summary>Releases a noise with a profile.</summary>
        public NoiseEvent Emit(Vector3 position, NoiseProfile profile, Object emitter = null, Object instigator = null, float levelOverrideDb = float.NaN)
        {
            float db = float.IsNaN(levelOverrideDb) ? profile.LevelDb : levelOverrideDb;
            return Emit(position, db, profile.MaxRadius, profile.Duration, profile.Salience, emitter, instigator);
        }

        /// <summary>
        /// Releases a noise. Returns null when nothing can hear it (no grid, or quieter than every listener's threshold).
        /// </summary>
        public NoiseEvent Emit(Vector3 position, float sourceDb, float maxRadius, float duration, float salience = 0.5f,
            Object emitter = null, Object instigator = null)
        {
            if (!IsReady)
                return null;

            float threshold;
            NativeArray<int3> targets = default;
            NativeArray<float> targetLimits = default;
            IReadOnlyList<NoiseListener> listeners = NoiseListener.All;
            if (_stopAtListeners && listeners.Count > 0)
            {
                // Only listeners whose straight-line reach covers them can hear it (a path is never shorter than the straight line).
                _targetScratch.Clear();
                threshold = float.MaxValue;
                bool anyOutdoors = false;
                for (int i = 0; i < listeners.Count; i++)
                {
                    NoiseListener listener = listeners[i];
                    float reach = Mathf.Min(maxRadius, Mathf.Pow(10f, (sourceDb - listener.ThresholdDb) / 20f));
                    Vector3 ear = listener.EarPosition;
                    if ((ear - position).sqrMagnitude > reach * reach)
                        continue;

                    threshold = Mathf.Min(threshold, listener.ThresholdDb);
                    int3 cell = _view.WorldToCell(ear);
                    if (_view.IsOutside(cell))
                        anyOutdoors = true; // hears the exits: needs the whole fill
                    else
                        _targetScratch.Add((cell, sourceDb - listener.ThresholdDb));
                }

                if (threshold == float.MaxValue)
                    return null; // nobody is close enough to hear it

                if (!anyOutdoors)
                {
                    targets = new NativeArray<int3>(_targetScratch.Count, Allocator.Persistent);
                    targetLimits = new NativeArray<float>(_targetScratch.Count, Allocator.Persistent);
                    for (int i = 0; i < _targetScratch.Count; i++)
                    {
                        targets[i] = _targetScratch[i].cell;
                        targetLimits[i] = _targetScratch[i].maxAttenuation;
                    }
                }
            }
            else
            {
                threshold = NoiseListener.LowestThreshold(_defaultThresholdDb);
            }

            float maxAttenuation = sourceDb - threshold;
            if (maxAttenuation <= 0f)
            {
                if (targets.IsCreated)
                    targets.Dispose();
                if (targetLimits.IsCreated)
                    targetLimits.Dispose();
                return null;
            }

            var noise = new NoiseEvent(position, sourceDb, salience, Time.time, duration, emitter, instigator)
            {
                Field = new NoiseField(_brickMap.Length, 16, Allocator.Persistent),
                Heap = new NativeList<NoiseFillJob.HeapNode>(1024, Allocator.Persistent),
                Stats = new NativeArray<int>(4, Allocator.Persistent),
                Targets = targets,
                TargetLimits = targetLimits,
                StartCell = _view.WorldToCell(position),
                Exits = new NativeList<NoiseExit>(16, Allocator.Persistent),
                MaxPathLength = maxRadius,
            };
            noise.OutdoorSource = _view.IsOutside(noise.StartCell);

            var job = new NoiseFillJob
            {
                Grid = _view,
                StartCell = noise.StartCell,
                MaxAttenuation = maxAttenuation,
                MaxPathLength = maxRadius,
                Field = noise.Field,
                Heap = noise.Heap,
                Stats = noise.Stats,
                TargetCells = targets.IsCreated ? targets : _noTargets,
                TargetMaxAttenuation = targetLimits.IsCreated ? targetLimits : _noTargetLimits,
                Boundary = _boundary.Cells.AsArray(),
                BoundaryRanges = _boundary.BrickRanges,
                SourcePoint = ((float3)(Vector3)position - _view.Origin) / _view.CellSize,
                OutdoorSource = noise.OutdoorSource,
                Exits = noise.Exits,
            };

            if (_fillMode == FillMode.Immediate)
            {
                var timer = Stopwatch.StartNew();
                job.Run();
                noise.FillMilliseconds = timer.Elapsed.TotalMilliseconds;
                noise.Complete();
            }
            else
            {
                noise.Handle = job.Schedule(FillDependency);
                JobHandle.ScheduleBatchedJobs();
            }

            _events.Add(noise);
            _lastEvent = noise;
            return noise;
        }

        private void LateUpdate()
        {
            float now = Time.time;
            for (int i = _events.Count - 1; i >= 0; i--)
            {
                NoiseEvent noise = _events[i];
                // A fill still running is kept (even past its end time) until its job is done: disposing it would wait for it.
                if (noise.TryComplete() && now > noise.EndTime)
                {
                    noise.Dispose();
                    _events.RemoveAt(i);
                    if (_lastEvent == noise)
                        _lastEvent = null;
                }
            }
        }

        /// <summary>
        /// Every active noise heard at <paramref name="earPosition"/> above <paramref name="thresholdDb"/>.
        /// <paramref name="perceivedCache"/> (optional, per listener) keeps the perceived position of each event once computed.
        /// </summary>
        public void Sample(Vector3 earPosition, float thresholdDb, List<HeardNoise> results, Dictionary<int, (Vector3 position, bool plain)> perceivedCache = null)
        {
            results.Clear();
            if (!IsReady)
                return;

            int3 ear = _view.WorldToCell(earPosition);
            bool earOutdoors = _view.IsOutside(ear);
            for (int i = 0; i < _events.Count; i++)
            {
                NoiseEvent noise = _events[i];
                if (!noise.TryComplete())
                    continue; // still filling on a worker: heard from the next sample after it is done

                FieldCell cell;
                (Vector3 position, bool plain) perceived;
                if (earOutdoors)
                {
                    if (!HearOutdoors(noise, earPosition, out cell, out perceived))
                        continue;
                }
                else if (!noise.Field.TryGet(_view, ear, out cell))
                {
                    continue;
                }
                else
                {
                    perceived = default;
                }

                float level = noise.SourceDb - cell.Attenuation;
                if (level <= thresholdDb)
                    continue;

                if (earOutdoors)
                {
                    // already set by HearOutdoors
                }
                else if (perceivedCache == null || !perceivedCache.TryGetValue(noise.Id, out perceived))
                {
                    perceived = FindPerceivedPosition(noise, ear);
                    if (perceivedCache != null)
                        perceivedCache[noise.Id] = perceived;
                }

                float straight = Vector3.Distance(earPosition, noise.Position);
                results.Add(new HeardNoise
                {
                    EventId = noise.Id,
                    Emitter = noise.Emitter,
                    Instigator = noise.Instigator,
                    LevelDb = level,
                    DbAboveThreshold = level - thresholdDb,
                    Salience = noise.Salience,
                    PerceivedPosition = perceived.position,
                    ExactPosition = noise.Position,
                    PathLength = cell.PathLength,
                    MaterialLoss = cell.MaterialLoss,
                    StraightLineDb = noise.SourceDb - 20f * Mathf.Log10(Mathf.Max(1f, straight)),
                    SourceInPlainLine = perceived.plain,
                });
            }
        }

        /// <summary>
        /// An ear outside every volume: an outdoor source is heard in a straight line; an indoor one through its best exit (where its sound
        /// left the volumes), heard from that exit.
        /// </summary>
        private bool HearOutdoors(NoiseEvent noise, Vector3 earPosition, out FieldCell cell, out (Vector3 position, bool plain) perceived)
        {
            cell = FieldCell.Unreached;
            perceived = (noise.Position, true);
            if (noise.OutdoorSource)
            {
                float distance = Vector3.Distance(earPosition, noise.Position);
                if (distance > noise.MaxPathLength)
                    return false;
                cell = new FieldCell { Key = Mathf.Max(1f, distance), PathLength = distance, MaterialLoss = 0f, Parent = -1 };
                return true;
            }

            if (!noise.Exits.IsCreated || noise.Exits.Length == 0)
                return false;

            float3 ear = ((float3)(Vector3)earPosition - _view.Origin) / _view.CellSize;
            float best = float.MaxValue;
            int bestIndex = -1;
            float bestDistance = 0f;
            for (int i = 0; i < noise.Exits.Length; i++)
            {
                NoiseExit exit = noise.Exits[i];
                float3 v = ear - exit.Point;
                if (math.dot(exit.Normal, v) <= 0f)
                    continue; // the ear is behind this exit
                float distance = math.length(v) * _view.CellSize;
                if (exit.Path + distance > noise.MaxPathLength)
                    continue;
                float key = math.max(1f, exit.Path + distance) * exit.Factor;
                if (key < best)
                {
                    best = key;
                    bestIndex = i;
                    bestDistance = distance;
                }
            }

            if (bestIndex < 0)
                return false;

            NoiseExit chosen = noise.Exits[bestIndex];
            cell = new FieldCell { Key = best, PathLength = chosen.Path + bestDistance, MaterialLoss = chosen.MaterialLoss, Parent = -1 };
            perceived = (_view.Origin + chosen.Point * _view.CellSize, false);
            return true;
        }

        /// <summary>
        /// Walks the sound path back from the ear toward the source and returns the farthest point the ear has a clear line to:
        /// the source itself when it is in plain line, otherwise the opening the sound came through.
        /// </summary>
        private (Vector3 position, bool plain) FindPerceivedPosition(NoiseEvent noise, int3 ear)
        {
            if (!noise.Field.TryGet(_view, ear, out FieldCell cell))
                return (noise.Position, false);

            int openUnits = Mathf.FloorToInt(_openCellLossDb / Mathf.Max(0.01f, _view.DbPerUnit));
            int3 best = ear;
            int misses = 0;
            int parent = cell.Parent;
            for (int step = 0; step < 4096 && parent >= 0; step++)
            {
                int3 candidate = _view.CellFromLinear(parent);
                if (_view.IsOpenLine(ear, candidate, openUnits))
                {
                    best = candidate;
                    misses = 0;
                }
                else if (++misses > 3)
                {
                    break;
                }

                if (!noise.Field.TryGet(_view, candidate, out FieldCell next))
                    break;
                if (next.Parent == FieldCell.FromOutdoors)
                    break; // came in from the open air here: the opening is what the ear hears
                if (next.Parent < 0)
                {
                    // Reached the source cell.
                    if (misses == 0 && math.all(best == candidate))
                        return (noise.Position, true);
                    break;
                }

                parent = next.Parent;
            }

            return (_view.CellCenter(best), false);
        }

        /// <summary>Waits for every running fill. Blocks the main thread: for tests, tools and loading screens only.</summary>
        public void CompleteAllFills()
        {
            foreach (NoiseEvent noise in _events)
                noise.Complete();
        }

        public void ClearEvents()
        {
            foreach (NoiseEvent noise in _events)
                noise.Dispose();
            _events.Clear();
            _lastEvent = null;
        }

        private void DisposeGrid()
        {
            if (_brickMap.IsCreated)
                _brickMap.Dispose();
            if (_cells.IsCreated)
                _cells.Dispose();
            _moves.Dispose();
            _moves = default;
            _boundary.Dispose();
            _boundary = default;
            if (_noTargets.IsCreated)
                _noTargets.Dispose();
            if (_noTargetLimits.IsCreated)
                _noTargetLimits.Dispose();
            _view = default;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _instance = null;
    }
}
