using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Which cells are outside every volume, built once when the grid loads and never written again (dynamic obstacle stamps never change
    /// outsideness, design 6.7). The main thread reads it (Emit, sampling) while a stamp job writes the grid, so it is a separate copy.
    /// Per brick: all outside, all inside, or partly covered with one bit per cell.
    /// </summary>
    public struct OutsideLookup : IDisposable
    {
        public const int AllOutside = -1;
        public const int AllInside = -2;

        /// <summary>Per grid brick: <see cref="AllOutside"/>, <see cref="AllInside"/> or the index of its 8 words in <see cref="Bits"/>.</summary>
        [ReadOnly] public NativeArray<int> BrickKind;

        /// <summary>8 words (512 bits) per partly covered brick; bit set = outside.</summary>
        [ReadOnly] public NativeArray<ulong> Bits;

        public int3 BrickDims;
        public int3 CellDims;

        public bool IsCreated => BrickKind.IsCreated;

        public bool InBounds(int3 cell) => math.all(cell >= 0) && math.all(cell < CellDims);

        public bool IsOutside(int3 cell)
        {
            if (!InBounds(cell))
                return true;
            int3 b = cell >> 3;
            int kind = BrickKind[b.x + b.y * BrickDims.x + b.z * BrickDims.x * BrickDims.y];
            if (kind == AllOutside)
                return true;
            if (kind == AllInside)
                return false;
            int local = HearingGridView.LocalIndex(cell);
            return ((Bits[kind * 8 + (local >> 6)] >> (local & 63)) & 1ul) != 0;
        }

        /// <summary>Partly covered brick (some cells inside, some outside).</summary>
        public bool IsPartial(int3 brick)
        {
            if (math.any(brick < 0) || math.any(brick >= BrickDims))
                return false;
            return BrickKind[brick.x + brick.y * BrickDims.x + brick.z * BrickDims.x * BrickDims.y] >= 0;
        }

        /// <summary>
        /// The bake closes the faces from inside cells to outside cells only in bricks that are partly covered or have a partly covered
        /// + neighbour (elsewhere the stored byte is the measured one and readers treat it as blocking). Stamps do the same.
        /// </summary>
        public bool ClosesOutsideFaces(int3 brick)
        {
            if (IsPartial(brick))
                return true;
            for (int axis = 0; axis < 3; axis++)
            {
                int3 next = brick;
                next[axis] += 1;
                if (IsPartial(next))
                    return true;
            }

            return false;
        }

        /// <summary>Builds the lookup from a freshly loaded grid (no job may be writing it).</summary>
        public static OutsideLookup Build(in HearingGridView grid)
        {
            int bricks = math.max(1, grid.BrickMap.Length);
            int stored = math.max(1, grid.Cells.Length / (HearingGridData.BrickCells * HearingGridData.CellStride));
            var lookup = new OutsideLookup
            {
                BrickKind = new NativeArray<int>(bricks, Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                Bits = new NativeArray<ulong>(stored * 8, Allocator.Persistent),
                BrickDims = grid.BrickDims,
                CellDims = grid.CellDims,
            };
            new BuildJob { Grid = grid, BrickKind = lookup.BrickKind, Bits = lookup.Bits }.Run();
            return lookup;
        }

        public void Dispose()
        {
            if (BrickKind.IsCreated)
                BrickKind.Dispose();
            if (Bits.IsCreated)
                Bits.Dispose();
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct BuildJob : IJob
        {
            public HearingGridView Grid;
            public NativeArray<int> BrickKind;
            public NativeArray<ulong> Bits;

            public void Execute()
            {
                int partial = 0;
                for (int brick = 0; brick < Grid.BrickMap.Length; brick++)
                {
                    int slot = Grid.BrickMap[brick];
                    if (slot == HearingGridData.BrickOutside)
                    {
                        BrickKind[brick] = AllOutside;
                        continue;
                    }

                    BrickKind[brick] = AllInside;
                    if (slot < 0)
                        continue;

                    int any = 0;
                    for (int local = 0; local < HearingGridData.BrickCells; local++)
                    {
                        int index = (slot * HearingGridData.BrickCells + local) * HearingGridData.CellStride + HearingGridData.FillByte;
                        if (Grid.Cells[index] != HearingGridData.OutsideFill)
                            continue;
                        if (any == 0)
                        {
                            any = 1;
                            BrickKind[brick] = partial++;
                        }

                        int word = BrickKind[brick] * 8 + (local >> 6);
                        Bits[word] |= 1ul << (local & 63);
                    }
                }
            }
        }
    }
}
