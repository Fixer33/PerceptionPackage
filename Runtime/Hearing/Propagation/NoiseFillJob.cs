using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Spreads one noise through the grid (Dijkstra, cheapest attenuation first). The attenuation of a cell is
    /// <c>20 log10(max(1, path length)) + material loss on the path</c>; the fill stops at <see cref="MaxAttenuation"/> (the noise is
    /// below every listener's threshold there) or at <see cref="MaxPathLength"/>. Moves go to all 26 neighbours; a diagonal move is
    /// allowed only through open air (every cell it cuts past has loss 0), so sound never leaks through diagonal cracks in walls.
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

        /// <summary>[0] cells settled, [1] the start cell actually used (linear, -1 = no passable cell near the source), [2] 1 when it ran without Burst, [3] heap pushes.</summary>
        public NativeArray<int> Stats;

        /// <summary>
        /// Optional: the ear cells of the listeners that could hear this noise, with the most attenuation each can still hear
        /// (<see cref="TargetMaxAttenuation"/> = source dB - its threshold). When given, a cell is only expanded while some unreached
        /// listener could still hear the noise through it (lower bound: path so far + straight distance to the ear), and the fill stops
        /// once every listener is reached. Listener values stay exact; the rest of the field is partial. Empty = full fill.
        /// </summary>
        [ReadOnly] public NativeArray<int3> TargetCells;

        [ReadOnly] public NativeArray<float> TargetMaxAttenuation;

        public struct HeapNode
        {
            public float Key;
            public int3 Cell;
        }

        public void Execute()
        {
            Field.Clear();
            Heap.Clear();
            Stats[0] = 0;
            Stats[1] = -1;
            int managed = 0;
            MarkManaged(ref managed);
            Stats[2] = managed;
            _pushes = 0;

            if (!FindStart(StartCell, out int3 start))
                return;

            Stats[1] = Grid.CellLinear(start);
            Write(start, new FieldCell { Key = 1f, PathLength = 0f, MaterialLoss = 0f, Parent = -1 });
            Push(1f, start);

            int settled = 0;
            float cellSize = Grid.CellSize;
            float dbPerUnit = Grid.DbPerUnit;
            float maxKey = math.pow(10f, MaxAttenuation / 20f);

            // Material factor per (step kind, loss units): 10^(dB / 20), so keys multiply instead of adding logarithms.
            var steps = new NativeArray<float>(4, Allocator.Temp);
            steps[1] = 1f;
            steps[2] = 1.41421356f;
            steps[3] = 1.73205081f;
            var factors = new NativeArray<float>(4 * 256, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int kind = 1; kind <= 3; kind++)
            for (int units = 0; units < 256; units++)
                factors[kind * 256 + units] = math.pow(10f, units * dbPerUnit * steps[kind] / 20f);

            int targetCount = TargetCells.IsCreated ? TargetCells.Length : 0;
            int targetsLeft = targetCount;
            var targetDone = new NativeArray<bool>(math.max(1, targetCount), Allocator.Temp);
            var targetMaxKey = new NativeArray<float>(math.max(1, targetCount), Allocator.Temp);
            for (int t = 0; t < targetCount; t++)
                targetMaxKey[t] = math.pow(10f, TargetMaxAttenuation[t] / 20f);

            // The 3x3x3 neighbourhood of the current cell, read once: index (dx+1) + (dy+1)*3 + (dz+1)*9.
            var hood = new NativeArray<byte>(27, Allocator.Temp, NativeArrayOptions.UninitializedMemory);

            while (Heap.Length > 0)
            {
                HeapNode node = Pop();
                int3 cell = node.Cell;
                FieldCell current = ReadField(cell);
                if (node.Key > current.Key)
                    continue; // stale entry, a cheaper path was found later

                settled++;
                int cellLinear = Grid.CellLinear(cell);
                float currentFactor = current.Key / math.max(1f, current.PathLength); // 10^(material dB / 20) so far

                if (targetCount > 0)
                {
                    bool useful = false;
                    for (int t = 0; t < targetCount; t++)
                    {
                        if (targetDone[t])
                            continue;

                        int3 target = TargetCells[t];
                        if (math.all(target == cell))
                        {
                            targetDone[t] = true;
                            targetsLeft--;
                            continue;
                        }

                        // The best this listener could get through this cell: no more material, straight line from here.
                        float rest = math.length((float3)(target - cell)) * cellSize;
                        if (math.max(1f, current.PathLength + rest) * currentFactor <= targetMaxKey[t])
                            useful = true;
                    }

                    if (targetsLeft == 0)
                        break; // every listener that could hear it has its final value
                    if (!useful)
                        continue; // no listener can hear the noise through this cell
                }

                // Fast path: the cell and all its neighbours sit in one brick (local coordinate 1..6 on every axis), so grid and field
                // cells are at fixed offsets from the cell's own index and need no brick lookups.
                int3 local = cell & 7;
                bool interior = math.all(local >= 1) && math.all(local <= 6);
                int fieldBase = -1;
                bool allAir;
                if (interior)
                {
                    int brickLinear = Grid.BrickLinear(cell);
                    int gridSlot = Grid.BrickMap[brickLinear];
                    fieldBase = Field.BrickSlots[brickLinear] * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell);
                    if (gridSlot == HearingGridData.BrickAir)
                    {
                        allAir = true;
                    }
                    else
                    {
                        int gridBase = gridSlot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell);
                        int any = 0;
                        for (int i = 0; i < 27; i++)
                        {
                            byte value = Grid.Cells[gridBase + HoodOffset(i)];
                            hood[i] = value;
                            any |= value;
                        }

                        allAir = any == 0;
                    }
                }
                else
                {
                    int any = 0;
                    for (int i = 0; i < 27; i++)
                    {
                        byte value = Grid.Read(cell + HoodCell(i));
                        hood[i] = value;
                        any |= value;
                    }

                    allAir = any == 0;
                }

                for (int i = 0; i < 27; i++)
                {
                    if (i == 13)
                        continue; // the cell itself

                    int3 d = HoodCell(i);
                    int kind = math.abs(d.x) + math.abs(d.y) + math.abs(d.z);
                    byte loss = 0;
                    if (!allAir)
                    {
                        loss = hood[i];
                        if (loss == HearingGridData.Blocking)
                            continue;
                        if (kind > 1 && !DiagonalIsOpen(hood, d.x, d.y, d.z))
                            continue;
                    }

                    float step = steps[kind];
                    float path = current.PathLength + step * cellSize;
                    if (path > MaxPathLength)
                        continue;

                    float key = math.max(1f, path) * currentFactor * factors[kind * 256 + loss];
                    if (key > maxKey)
                        continue;

                    int3 next = cell + d;
                    int fieldIndex = fieldBase >= 0 ? fieldBase + HoodOffset(i) : FieldIndex(next);
                    if (fieldIndex >= 0 && key >= Field.Cells[fieldIndex].Key)
                        continue;

                    float material = current.MaterialLoss + loss * dbPerUnit * step;
                    var value = new FieldCell { Key = key, PathLength = path, MaterialLoss = material, Parent = cellLinear };
                    if (fieldIndex >= 0)
                        Field.Cells[fieldIndex] = value;
                    else
                        Write(next, value);
                    Push(key, next);
                }
            }

            hood.Dispose();
            factors.Dispose();
            steps.Dispose();
            targetMaxKey.Dispose();
            targetDone.Dispose();
            Stats[0] = settled;
            Stats[3] = _pushes;
        }

        /// <summary>The start cell, or the most open cell next to it when the source sits inside a floor or a wall.</summary>
        private bool FindStart(int3 cell, out int3 start)
        {
            start = cell;
            byte best = Grid.Read(cell);
            if (best == 0)
                return true;

            for (int dz = -1; dz <= 1; dz++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int3 candidate = cell + new int3(dx, dy, dz);
                byte loss = Grid.Read(candidate);
                if (loss < best)
                {
                    best = loss;
                    start = candidate;
                }
            }

            return best != HearingGridData.Blocking;
        }

        /// <summary>A diagonal move needs every cell it cuts past (the face and edge cells between the two) to be open air.</summary>
        private static bool DiagonalIsOpen(NativeArray<byte> hood, int dx, int dy, int dz)
        {
            int full = (dx != 0 ? 1 : 0) | (dy != 0 ? 2 : 0) | (dz != 0 ? 4 : 0);
            for (int mask = 1; mask < full; mask++)
            {
                if ((mask & full) != mask)
                    continue;

                int px = (mask & 1) != 0 ? dx : 0;
                int py = (mask & 2) != 0 ? dy : 0;
                int pz = (mask & 4) != 0 ? dz : 0;
                if (hood[(px + 1) + (py + 1) * 3 + (pz + 1) * 9] != 0)
                    return false;
            }

            return true;
        }

        /// <summary>Neighbour i of the 3x3x3 neighbourhood, i = (dx+1) + (dy+1)*3 + (dz+1)*9.</summary>
        private static int3 HoodCell(int i)
        {
            int z = i / 9;
            int rest = i - z * 9;
            int y = rest / 3;
            return new int3(rest - y * 3 - 1, y - 1, z - 1);
        }

        /// <summary>Offset of neighbour i from the cell inside one brick (x + 8y + 64z).</summary>
        private static int HoodOffset(int i)
        {
            int3 d = HoodCell(i);
            return d.x + d.y * 8 + d.z * 64;
        }

        /// <summary>Index of a cell in <see cref="NoiseField.Cells"/>, -1 when its brick has no slot yet.</summary>
        private int FieldIndex(int3 cell)
        {
            int slot = Field.BrickSlots[Grid.BrickLinear(cell)];
            return slot < 0 ? -1 : slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell);
        }

        private FieldCell ReadField(int3 cell)
        {
            int slot = Field.BrickSlots[Grid.BrickLinear(cell)];
            if (slot < 0)
                return FieldCell.Unreached;
            return Field.Cells[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)];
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
                int needed = start + HearingGridData.BrickCells;
                if (Field.Cells.Capacity < needed)
                    Field.Cells.Capacity = math.max(needed, Field.Cells.Capacity * 2); // grow geometrically, not one brick at a time
                Field.Cells.ResizeUninitialized(needed);
                FieldCell empty = FieldCell.Unreached;
                for (int i = 0; i < HearingGridData.BrickCells; i++)
                    Field.Cells[start + i] = empty;
            }

            Field.Cells[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)] = value;
        }

        private int _pushes;

        private void Push(float key, int3 cell)
        {
            _pushes++;
            Heap.Add(new HeapNode { Key = key, Cell = cell });
            int i = Heap.Length - 1;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                HeapNode up = Heap[parent];
                HeapNode down = Heap[i];
                if (up.Key <= down.Key)
                    break;
                Heap[parent] = down;
                Heap[i] = up;
                i = parent;
            }
        }

        private HeapNode Pop()
        {
            HeapNode top = Heap[0];
            int last = Heap.Length - 1;
            Heap[0] = Heap[last];
            Heap.ResizeUninitialized(last);

            int count = Heap.Length;
            int i = 0;
            while (true)
            {
                int left = i * 2 + 1;
                if (left >= count)
                    break;
                int right = left + 1;
                int smallest = right < count && Heap[right].Key < Heap[left].Key ? right : left;
                HeapNode node = Heap[i];
                HeapNode child = Heap[smallest];
                if (node.Key <= child.Key)
                    break;
                Heap[i] = child;
                Heap[smallest] = node;
                i = smallest;
            }

            return top;
        }
    }
}
