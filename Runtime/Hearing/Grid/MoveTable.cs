using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Built when a grid loads: for every cell of a brick that has any geometry, outside cells or such a neighbour, one 32-bit move mask
    /// and the cell's boundary index. The fill reads one mask per settled cell instead of the faces around it.
    /// <para>
    /// Bits 0-25: the move to neighbour <c>b</c> is allowed (neighbours in (dx, dy, dz) order, x fastest, the cell itself skipped; a
    /// diagonal move is allowed only when it is free). Bits 26-31: the straight move -X, +X, -Y, +Y, -Z, +Z crosses a face with loss
    /// (read that face). Bricks without a mask slot are deep open air: every move is free.
    /// </para>
    /// </summary>
    public struct MoveTable : IDisposable
    {
        public const uint AllFree = (1u << 26) - 1u;
        public const int FreeBrick = -1;
        public const int OutsideBrick = -2;

        /// <summary>Per grid brick: mask slot, <see cref="FreeBrick"/> or <see cref="OutsideBrick"/>.</summary>
        public NativeArray<int> BrickSlots;

        /// <summary>Per mask slot cell (slot * 512 + local index).</summary>
        public NativeArray<uint> Masks;

        /// <summary>Per mask slot cell: index in <see cref="VolumeBoundary.Cells"/>, -1 when not a boundary cell.</summary>
        public NativeArray<int> BoundaryOf;

        /// <summary>Mask slots in use; the arrays hold <see cref="Capacity"/> (the rest is the spare pool dynamic obstacle stamps take from).</summary>
        public int UsedSlots;

        public int Capacity;

        public bool IsCreated => BrickSlots.IsCreated;

        /// <summary>Bit (26 + k) for straight move k = -X, +X, -Y, +Y, -Z, +Z; and the move bit of each straight move.</summary>
        public static int StraightMoveBit(int k)
        {
            int3 d = int3.zero;
            d[k >> 1] = (k & 1) == 0 ? -1 : 1;
            return MoveBit(d);
        }

        /// <summary>Move bit of an offset (each component -1..1, not all 0).</summary>
        public static int MoveBit(int3 d)
        {
            int i = (d.x + 1) + (d.y + 1) * 3 + (d.z + 1) * 9;
            return i < 13 ? i : i - 1;
        }

        /// <param name="spareSlots">Extra mask slots allocated for runtime stamps (design 6.7).</param>
        public static MoveTable Build(in HearingGridView grid, in VolumeBoundary boundary, int spareSlots = 0)
        {
            int bricks = grid.BrickMap.Length;
            var slots = new NativeArray<int>(math.max(1, bricks), Allocator.Persistent);
            int count = 0;
            int3 dims = grid.BrickDims;
            for (int bz = 0; bz < dims.z; bz++)
            for (int by = 0; by < dims.y; by++)
            for (int bx = 0; bx < dims.x; bx++)
            {
                int brick = bx + by * dims.x + bz * dims.x * dims.y;
                int map = grid.BrickMap[brick];
                if (map == HearingGridData.BrickOutside)
                {
                    slots[brick] = OutsideBrick;
                    continue;
                }

                bool needs = map >= 0;
                for (int i = 0; i < 27 && !needs; i++)
                {
                    int3 n = new int3(bx, by, bz) + new int3(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1);
                    if (math.any(n < 0) || math.any(n >= dims))
                    {
                        needs = true;
                        continue;
                    }

                    needs = grid.BrickMap[n.x + n.y * dims.x + n.z * dims.x * dims.y] != HearingGridData.BrickAir;
                }

                slots[brick] = needs ? count++ : FreeBrick;
            }

            int capacity = math.max(1, count + math.max(0, spareSlots));
            var table = new MoveTable
            {
                BrickSlots = slots,
                Masks = new NativeArray<uint>(capacity * HearingGridData.BrickCells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                BoundaryOf = new NativeArray<int>(capacity * HearingGridData.BrickCells, Allocator.Persistent, NativeArrayOptions.UninitializedMemory),
                UsedSlots = count,
                Capacity = capacity,
            };

            // Per cell: which of its three + faces are free (bits 0-2) and passable (bits 3-5); then the masks from those bits.
            var faceBits = new NativeArray<byte>(math.max(1, count) * HearingGridData.BrickCells, Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
            JobHandle bits = new FaceBitsJob { Grid = grid, BrickSlots = table.BrickSlots, Bits = faceBits }.Schedule(bricks, 4);
            JobHandle masks = new MaskJob { Grid = grid, BrickSlots = table.BrickSlots, Bits = faceBits, Masks = table.Masks }.Schedule(bricks, 4, bits);
            masks.Complete();
            faceBits.Dispose();
            new BoundaryJob { Grid = grid, BrickSlots = table.BrickSlots, BoundaryOf = table.BoundaryOf, Boundary = boundary.Cells.AsArray() }.Run();
            return table;
        }

        public void Dispose()
        {
            if (BrickSlots.IsCreated)
                BrickSlots.Dispose();
            if (Masks.IsCreated)
                Masks.Dispose();
            if (BoundaryOf.IsCreated)
                BoundaryOf.Dispose();
        }

        private static int3 BrickMin(int brick, int3 dims)
        {
            int plane = dims.x * dims.y;
            int bz = brick / plane;
            int rest = brick - bz * plane;
            int by = rest / dims.x;
            return new int3(rest - by * dims.x, by, bz) * HearingGridData.BrickSize;
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct FaceBitsJob : IJobParallelFor
        {
            public HearingGridView Grid;
            [ReadOnly] public NativeArray<int> BrickSlots;
            [NativeDisableParallelForRestriction] public NativeArray<byte> Bits;

            public void Execute(int brick)
            {
                int slot = BrickSlots[brick];
                if (slot < 0)
                    return;

                int3 min = BrickMin(brick, Grid.BrickDims);
                for (int local = 0; local < HearingGridData.BrickCells; local++)
                {
                    int3 cell = min + new int3(local & 7, (local >> 3) & 7, local >> 6);
                    Bits[slot * HearingGridData.BrickCells + local] = (byte)FaceBitsAt(Grid, cell);
                }
            }
        }

        /// <summary>
        /// Face bits of a cell (the lower cell of its three + faces): bits 0-2 the face is free (no loss), bits 3-5 it is passable
        /// (not blocking). 0 for outside cells and faces to an outside cell. Read straight from the grid.
        /// </summary>
        public static int FaceBitsAt(in HearingGridView grid, int3 cell)
        {
            int bits = 0;
            if (grid.IsOutside(cell))
                return 0;

            for (int axis = 0; axis < 3; axis++)
            {
                int3 up = cell;
                up[axis] += 1;
                if (grid.IsOutside(up))
                    continue;
                byte face = grid.Read(cell, axis);
                if (face == 0)
                    bits |= 1 << axis;
                if (face != HearingGridData.Blocking)
                    bits |= 8 << axis;
            }

            return bits;
        }

        /// <summary>Source of a lower cell's face bits for <see cref="MaskFor{T}"/>.</summary>
        public interface IFaceBits
        {
            int Get(int3 lower);
        }

        /// <summary>Face bits read straight from the grid (runtime stamps; same result as the table built at load).</summary>
        public struct GridFaceBits : IFaceBits
        {
            public HearingGridView Grid;

            public int Get(int3 lower) => Grid.InBounds(lower) ? FaceBitsAt(Grid, lower) : 0;
        }

        /// <summary>Face bits from the per-slot table built at load: free brick = all free, outside / off the grid = closed.</summary>
        private struct TableFaceBits : IFaceBits
        {
            public HearingGridView Grid;
            public NativeArray<int> BrickSlots;
            public NativeArray<byte> Bits;

            public int Get(int3 lower)
            {
                if (!Grid.InBounds(lower))
                    return 0;
                int slot = BrickSlots[Grid.BrickLinear(lower)];
                if (slot == FreeBrick)
                    return 0x3F;
                if (slot == OutsideBrick)
                    return 0;
                return Bits[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(lower)];
            }
        }

        /// <summary>
        /// The move mask of one cell. It depends on the faces whose lower cell is within one cell of it (straight moves: its own and the
        /// minus-side neighbours'; diagonal moves: every face they cut past), so after faces change, the masks of those cells grown by
        /// one are recomputed.
        /// </summary>
        public static uint MaskFor<T>(in HearingGridView grid, int3 cell, ref T faces) where T : struct, IFaceBits
        {
            if (grid.IsOutside(cell))
                return 0;

            uint mask = 0;
            for (int i = 0; i < 27; i++)
            {
                if (i == 13)
                    continue;
                int3 d = new int3(i % 3 - 1, i / 3 % 3 - 1, i / 9 - 1);
                int bit = i < 13 ? i : i - 1;
                int kind = math.abs(d.x) + math.abs(d.y) + math.abs(d.z);
                if (kind == 1)
                {
                    int axis = d.x != 0 ? 0 : (d.y != 0 ? 1 : 2);
                    int3 lower = d[axis] > 0 ? cell : cell + d;
                    int bits = faces.Get(lower);
                    if ((bits & (8 << axis)) == 0)
                        continue; // blocked
                    mask |= 1u << bit;
                    if ((bits & (1 << axis)) == 0)
                        mask |= 1u << (26 + axis * 2 + (d[axis] > 0 ? 1 : 0));
                }
                else if (DiagonalFree(cell, d, ref faces))
                {
                    mask |= 1u << bit;
                }
            }

            return mask;
        }

        /// <summary>Every face the diagonal move cuts past is free (the same faces as <see cref="HearingGridView.MoveLoss"/>).</summary>
        private static bool DiagonalFree<T>(int3 cell, int3 offset, ref T faces) where T : struct, IFaceBits
        {
            int full = (offset.x != 0 ? 1 : 0) | (offset.y != 0 ? 2 : 0) | (offset.z != 0 ? 4 : 0);
            for (int m = 0; m < full; m++)
            {
                if ((m & full) != m)
                    continue;

                int3 corner = cell + new int3((m & 1) != 0 ? offset.x : 0, (m & 2) != 0 ? offset.y : 0, (m & 4) != 0 ? offset.z : 0);
                for (int axis = 0; axis < 3; axis++)
                {
                    int bit = 1 << axis;
                    if ((full & bit) == 0 || (m & bit) != 0)
                        continue;

                    int3 lower = corner;
                    if (offset[axis] < 0)
                        lower[axis] -= 1;
                    if ((faces.Get(lower) & (1 << axis)) == 0)
                        return false;
                }
            }

            return true;
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct MaskJob : IJobParallelFor
        {
            public HearingGridView Grid;
            [ReadOnly] public NativeArray<int> BrickSlots;
            [ReadOnly] public NativeArray<byte> Bits;
            [NativeDisableParallelForRestriction] public NativeArray<uint> Masks;

            public void Execute(int brick)
            {
                int slot = BrickSlots[brick];
                if (slot < 0)
                    return;

                var faces = new TableFaceBits { Grid = Grid, BrickSlots = BrickSlots, Bits = Bits };
                int3 min = BrickMin(brick, Grid.BrickDims);
                for (int local = 0; local < HearingGridData.BrickCells; local++)
                {
                    int3 cell = min + new int3(local & 7, (local >> 3) & 7, local >> 6);
                    Masks[slot * HearingGridData.BrickCells + local] = MaskFor(Grid, cell, ref faces);
                }
            }
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct BoundaryJob : IJob
        {
            public HearingGridView Grid;
            [ReadOnly] public NativeArray<int> BrickSlots;
            public NativeArray<int> BoundaryOf;
            [ReadOnly] public NativeArray<BoundaryCell> Boundary;

            public void Execute()
            {
                for (int i = 0; i < BoundaryOf.Length; i++)
                    BoundaryOf[i] = -1;

                for (int k = 0; k < Boundary.Length; k++)
                {
                    int3 cell = Boundary[k].Cell;
                    int slot = BrickSlots[Grid.BrickLinear(cell)];
                    if (slot >= 0)
                        BoundaryOf[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)] = k;
                }
            }
        }
    }
}
