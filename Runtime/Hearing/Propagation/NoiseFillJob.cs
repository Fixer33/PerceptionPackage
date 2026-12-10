using Unity.Burst;
using Unity.Collections;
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

        private int _pushes;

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

            var steps = new NativeArray<float>(4, Allocator.Temp);
            steps[1] = 1f;
            steps[2] = 1.41421356f;
            steps[3] = 1.73205081f;

            // Key factor per face loss byte: 10^(dB / 20), so keys multiply instead of adding logarithms.
            var factors = new NativeArray<float>(256, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int units = 0; units < 256; units++)
                factors[units] = math.pow(10f, units * dbPerUnit / 20f);

            int targetCount = TargetCells.IsCreated ? TargetCells.Length : 0;
            int targetsLeft = targetCount;
            var targetDone = new NativeArray<bool>(math.max(1, targetCount), Allocator.Temp);
            var targetMaxKey = new NativeArray<float>(math.max(1, targetCount), Allocator.Temp);
            for (int t = 0; t < targetCount; t++)
                targetMaxKey[t] = math.pow(10f, TargetMaxAttenuation[t] / 20f);

            // The 3x3x3 neighbourhood: brick slots of the 27 cells, and the faces between them (index axis * 27 + cell index).
            var slots = new NativeArray<int>(27, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var faces = new NativeArray<byte>(81, Allocator.Temp, NativeArrayOptions.UninitializedMemory);

            while (Heap.Length > 0)
            {
                HeapNode node = Pop();
                int3 cell = node.Cell;
                FieldCell current = ReadField(cell);
                if (node.Key > current.Key)
                    continue; // stale entry, a cheaper path was found later

                settled++;
                int cellLinear = Grid.CellLinear(cell);
                float currentFactor = current.Key / math.max(1f, current.PathLength); // 10^(face dB / 20) so far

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

                        // The best this listener could get through this cell: no more loss, straight line from here.
                        float rest = math.length((float3)(target - cell)) * cellSize;
                        if (math.max(1f, current.PathLength + rest) * currentFactor <= targetMaxKey[t])
                            useful = true;
                    }

                    if (targetsLeft == 0)
                        break; // every listener that could hear it has its final value
                    if (!useful)
                        continue; // no listener can hear the noise through this cell
                }

                bool allOpen = ReadNeighbourhood(cell, slots, faces);

                for (int i = 0; i < 27; i++)
                {
                    if (i == 13)
                        continue; // the cell itself

                    int3 d = HoodCell(i);
                    int kind = math.abs(d.x) + math.abs(d.y) + math.abs(d.z);
                    int loss = 0;
                    if (!allOpen)
                    {
                        loss = MoveLoss(faces, d);
                        if (loss == HearingGridData.Blocking || (kind > 1 && loss != 0))
                            continue;
                    }

                    float path = current.PathLength + steps[kind] * cellSize;
                    if (path > MaxPathLength)
                        continue;

                    float key = math.max(1f, path) * currentFactor * factors[loss];
                    if (key > maxKey)
                        continue;

                    int3 next = cell + d;
                    int fieldIndex = FieldIndex(next);
                    if (fieldIndex >= 0 && key >= Field.Cells[fieldIndex].Key)
                        continue;

                    var value = new FieldCell { Key = key, PathLength = path, MaterialLoss = current.MaterialLoss + loss * dbPerUnit, Parent = cellLinear };
                    if (fieldIndex >= 0)
                        Field.Cells[fieldIndex] = value;
                    else
                        Write(next, value);
                    Push(key, next);
                }
            }

            slots.Dispose();
            faces.Dispose();
            factors.Dispose();
            steps.Dispose();
            targetMaxKey.Dispose();
            targetDone.Dispose();
            Stats[0] = settled;
            Stats[3] = _pushes;
        }

        /// <summary>Fills the neighbourhood tables; true when all 27 cells are in air bricks (every move is free).</summary>
        private bool ReadNeighbourhood(int3 cell, NativeArray<int> slots, NativeArray<byte> faces)
        {
            int own = Grid.Slot(cell);
            if (own >= 0 && Grid.OpenBlock.IsCreated)
            {
                if (Grid.OpenBlock[own * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)] != 0)
                    return true;
            }
            else if (own == HearingGridData.BrickAir)
            {
                int3 local = cell & 7;
                if (math.all(local >= 1) && math.all(local <= 6))
                    return true; // deep inside an air brick: the whole neighbourhood is that brick
            }

            bool allAir = true;
            for (int i = 0; i < 27; i++)
            {
                int slot = Grid.Slot(cell + HoodCell(i));
                slots[i] = slot;
                allAir &= slot == HearingGridData.BrickAir;
            }

            if (allAir)
                return true;

            for (int axis = 0; axis < 3; axis++)
            for (int i = 0; i < 27; i++)
            {
                int3 lower = HoodCell(i);
                if (lower[axis] > 0)
                    continue; // only faces between cells of the neighbourhood

                int3 upper = lower;
                upper[axis] += 1;
                int lowerSlot = slots[i];
                int upperSlot = slots[HoodIndex(upper)];
                byte face;
                if (lowerSlot == HearingGridData.BrickOutside || upperSlot == HearingGridData.BrickOutside)
                    face = HearingGridData.Blocking;
                else if (lowerSlot == HearingGridData.BrickAir)
                    face = 0;
                else
                    face = Grid.Cells[(lowerSlot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell + lower)) * HearingGridData.CellStride + axis];
                faces[axis * 27 + i] = face;
            }

            return false;
        }

        /// <summary>Same as <see cref="HearingGridView.MoveLoss"/>, read from the neighbourhood table.</summary>
        private static int MoveLoss(NativeArray<byte> faces, int3 offset)
        {
            int full = (offset.x != 0 ? 1 : 0) | (offset.y != 0 ? 2 : 0) | (offset.z != 0 ? 4 : 0);
            int worst = 0;
            for (int mask = 0; mask < full; mask++)
            {
                if ((mask & full) != mask)
                    continue;

                int3 corner = new((mask & 1) != 0 ? offset.x : 0, (mask & 2) != 0 ? offset.y : 0, (mask & 4) != 0 ? offset.z : 0);
                for (int axis = 0; axis < 3; axis++)
                {
                    int bit = 1 << axis;
                    if ((full & bit) == 0 || (mask & bit) != 0)
                        continue;

                    int3 lower = corner;
                    if (offset[axis] < 0)
                        lower[axis] -= 1;
                    int face = faces[axis * 27 + HoodIndex(lower)];
                    if (face == HearingGridData.Blocking)
                        return HearingGridData.Blocking;
                    worst = math.max(worst, face);
                }
            }

            return worst;
        }

        /// <summary>The start cell, or the emptiest cell next to it when the source sits inside a floor or a wall.</summary>
        private bool FindStart(int3 cell, out int3 start)
        {
            start = cell;
            if (!Grid.IsOutside(cell) && Grid.Fill(cell) < 128)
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

        private static int HoodIndex(int3 d) => (d.x + 1) + (d.y + 1) * 3 + (d.z + 1) * 9;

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
