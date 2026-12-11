using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Writes a re-measured box of cells into the loaded grid (design 6.7, worker thread): face and fill bytes (outside cells keep the
    /// blocking bytes the bake gave them), brick slots for air bricks from the spare pool, the outside-face factors of boundary cells
    /// (exterior doors) and the move masks of the box grown by one cell. Runs after every fill in flight and before every fill started
    /// after it (see <see cref="HearingWorld.GridWriteHandle"/>).
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct GridStampJob : IJob
    {
        public NativeArray<int> BrickMap;
        public NativeArray<byte> Cells;

        [NativeDisableContainerSafetyRestriction] public NativeArray<int> MoveSlots;
        [NativeDisableContainerSafetyRestriction] public NativeArray<uint> Masks;
        [NativeDisableContainerSafetyRestriction] public NativeArray<int> BoundaryOf;

        /// <summary>Boundary cells of the volumes (their factors are patched).</summary>
        public NativeArray<BoundaryCell> Boundary;

        [ReadOnly] public NativeHashMap<int, int> BoundaryIndex;
        public OutsideLookup Outside;

        /// <summary>The measured bytes of the box (<see cref="FaceBakeJob"/> output, <see cref="BoxSize"/> cells).</summary>
        [ReadOnly] public NativeArray<byte> Faces;

        public int3 BoxMin;
        public int3 BoxSize;

        /// <summary>(brick, cell slot) for air bricks of the box; the main thread took the slots from the spare pool.</summary>
        [ReadOnly] public NativeArray<int2> NewCellSlots;

        /// <summary>(brick, mask slot) for bricks that had no masks (free air) and need them now.</summary>
        [ReadOnly] public NativeArray<int2> NewMaskSlots;

        public int3 BrickDims;
        public float DbPerUnit;

        /// <summary>[0] stored bytes that changed, [1] masks recomputed.</summary>
        public NativeArray<int> Stats;

        public void Execute()
        {
            const int stride = HearingGridData.CellStride;
            var grid = new HearingGridView
            {
                BrickMap = BrickMap,
                Cells = Cells,
                MoveSlots = MoveSlots,
                MoveMasks = Masks,
                BoundaryOf = BoundaryOf,
                BrickDims = BrickDims,
                CellDims = BrickDims * HearingGridData.BrickSize,
                DbPerUnit = DbPerUnit,
            };

            for (int i = 0; i < NewCellSlots.Length; i++)
            {
                int2 entry = NewCellSlots[i];
                BrickMap[entry.x] = entry.y;
                int start = entry.y * HearingGridData.BrickCells * stride;
                for (int b = 0; b < HearingGridData.BrickCells * stride; b++)
                    Cells[start + b] = 0;
            }

            for (int i = 0; i < NewMaskSlots.Length; i++)
                MoveSlots[NewMaskSlots[i].x] = NewMaskSlots[i].y;

            // Bytes.
            int changed = 0;
            for (int z = 0; z < BoxSize.z; z++)
            for (int y = 0; y < BoxSize.y; y++)
            for (int x = 0; x < BoxSize.x; x++)
            {
                int3 cell = BoxMin + new int3(x, y, z);
                if (Outside.IsOutside(cell))
                    continue; // outside cells keep blocking faces and the outside fill

                int slot = BrickMap[grid.BrickLinear(cell)];
                if (slot < 0)
                    continue; // cannot happen: every air brick of the box got a slot
                int src = (x + y * BoxSize.x + z * BoxSize.x * BoxSize.y) * stride;
                int dst = (slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)) * stride;
                bool closes = Outside.ClosesOutsideFaces(cell >> 3);
                for (int axis = 0; axis < 3; axis++)
                {
                    byte value = Faces[src + axis];
                    int3 upper = cell;
                    upper[axis] += 1;
                    if (closes && Outside.IsOutside(upper))
                        value = HearingGridData.Blocking;
                    if (Cells[dst + axis] != value)
                    {
                        Cells[dst + axis] = value;
                        changed++;
                    }
                }

                byte fill = Faces[src + HearingGridData.FillByte];
                if (Cells[dst + HearingGridData.FillByte] != fill)
                {
                    Cells[dst + HearingGridData.FillByte] = fill;
                    changed++;
                }
            }

            // Boundary: a face between an inside and an outside cell is where sound leaves / enters the volume; its loss is the factor.
            if (Boundary.Length > 0)
            {
                for (int z = 0; z < BoxSize.z; z++)
                for (int y = 0; y < BoxSize.y; y++)
                for (int x = 0; x < BoxSize.x; x++)
                {
                    int3 cell = BoxMin + new int3(x, y, z);
                    bool lowOutside = Outside.IsOutside(cell);
                    int src = (x + y * BoxSize.x + z * BoxSize.x * BoxSize.y) * stride;
                    for (int axis = 0; axis < 3; axis++)
                    {
                        int3 upper = cell;
                        upper[axis] += 1;
                        bool highOutside = Outside.IsOutside(upper);
                        if (lowOutside == highOutside)
                            continue;

                        int3 inside = lowOutside ? upper : cell;
                        if (!grid.InBounds(inside) || !BoundaryIndex.TryGetValue(grid.CellLinear(inside), out int k))
                            continue;

                        byte value = Faces[src + axis];
                        float factor = value == HearingGridData.Blocking ? float.PositiveInfinity : math.pow(10f, value * DbPerUnit / 20f);
                        BoundaryCell entry = Boundary[k];
                        if (lowOutside)
                            entry.FactorNeg[axis] = factor; // the inside cell is the upper one: its - face
                        else
                            entry.FactorPos[axis] = factor;
                        Boundary[k] = entry;
                    }
                }
            }

            // Masks: whole bricks that just got mask slots, then the box grown by one cell.
            var faces = new MoveTable.GridFaceBits { Grid = grid };
            int masks = 0;
            int plane = BrickDims.x * BrickDims.y;
            for (int i = 0; i < NewMaskSlots.Length; i++)
            {
                int brick = NewMaskSlots[i].x;
                int slot = NewMaskSlots[i].y;
                int bz = brick / plane;
                int rest = brick - bz * plane;
                int by = rest / BrickDims.x;
                int3 min = new int3(rest - by * BrickDims.x, by, bz) * HearingGridData.BrickSize;
                for (int local = 0; local < HearingGridData.BrickCells; local++)
                {
                    int3 cell = min + new int3(local & 7, (local >> 3) & 7, local >> 6);
                    Masks[slot * HearingGridData.BrickCells + local] = MoveTable.MaskFor(grid, cell, ref faces);
                    BoundaryOf[slot * HearingGridData.BrickCells + local] =
                        !Outside.IsOutside(cell) && BoundaryIndex.TryGetValue(grid.CellLinear(cell), out int k) ? k : -1;
                    masks++;
                }
            }

            // A mask reads the face bits of lower cells within one cell of it: compute those once for the box grown by two.
            int3 lo = math.max(BoxMin - 1, 0);
            int3 hi = math.min(BoxMin + BoxSize, grid.CellDims - 1);
            var boxBits = new BoxFaceBits { Grid = grid, Min = math.max(BoxMin - 2, 0) };
            boxBits.Size = math.min(BoxMin + BoxSize + 1, grid.CellDims - 1) - boxBits.Min + 1;
            boxBits.Bits = new NativeArray<byte>(boxBits.Size.x * boxBits.Size.y * boxBits.Size.z, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            for (int z = 0; z < boxBits.Size.z; z++)
            for (int y = 0; y < boxBits.Size.y; y++)
            for (int x = 0; x < boxBits.Size.x; x++)
                boxBits.Bits[x + boxBits.Size.x * (y + boxBits.Size.y * z)] = (byte)MoveTable.FaceBitsAt(grid, boxBits.Min + new int3(x, y, z));

            for (int z = lo.z; z <= hi.z; z++)
            for (int y = lo.y; y <= hi.y; y++)
            for (int x = lo.x; x <= hi.x; x++)
            {
                int3 cell = new int3(x, y, z);
                int slot = MoveSlots[grid.BrickLinear(cell)];
                if (slot < 0)
                    continue; // free air (all moves free) or outside
                Masks[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)] = MoveTable.MaskFor(grid, cell, ref boxBits);
                masks++;
            }

            boxBits.Bits.Dispose();

            Stats[0] = changed;
            Stats[1] = masks;
        }

        /// <summary>Face bits precomputed for a box of lower cells; outside it, read from the grid (0 off the grid).</summary>
        private struct BoxFaceBits : MoveTable.IFaceBits
        {
            public HearingGridView Grid;
            public NativeArray<byte> Bits;
            public int3 Min;
            public int3 Size;

            public int Get(int3 lower)
            {
                int3 p = lower - Min;
                if (math.all(p >= 0) && math.all(p < Size))
                    return Bits[p.x + Size.x * (p.y + Size.y * p.z)];
                return Grid.InBounds(lower) ? MoveTable.FaceBitsAt(Grid, lower) : 0;
            }
        }
    }
}
