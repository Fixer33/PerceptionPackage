using Unity.Collections;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Read-only, Burst-friendly view of a baked grid (native copies of <see cref="HearingGridData"/>). Sound moves between cells across
    /// faces; a face's loss byte is stored on the cell below it (the one with the smaller coordinate on that axis).
    /// </summary>
    public struct HearingGridView
    {
        [ReadOnly] public NativeArray<int> BrickMap;

        /// <summary><see cref="HearingGridData.CellStride"/> bytes per cell: face +X, +Y, +Z, fill.</summary>
        [ReadOnly] public NativeArray<byte> Cells;

        /// <summary>Move masks built at load (see <see cref="MoveTable"/>); the fill needs them.</summary>
        [ReadOnly, Unity.Collections.LowLevel.Unsafe.NativeDisableContainerSafetyRestriction]
        public NativeArray<int> MoveSlots;

        [ReadOnly, Unity.Collections.LowLevel.Unsafe.NativeDisableContainerSafetyRestriction]
        public NativeArray<uint> MoveMasks;

        [ReadOnly, Unity.Collections.LowLevel.Unsafe.NativeDisableContainerSafetyRestriction]
        public NativeArray<int> BoundaryOf;

        public int3 BrickDims;
        public int3 CellDims;
        public float3 Origin;
        public float CellSize;
        public float DbPerUnit;

        public bool IsCreated => BrickMap.IsCreated && Cells.IsCreated;

        public bool InBounds(int3 cell) => math.all(cell >= 0) && math.all(cell < CellDims);

        public int BrickLinear(int3 cell)
        {
            int3 brick = cell >> 3;
            return brick.x + brick.y * BrickDims.x + brick.z * BrickDims.x * BrickDims.y;
        }

        public static int LocalIndex(int3 cell) => (cell.x & 7) + ((cell.y & 7) << 3) + ((cell.z & 7) << 6);

        public int CellLinear(int3 cell) => cell.x + cell.y * CellDims.x + cell.z * CellDims.x * CellDims.y;

        public int3 CellFromLinear(int linear)
        {
            int plane = CellDims.x * CellDims.y;
            int z = linear / plane;
            int rest = linear - z * plane;
            int y = rest / CellDims.x;
            return new int3(rest - y * CellDims.x, y, z);
        }

        /// <summary>Brick slot of a cell: <see cref="HearingGridData.BrickOutside"/> outside the grid or every volume, air, or the slot.</summary>
        public int Slot(int3 cell) => InBounds(cell) ? BrickMap[BrickLinear(cell)] : HearingGridData.BrickOutside;

        /// <summary>Outside every volume: outside bricks, and the cells of partly covered bricks marked with <see cref="HearingGridData.OutsideFill"/>.</summary>
        public bool IsOutside(int3 cell)
        {
            int slot = Slot(cell);
            if (slot == HearingGridData.BrickOutside)
                return true;
            return slot >= 0 && Cells[(slot * HearingGridData.BrickCells + LocalIndex(cell)) * HearingGridData.CellStride + HearingGridData.FillByte] == HearingGridData.OutsideFill;
        }

        /// <summary>Byte <paramref name="index"/> of a cell (0-2 faces, 3 fill): 255 outside, 0 in air bricks.</summary>
        public byte Read(int3 cell, int index)
        {
            int slot = Slot(cell);
            if (slot == HearingGridData.BrickOutside)
                return HearingGridData.Blocking;
            if (slot == HearingGridData.BrickAir)
                return 0;
            return Cells[(slot * HearingGridData.BrickCells + LocalIndex(cell)) * HearingGridData.CellStride + index];
        }

        /// <summary>How full a cell is, 0-254 (255 outside).</summary>
        public byte Fill(int3 cell) => Read(cell, HearingGridData.FillByte);

        /// <summary>Loss byte of the face between <paramref name="lower"/> and its + neighbour along <paramref name="axis"/>; 255 if either is outside.</summary>
        public byte FaceAbove(int3 lower, int axis)
        {
            int3 upper = lower;
            upper[axis] += 1;
            if (IsOutside(lower) || IsOutside(upper))
                return HearingGridData.Blocking;
            return Read(lower, axis);
        }

        /// <summary>
        /// Loss byte of a move by <paramref name="offset"/> (each component -1, 0 or 1). A straight move crosses one face; a diagonal move
        /// counts the worst face among all the faces it cuts past (the edges of the little box between the two cells), so it is free only
        /// through open air. 255 = blocked.
        /// </summary>
        public int MoveLoss(int3 cell, int3 offset)
        {
            int full = (offset.x != 0 ? 1 : 0) | (offset.y != 0 ? 2 : 0) | (offset.z != 0 ? 4 : 0);
            int worst = 0;
            for (int mask = 0; mask < full; mask++)
            {
                if ((mask & full) != mask)
                    continue;

                int3 corner = cell + Partial(offset, mask);
                for (int axis = 0; axis < 3; axis++)
                {
                    int bit = 1 << axis;
                    if ((full & bit) == 0 || (mask & bit) != 0)
                        continue;

                    int3 lower = corner;
                    if (offset[axis] < 0)
                        lower[axis] -= 1;
                    int face = FaceAbove(lower, axis);
                    if (face == HearingGridData.Blocking)
                        return HearingGridData.Blocking;
                    worst = math.max(worst, face);
                }
            }

            return worst;
        }

        private static int3 Partial(int3 offset, int mask) =>
            new((mask & 1) != 0 ? offset.x : 0, (mask & 2) != 0 ? offset.y : 0, (mask & 4) != 0 ? offset.z : 0);

        public int3 WorldToCell(float3 world) => (int3)math.floor((world - Origin) / CellSize);

        public float3 CellCenter(int3 cell) => Origin + ((float3)cell + 0.5f) * CellSize;

        /// <summary>
        /// True when the straight segment between two cell centres crosses only faces with at most <paramref name="openUnits"/> loss.
        /// </summary>
        public bool IsOpenLine(int3 from, int3 to, int openUnits)
        {
            float3 a = from;
            float3 b = to;
            int steps = (int)math.ceil(math.length(b - a) * 4f);
            int3 previous = from;
            for (int i = 1; i <= steps; i++)
            {
                int3 cell = (int3)math.round(math.lerp(a, b, (float)i / steps));
                if (math.all(cell == previous))
                    continue;

                int3 offset = math.clamp(cell - previous, -1, 1);
                int loss = MoveLoss(previous, offset);
                if (loss > openUnits)
                    return false;
                previous += offset;
                if (!math.all(previous == cell))
                    return false; // jumped more than one cell (should not happen at quarter-cell steps)
            }

            return true;
        }
    }
}
