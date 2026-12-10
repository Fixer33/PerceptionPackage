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
            /// <summary>The fill runs as a job on a worker thread; it completes at the end of the frame or when first sampled.</summary>
            Scheduled,

            /// <summary>The fill runs at once on the calling thread (Burst), and its time is measured. For tests and profiling.</summary>
            Immediate,
        }

        private static HearingWorld _instance;

        [SerializeField] private HearingGridData _grid;
        [SerializeField] private FillMode _fillMode = FillMode.Scheduled;

        [Tooltip("Threshold used to size fills when no listener is registered, dB.")]
        [SerializeField] private float _defaultThresholdDb = 20f;

        [Tooltip("Cells with less loss than this count as open when finding where a noise seems to come from, dB.")]
        [SerializeField, Min(0f)] private float _openCellLossDb = 3f;

        [Tooltip("Stop each fill as soon as every listener that could hear it is reached (much cheaper). Off = fill to the hearing limit, " +
                 "so a listener that walks in while the noise lasts can still hear it, and the debug field shows the whole spread.")]
        [SerializeField] private bool _stopAtListeners = true;

        [Header("Debug drawing (selected)")]
        [SerializeField] private bool _drawGrid = true;
        [SerializeField] private bool _drawLastField = true;
        [SerializeField] private float _sliceHeight = 1f;
        [SerializeField, Min(0.1f)] private float _sliceThickness = 0.5f;
        [SerializeField, Min(100)] private int _maxGizmoCells = 20000;

        private readonly List<NoiseEvent> _events = new();
        private readonly List<(int3 cell, float maxAttenuation)> _targetScratch = new();
        private NativeArray<int3> _noTargets;
        private NativeArray<float> _noTargetLimits;
        private NativeArray<int> _brickMap;
        private NativeArray<byte> _cells;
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
                CellSize = grid.CellSize,
                DbPerUnit = grid.DbPerUnit,
            };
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
                for (int i = 0; i < listeners.Count; i++)
                {
                    NoiseListener listener = listeners[i];
                    float reach = Mathf.Min(maxRadius, Mathf.Pow(10f, (sourceDb - listener.ThresholdDb) / 20f));
                    Vector3 ear = listener.EarPosition;
                    if ((ear - position).sqrMagnitude > reach * reach)
                        continue;

                    int3 cell = _view.WorldToCell(ear);
                    if (!_view.InBounds(cell))
                        continue;

                    _targetScratch.Add((cell, sourceDb - listener.ThresholdDb));
                    threshold = Mathf.Min(threshold, listener.ThresholdDb);
                }

                if (_targetScratch.Count == 0)
                    return null; // nobody is close enough to hear it

                targets = new NativeArray<int3>(_targetScratch.Count, Allocator.Persistent);
                targetLimits = new NativeArray<float>(_targetScratch.Count, Allocator.Persistent);
                for (int i = 0; i < _targetScratch.Count; i++)
                {
                    targets[i] = _targetScratch[i].cell;
                    targetLimits[i] = _targetScratch[i].maxAttenuation;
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
            };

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
                noise.Handle = job.Schedule();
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
                noise.Complete();
                if (now > noise.EndTime)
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
            for (int i = 0; i < _events.Count; i++)
            {
                NoiseEvent noise = _events[i];
                noise.Complete();
                if (!noise.Field.TryGet(_view, ear, out FieldCell cell))
                    continue;

                float level = noise.SourceDb - cell.Attenuation;
                if (level <= thresholdDb)
                    continue;

                (Vector3 position, bool plain) perceived;
                if (perceivedCache == null || !perceivedCache.TryGetValue(noise.Id, out perceived))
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
                if (IsOpenLine(ear, candidate, openUnits))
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

        private bool IsOpenLine(int3 from, int3 to, int openUnits)
        {
            float3 a = from;
            float3 b = to;
            int steps = (int)math.ceil(math.length(b - a) * 4f);
            for (int i = 1; i < steps; i++)
            {
                int3 cell = (int3)math.round(math.lerp(a, b, (float)i / steps));
                if (math.all(cell == from) || math.all(cell == to))
                    continue;
                if (_view.Read(cell) > openUnits)
                    return false;
            }

            return true;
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
            if (_noTargets.IsCreated)
                _noTargets.Dispose();
            if (_noTargetLimits.IsCreated)
                _noTargetLimits.Dispose();
            _view = default;
        }

        private void OnDrawGizmosSelected()
        {
            if (_grid == null || !_grid.IsBaked)
                return;

            float cell = _grid.CellSize;
            Vector3Int dims = _grid.CellDims;
            int yMin = Mathf.Clamp(Mathf.FloorToInt((_sliceHeight - _sliceThickness * 0.5f - _grid.Origin.y) / cell), 0, dims.y - 1);
            int yMax = Mathf.Clamp(Mathf.FloorToInt((_sliceHeight + _sliceThickness * 0.5f - _grid.Origin.y) / cell), 0, dims.y - 1);
            Vector3 size = Vector3.one * (cell * 0.9f);
            int drawn = 0;

            if (_drawGrid)
            {
                float maxLoss = HearingGridData.MaxLoss * _grid.DbPerUnit;
                for (int y = yMin; y <= yMax && drawn < _maxGizmoCells; y++)
                for (int z = 0; z < dims.z && drawn < _maxGizmoCells; z++)
                for (int x = 0; x < dims.x && drawn < _maxGizmoCells; x++)
                {
                    var c = new Vector3Int(x, y, z);
                    byte loss = _grid.ReadCell(c);
                    if (loss == 0)
                        continue;
                    if (loss == HearingGridData.Blocking)
                    {
                        // Outside every volume: skip, blocking materials draw black.
                        int brick = (x >> 3) + (y >> 3) * _grid.BrickDims.x + (z >> 3) * _grid.BrickDims.x * _grid.BrickDims.y;
                        if (_grid.BrickMap[brick] == HearingGridData.BrickOutside)
                            continue;
                        Gizmos.color = new Color(0f, 0f, 0f, 0.8f);
                    }
                    else
                    {
                        float t = Mathf.Clamp01(loss * _grid.DbPerUnit / Mathf.Min(maxLoss, 40f));
                        Gizmos.color = Color.Lerp(new Color(0.9f, 0.9f, 0.3f, 0.35f), new Color(0.8f, 0.2f, 0.1f, 0.8f), t);
                    }

                    Gizmos.DrawCube(_grid.CellCenter(c), size);
                    drawn++;
                }
            }

            if (_drawLastField && Application.isPlaying && _lastEvent != null && IsReady)
            {
                _lastEvent.Complete();
                float range = Mathf.Max(1f, _lastEvent.SourceDb - NoiseListener.LowestThreshold(_defaultThresholdDb));
                for (int y = yMin; y <= yMax && drawn < _maxGizmoCells; y++)
                for (int z = 0; z < dims.z && drawn < _maxGizmoCells; z++)
                for (int x = 0; x < dims.x && drawn < _maxGizmoCells; x++)
                {
                    var c = new int3(x, y, z);
                    if (!_lastEvent.Field.TryGet(_view, c, out FieldCell value))
                        continue;

                    float t = Mathf.Clamp01(value.Attenuation / range);
                    Color color = Color.Lerp(new Color(0.1f, 1f, 0.3f, 0.6f), new Color(0.1f, 0.3f, 1f, 0.15f), t);
                    Gizmos.color = color;
                    Gizmos.DrawCube(_view.CellCenter(c), size * 0.6f);
                    drawn++;
                }
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _instance = null;
    }
}
