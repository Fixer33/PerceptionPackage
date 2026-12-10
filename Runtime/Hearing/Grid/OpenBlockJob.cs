using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Run when a grid loads: marks every stored cell whose 26 moves are all free (no face with loss and nothing outside in its 3x3x3
    /// block). The fill skips reading the neighbourhood of such cells.
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct OpenBlockJob : IJob
    {
        public HearingGridView Grid;

        /// <summary>One byte per stored cell (slot * 512 + local index): 1 = every move is free.</summary>
        public NativeArray<byte> OpenBlock;

        public void Execute()
        {
            for (int brick = 0; brick < Grid.BrickMap.Length; brick++)
            {
                int slot = Grid.BrickMap[brick];
                if (slot < 0)
                    continue;

                int plane = Grid.BrickDims.x * Grid.BrickDims.y;
                int bz = brick / plane;
                int rest = brick - bz * plane;
                int by = rest / Grid.BrickDims.x;
                int bx = rest - by * Grid.BrickDims.x;
                int3 brickMin = new int3(bx, by, bz) * HearingGridData.BrickSize;

                for (int local = 0; local < HearingGridData.BrickCells; local++)
                {
                    int3 cell = brickMin + new int3(local & 7, (local >> 3) & 7, local >> 6);
                    bool open = true;
                    for (int i = 0; i < 27 && open; i++)
                    {
                        if (i == 13)
                            continue;
                        int z = i / 9;
                        int r = i - z * 9;
                        int y = r / 3;
                        open = Grid.MoveLoss(cell, new int3(r - y * 3 - 1, y - 1, z - 1)) == 0;
                    }

                    OpenBlock[slot * HearingGridData.BrickCells + local] = (byte)(open ? 1 : 0);
                }
            }
        }
    }
}
