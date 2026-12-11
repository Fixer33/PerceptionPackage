using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Spreads one noise through the grid (Dijkstra, cheapest attenuation first). The attenuation of a cell is
    /// <c>20 log10(max(1, path length)) + loss of the faces crossed</c>; the fill stops at <see cref="MaxAttenuation"/> (the noise is
    /// below every listener's threshold there) or at <see cref="MaxPathLength"/>. Moves go to all 26 neighbours: a straight move pays its
    /// face's loss, a diagonal move is allowed only when every face it cuts past is open, so sound never leaks through diagonal cracks.
    /// The heap key is <c>max(1, path) * 10^(face dB / 20)</c> (no logarithm per step); <see cref="FieldCell.Attenuation"/> converts it back.
    /// </summary>
    [BurstCompile(CompileSynchronously = true, DisableSafetyChecks = true)]
    public struct NoiseFillJob : IJob
    {
        public HearingGridView Grid;
        public int3 StartCell;
        public float MaxAttenuation;
        public float MaxPathLength;

        public NoiseField Field;
        public NativeList<HeapNode> Heap;

        /// <summary>[0] cells settled, [1] the start cell actually used (linear, -1 = no passable cell near the source), [2] 1 when it ran without Burst, [3] queue pushes, [4-9] min and max reached brick.</summary>
        public NativeArray<int> Stats;

        /// <summary>
        /// Optional: the ear cells of the listeners that could hear this noise, with the most attenuation each can still hear
        /// (<see cref="TargetMaxAttenuation"/> = source dB - its threshold). When given, a cell is only expanded while some unreached
        /// listener could still hear the noise through it (lower bound: path so far + straight distance to the ear), and the fill stops
        /// once every listener is reached. Listener values stay exact; the rest of the field is partial. Empty = full fill.
        /// </summary>
        [ReadOnly] public NativeArray<int3> TargetCells;

        [ReadOnly] public NativeArray<float> TargetMaxAttenuation;

        /// <summary>Boundary cells of the volumes (see <see cref="VolumeBoundary"/>); empty = no outdoor handover.</summary>
        [ReadOnly] public NativeArray<BoundaryCell> Boundary;

        [ReadOnly] public NativeArray<int2> BoundaryRanges;

        /// <summary>
        /// Share of each face's loss this fill pays, 0..1 (1 = all of it). Always set it: 0 means free passage. The fill spreads from the
        /// source, so "going down" is the direction the sound travels. Listener fields are filled from the ear and always use 1.
        /// </summary>
        public float MaterialLossScale;

        /// <summary>With a scale below 1: it applies only to faces crossed by a -Y move; all others pay in full.</summary>
        public bool DownwardOnly;

        /// <summary>The source in cell units (grid-local; a cell's centre is cell + 0.5).</summary>
        public float3 SourcePoint;

        /// <summary>The source is outside every volume: sound reaches the volumes in a straight line and enters at their boundary cells.</summary>
        public bool OutdoorSource;

        /// <summary>Output: where the sound leaves the volumes for the open air (indoor sources only), neighbouring exits merged.</summary>
        public NativeList<NoiseExit> Exits;

        /// <summary>A queued cell. Nodes of one bucket form a linked list through <see cref="Next"/>.</summary>
        public struct HeapNode
        {
            public float Key;
            public int3 Cell;
            public int Next;
        }

        private int _pushes;
        private int _settled;
        private bool _stopped;
        private float _maxKey;
        [NativeDisableContainerSafetyRestriction] private NativeArray<float> _steps;
        [NativeDisableContainerSafetyRestriction] private NativeArray<float> _factors;
        [NativeDisableContainerSafetyRestriction] private NativeArray<float> _scaledFactors;
        [NativeDisableContainerSafetyRestriction] private NativeArray<bool> _targetDone;
        [NativeDisableContainerSafetyRestriction] private NativeArray<float> _targetMaxKey;
        private int _targetsLeft;
        [NativeDisableContainerSafetyRestriction] private NativeArray<int> _heads;
        [NativeDisableContainerSafetyRestriction] private NativeArray<int3> _moveOffsets;
        [NativeDisableContainerSafetyRestriction] private NativeArray<int> _moveKinds;
        private int _current;
        private int _queued;
        private uint _bucketBase;
        [NativeDisableContainerSafetyRestriction] private NativeList<NoiseExit> _rawExits;

        public void Execute()
        {
            Field.Clear();
            Heap.Clear();
            if (Exits.IsCreated)
                Exits.Clear();
            Stats[0] = 0;
            Stats[1] = -1;
            int managed = 0;
            MarkManaged(ref managed);
            Stats[2] = managed;
            _pushes = 0;
            _settled = 0;
            _stopped = false;
            _maxKey = math.pow(10f, MaxAttenuation / 20f);

            _steps = new NativeArray<float>(4, Allocator.Temp);
            _steps[1] = 1f;
            _steps[2] = 1.41421356f;
            _steps[3] = 1.73205081f;

            // Key factor per face loss byte: 10^(dB / 20), so keys multiply instead of adding logarithms.
            _factors = new NativeArray<float>(256, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int units = 0; units < 256; units++)
                _factors[units] = math.pow(10f, units * Grid.DbPerUnit / 20f);

            // Same table with the loss scaled, only when the noise pays part of it.
            _scaledFactors = new NativeArray<float>(MaterialLossScale < 1f ? 256 : 1, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            if (MaterialLossScale < 1f)
            {
                for (int units = 0; units < 256; units++)
                    _scaledFactors[units] = math.pow(10f, units * Grid.DbPerUnit * MaterialLossScale / 20f);
            }

            int targetCount = TargetCells.IsCreated ? TargetCells.Length : 0;
            _targetsLeft = targetCount;
            _targetDone = new NativeArray<bool>(math.max(1, targetCount), Allocator.Temp);
            _targetMaxKey = new NativeArray<float>(math.max(1, targetCount), Allocator.Temp);
            for (int t = 0; t < targetCount; t++)
                _targetMaxKey[t] = math.pow(10f, TargetMaxAttenuation[t] / 20f);

            // Bucket queue on the float bits of the key: monotonic for positive floats and close to a logarithm. 7 mantissa bits per
            // bucket = 0.07 dB wide; inside a bucket the order is arbitrary, and a cell improved later is simply expanded again.
            _bucketBase = math.asuint(1f) >> 16;
            _heads = new NativeArray<int>(Bucket(_maxKey) + 2, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < _heads.Length; i++)
                _heads[i] = -1;
            _current = 0;
            _queued = 0;

            _moveOffsets = new NativeArray<int3>(26, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            _moveKinds = new NativeArray<int>(26, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < 27; i++)
            {
                if (i == 13)
                    continue;
                int3 d = HoodCell(i);
                int bit = i < 13 ? i : i - 1;
                _moveOffsets[bit] = d;
                _moveKinds[bit] = math.abs(d.x) + math.abs(d.y) + math.abs(d.z);
            }
            _rawExits = new NativeList<NoiseExit>(64, Allocator.Temp);
            bool handover = Boundary.IsCreated && Boundary.Length > 0;

            if (OutdoorSource)
            {
                // Straight line from the source to every boundary cell facing it, then on through the grid.
                if (handover)
                {
                    var source = new NativeList<NoiseExit>(1, Allocator.Temp);
                    source.Add(new NoiseExit { Point = SourcePoint, Normal = float3.zero, Path = 0f, Factor = 1f, MaterialLoss = 0f });
                    EnterFromOutdoors(source);
                    source.Dispose();
                    Run();
                }
            }
            else if (FindStart(StartCell, out int3 start))
            {
                Stats[1] = Grid.CellLinear(start);
                Write(start, new FieldCell { Key = 1f, PathLength = 0f, MaterialLoss = 0f, Parent = -1 });
                Push(1f, start);
                Run();

                if (handover)
                {
                    // Out through the exits, across the open air in a straight line, and into every volume facing them (this one too).
                    if (!_stopped && _rawExits.Length > 0)
                    {
                        var relay = new NativeList<NoiseExit>(_rawExits.Length, Allocator.Temp);
                        MergeExits(_rawExits, relay);
                        EnterFromOutdoors(relay);
                        relay.Dispose();
                        Run();
                    }

                    if (Exits.IsCreated)
                        MergeExits(_rawExits, Exits);
                }
            }

            _heads.Dispose();
            _moveOffsets.Dispose();
            _moveKinds.Dispose();
            _factors.Dispose();
            _scaledFactors.Dispose();
            _steps.Dispose();
            _targetMaxKey.Dispose();
            _targetDone.Dispose();
            _rawExits.Dispose();
            Stats[0] = _settled;
            Stats[3] = _pushes;

            // Box of the reached bricks, so samples far from the field skip it.
            int3 min = int.MaxValue;
            int3 max = int.MinValue;
            int plane = Grid.BrickDims.x * Grid.BrickDims.y;
            for (int i = 0; i < Field.UsedBricks.Length; i++)
            {
                int brick = Field.UsedBricks[i];
                int bz = brick / plane;
                int rest = brick - bz * plane;
                int by = rest / Grid.BrickDims.x;
                int3 b = new int3(rest - by * Grid.BrickDims.x, by, bz);
                min = math.min(min, b);
                max = math.max(max, b);
            }

            if (Stats.Length >= 10)
            {
                Stats[4] = min.x; Stats[5] = min.y; Stats[6] = min.z;
                Stats[7] = max.x; Stats[8] = max.y; Stats[9] = max.z;
            }
        }

        /// <summary>Dijkstra until the queue is empty (or every target listener is reached).</summary>
        private void Run()
        {
            float cellSize = Grid.CellSize;
            float dbPerUnit = Grid.DbPerUnit;
            int targetCount = TargetCells.IsCreated ? TargetCells.Length : 0;
            bool handover = Boundary.IsCreated && Boundary.Length > 0;
            bool scaledLoss = MaterialLossScale < 1f;

            while (_queued > 0)
            {
                HeapNode node = Pop();
                int3 cell = node.Cell;
                int brick = Grid.BrickLinear(cell);
                int local = HearingGridView.LocalIndex(cell);
                int fieldBase = Field.BrickSlots[brick] * HearingGridData.BrickCells; // the cell is in the field, so its brick has a slot
                FieldCell current = Field.Cells[fieldBase + local];
                if (node.Key > current.Key)
                    continue; // stale entry, a cheaper path was found later

                _settled++;
                int cellLinear = Grid.CellLinear(cell);
                float currentFactor = current.Key / math.max(1f, current.PathLength); // 10^(face dB / 20) so far

                uint mask = MoveTable.AllFree;
                int boundary = -1;
                int moveSlot = Grid.MoveSlots[brick];
                if (moveSlot >= 0)
                {
                    int index = moveSlot * HearingGridData.BrickCells + local;
                    mask = Grid.MoveMasks[index];
                    boundary = Grid.BoundaryOf[index];
                }

                // A cell the sound just came in through from the open air is not an exit: the straight line it came along covers that.
                if (handover && boundary >= 0 && current.Parent != FieldCell.FromOutdoors)
                {
                    // Leaves through the cheapest outside face of the cell (the wall, window or doorway at the volume edge).
                    float exitFactor = Boundary[boundary].MinFactor;
                    if (exitFactor < float.PositiveInfinity)
                    {
                        _rawExits.Add(new NoiseExit
                        {
                            Point = (float3)cell + 0.5f,
                            Normal = Boundary[boundary].Normal,
                            Path = current.PathLength,
                            Factor = currentFactor * exitFactor,
                            MaterialLoss = current.MaterialLoss + 20f * math.log10(exitFactor),
                        });
                    }
                }

                if (targetCount > 0)
                {
                    bool useful = false;
                    for (int t = 0; t < targetCount; t++)
                    {
                        if (_targetDone[t])
                            continue;

                        int3 target = TargetCells[t];
                        if (math.all(target == cell))
                        {
                            _targetDone[t] = true;
                            _targetsLeft--;
                            continue;
                        }

                        // The best this listener could get through this cell: no more loss, straight line from here.
                        float rest = math.length((float3)(target - cell)) * cellSize;
                        if (math.max(1f, current.PathLength + rest) * currentFactor <= _targetMaxKey[t])
                            useful = true;
                    }

                    if (_targetsLeft == 0)
                    {
                        _stopped = true;
                        break; // every listener that could hear it has its final value
                    }

                    if (!useful)
                        continue; // no listener can hear the noise through this cell
                }

                // Neighbours in the same brick (the cell is not on the brick's border) share its field slot.
                int3 inBrick = cell & 7;
                bool interior = math.all(inBrick >= 1) && math.all(inBrick <= 6);

                uint moves = mask & MoveTable.AllFree;
                uint lossy = mask >> 26;
                while (moves != 0)
                {
                    int bit = math.tzcnt(moves);
                    moves &= moves - 1;
                    int3 d = _moveOffsets[bit];
                    int kind = _moveKinds[bit];

                    int loss = 0;
                    float lossFactor = 1f;
                    float lossDb = 0f;
                    if (kind == 1 && lossy != 0)
                    {
                        int axis = d.x != 0 ? 0 : (d.y != 0 ? 1 : 2);
                        int k = axis * 2 + (d[axis] > 0 ? 1 : 0);
                        if ((lossy & (1u << k)) != 0)
                        {
                            // The face byte sits on the lower cell: this one for + moves, the neighbour for - moves.
                            int3 lower = d[axis] > 0 ? cell : cell + d;
                            loss = Grid.Read(lower, axis);
                            if (loss > 0)
                            {
                                // Structure-borne sound: scaled faces are the ones crossed going down (or all of them).
                                bool scaled = scaledLoss && (!DownwardOnly || d.y < 0);
                                lossFactor = scaled ? _scaledFactors[loss] : _factors[loss];
                                lossDb = loss * dbPerUnit * (scaled ? MaterialLossScale : 1f);
                            }
                        }
                    }

                    float path = current.PathLength + _steps[kind] * cellSize;
                    if (path > MaxPathLength)
                        continue;

                    float key = math.max(1f, path) * currentFactor * lossFactor;
                    if (key > _maxKey)
                        continue;

                    int3 next = cell + d;
                    int fieldIndex = interior ? fieldBase + HearingGridView.LocalIndex(next) : FieldIndex(next);
                    if (fieldIndex >= 0 && key >= Field.Cells[fieldIndex].Key)
                        continue;

                    var value = new FieldCell { Key = key, PathLength = path, MaterialLoss = current.MaterialLoss + lossDb, Parent = cellLinear };
                    if (fieldIndex >= 0)
                        Field.Cells[fieldIndex] = value;
                    else
                        Write(next, value);
                    Push(key, next);
                }
            }
        }

        /// <summary>
        /// Seeds every boundary cell that faces one of <paramref name="sources"/> (exits, or the outdoor source) with the straight-line
        /// path from it, when that beats what the cell has. An exit only sends sound out of its own side (its normal), and a boundary
        /// cell only takes sound arriving from its outside. Bricks out of reach are skipped as a whole.
        /// </summary>
        private void EnterFromOutdoors(NativeList<NoiseExit> sources)
        {
            float cellSize = Grid.CellSize;
            var reach = new NativeArray<float>(sources.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < sources.Length; i++)
            {
                NoiseExit e = sources[i];
                float metres = math.min(_maxKey / e.Factor, MaxPathLength) - e.Path;
                reach[i] = metres / cellSize;
            }

            float cheapestSource = float.PositiveInfinity;
            for (int i = 0; i < sources.Length; i++)
                cheapestSource = math.min(cheapestSource, sources[i].Factor);

            var candidates = new NativeList<int>(sources.Length, Allocator.Temp);
            for (int brick = 0; brick < BoundaryRanges.Length; brick++)
            {
                int2 range = BoundaryRanges[brick];
                if (range.y == 0)
                    continue;

                int plane = Grid.BrickDims.x * Grid.BrickDims.y;
                int bz = brick / plane;
                int rest = brick - bz * plane;
                int by = rest / Grid.BrickDims.x;
                float3 min = new float3(rest - by * Grid.BrickDims.x, by, bz) * HearingGridData.BrickSize;
                float3 max = min + HearingGridData.BrickSize;

                candidates.Clear();
                for (int i = 0; i < sources.Length; i++)
                {
                    if (reach[i] <= 0f)
                        continue;
                    float3 p = sources[i].Point;
                    float3 gap = math.max(min - p, math.max(0f, p - max));
                    if (math.lengthsq(gap) <= reach[i] * reach[i])
                        candidates.Add(i);
                }

                if (candidates.Length == 0)
                    continue;

                for (int k = range.x; k < range.x + range.y; k++)
                {
                    BoundaryCell b = Boundary[k];
                    if (b.MinFactor * cheapestSource >= _maxKey)
                        continue; // a wall no source here can get through, even from 1 m
                    float3 point = (float3)b.Cell + 0.5f;
                    float bestKey = _maxKey;
                    int bestSource = -1;
                    float bestDistance = 0f;
                    float bestEntry = 1f;
                    for (int c = 0; c < candidates.Length; c++)
                    {
                        int i = candidates[c];
                        NoiseExit e = sources[i];
                        float3 v = point - e.Point;
                        if (math.dot(b.Normal, v) >= 0f)
                            continue; // arrives from inside the volume
                        if (math.any(e.Normal != 0f) && math.dot(e.Normal, v) <= 0f)
                            continue; // behind the exit
                        float d = math.length(v);
                        if (d > reach[i])
                            continue;
                        float entry = b.FactorAlong(v, true); // the outside face it comes in through
                        if (entry == float.PositiveInfinity)
                            continue;
                        float key = math.max(1f, e.Path + d * cellSize) * e.Factor * entry;
                        if (key < bestKey)
                        {
                            bestKey = key;
                            bestSource = i;
                            bestDistance = d;
                            bestEntry = entry;
                        }
                    }

                    if (bestSource < 0)
                        continue;

                    int fieldIndex = FieldIndex(b.Cell);
                    if (fieldIndex >= 0 && bestKey >= Field.Cells[fieldIndex].Key)
                        continue;

                    NoiseExit from = sources[bestSource];
                    var value = new FieldCell
                    {
                        Key = bestKey,
                        PathLength = from.Path + bestDistance * cellSize,
                        MaterialLoss = from.MaterialLoss + 20f * math.log10(bestEntry),
                        Parent = FieldCell.FromOutdoors,
                    };
                    if (fieldIndex >= 0)
                        Field.Cells[fieldIndex] = value;
                    else
                        Write(b.Cell, value);
                    Push(bestKey, b.Cell);
                }
            }

            candidates.Dispose();
            reach.Dispose();
        }

        /// <summary>Keeps the best exit per 4x4x4-cell block and outward direction, so relays and outdoor samples stay cheap.</summary>
        private static void MergeExits(NativeList<NoiseExit> raw, NativeList<NoiseExit> merged)
        {
            merged.Clear();
            var buckets = new NativeHashMap<long, int>(raw.Length, Allocator.Temp);
            for (int i = 0; i < raw.Length; i++)
            {
                NoiseExit e = raw[i];
                int3 block = (int3)math.floor(e.Point) >> 2;
                int3 dir = (int3)math.round(e.Normal);
                long bucket = ((long)(block.x & 0xFFFF) << 32) | ((long)(block.y & 0xFFFF) << 16) | (long)(block.z & 0xFFFF);
                bucket |= (long)((dir.x + 1) + (dir.y + 1) * 3 + (dir.z + 1) * 9) << 48;
                float key = math.max(1f, e.Path) * e.Factor;
                if (buckets.TryGetValue(bucket, out int index))
                {
                    NoiseExit old = merged[index];
                    if (key < math.max(1f, old.Path) * old.Factor)
                        merged[index] = e;
                }
                else
                {
                    buckets.Add(bucket, merged.Length);
                    merged.Add(e);
                }
            }

            buckets.Dispose();
        }

        /// <summary>The start cell, or the emptiest cell next to it when the source sits inside a floor or a wall.</summary>
        private bool FindStart(int3 cell, out int3 start)
        {
            start = cell;
            if (Grid.IsOutside(cell))
                return false; // outdoor sources are handed over by the caller
            if (Grid.Fill(cell) < 128)
                return true;

            int best = int.MaxValue;
            for (int i = 0; i < 27; i++)
            {
                int3 candidate = cell + HoodCell(i);
                if (Grid.IsOutside(candidate))
                    continue;
                int fill = Grid.Fill(candidate);
                if (fill < best)
                {
                    best = fill;
                    start = candidate;
                }
            }

            return best != int.MaxValue;
        }

        /// <summary>Neighbour i of the 3x3x3 neighbourhood, i = (dx+1) + (dy+1)*3 + (dz+1)*9.</summary>
        private static int3 HoodCell(int i)
        {
            int z = i / 9;
            int rest = i - z * 9;
            int y = rest / 3;
            return new int3(rest - y * 3 - 1, y - 1, z - 1);
        }


        /// <summary>Index of a cell in <see cref="NoiseField.Cells"/>, -1 when its brick has no slot yet.</summary>
        private int FieldIndex(int3 cell)
        {
            int slot = Field.BrickSlots[Grid.BrickLinear(cell)];
            return slot < 0 ? -1 : slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell);
        }

        private FieldCell ReadField(int3 cell)
        {
            int index = FieldIndex(cell);
            return index < 0 ? FieldCell.Unreached : Field.Cells[index];
        }

        [BurstDiscard]
        private static void MarkManaged(ref int flag) => flag = 1;

        private void Write(int3 cell, FieldCell value)
        {
            int brick = Grid.BrickLinear(cell);
            int slot = Field.BrickSlots[brick];
            if (slot < 0)
            {
                slot = Field.Cells.Length / HearingGridData.BrickCells;
                Field.BrickSlots[brick] = slot;
                Field.UsedBricks.Add(brick);
                int start = Field.Cells.Length;
                Field.Cells.ResizeUninitialized(start + HearingGridData.BrickCells);
                FieldCell empty = FieldCell.Unreached;
                for (int i = 0; i < HearingGridData.BrickCells; i++)
                    Field.Cells[start + i] = empty;
            }

            Field.Cells[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)] = value;
        }

        private int Bucket(float key) => (int)((math.asuint(math.max(1f, key)) >> 16) - _bucketBase);

        private void Push(float key, int3 cell)
        {
            _pushes++;
            int bucket = math.min(Bucket(key), _heads.Length - 1);
            Heap.Add(new HeapNode { Key = key, Cell = cell, Next = _heads[bucket] });
            _heads[bucket] = Heap.Length - 1;
            _queued++;
            if (bucket < _current)
                _current = bucket;
        }

        private HeapNode Pop()
        {
            while (_heads[_current] < 0)
                _current++;
            int index = _heads[_current];
            HeapNode node = Heap[index];
            _heads[_current] = node.Next;
            _queued--;
            if (_queued == 0)
                Heap.Clear(); // every bucket is empty: the node pool can start over
            return node;
        }
    }
}
