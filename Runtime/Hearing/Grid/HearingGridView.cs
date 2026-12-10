using Unity.Collections;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Read-only, Burst-friendly view of a baked grid (native copies of <see cref="HearingGridData"/>).
    /// </summary>
    public struct HearingGridView
    {
        [ReadOnly] public NativeArray<int> BrickMap;
        [ReadOnly] public NativeArray<byte> Cells;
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

        /// <summary>Stored loss byte: 255 outside the grid (blocks), 0 in air bricks.</summary>
        public byte Read(int3 cell)
        {
            if (!InBounds(cell))
                return HearingGridData.Blocking;

            int slot = BrickMap[BrickLinear(cell)];
            if (slot == HearingGridData.BrickOutside)
                return HearingGridData.Blocking;
            if (slot == HearingGridData.BrickAir)
                return 0;
            return Cells[slot * HearingGridData.BrickCells + LocalIndex(cell)];
        }

        public int3 WorldToCell(float3 world) => (int3)math.floor((world - Origin) / CellSize);

        public float3 CellCenter(int3 cell) => Origin + ((float3)cell + 0.5f) * CellSize;

        /// <summary>
        /// True when every cell on the straight segment between two cell centres is open air (loss 0), not counting the two end cells.
        /// Sampled every quarter cell, so a thin wall cannot be skipped.
        /// </summary>
        public bool IsAirLine(int3 from, int3 to)
        {
            float3 a = (float3)from;
            float3 b = (float3)to;
            float length = math.length(b - a);
            int steps = (int)math.ceil(length * 4f);
            for (int i = 0; i <= steps; i++)
            {
                float t = steps == 0 ? 0f : (float)i / steps;
                int3 cell = (int3)math.round(math.lerp(a, b, t));
                if (math.all(cell == from) || math.all(cell == to))
                    continue; // the end cells may touch a floor or a wall
                if (Read(cell) != 0)
                    return false;
            }

            return true;
        }
    }
}
