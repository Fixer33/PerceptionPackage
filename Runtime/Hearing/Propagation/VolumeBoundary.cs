using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// A cell inside a volume with at least one face to the outside: where sound leaves a volume for the open air and where outdoor sound
    /// enters one. <see cref="Normal"/> points outward (the sum of its outside directions, normalized).
    /// </summary>
    public struct BoundaryCell
    {
        public int3 Cell;
        public float3 Normal;

        /// <summary>10^(dB / 20) of the outside face on the -X/-Y/-Z side (+infinity = blocking or not an outside face).</summary>
        public float3 FactorNeg;

        /// <summary>Same for the +X/+Y/+Z side.</summary>
        public float3 FactorPos;

        /// <summary>Cheapest outside face of the cell (the exit factor), +infinity when all are blocking.</summary>
        public float MinFactor => math.min(math.cmin(FactorNeg), math.cmin(FactorPos));

        /// <summary>
        /// Factor of the cheapest outside face sound moving along <paramref name="direction"/> can cross (from outside in, or from inside
        /// out when <paramref name="direction"/> points outward).
        /// </summary>
        public float FactorAlong(float3 direction, bool inward)
        {
            float best = float.PositiveInfinity;
            for (int axis = 0; axis < 3; axis++)
            {
                float v = inward ? direction[axis] : -direction[axis];
                if (v > 1e-4f)
                    best = math.min(best, FactorNeg[axis]); // entering through the - face / leaving through it
                else if (v < -1e-4f)
                    best = math.min(best, FactorPos[axis]);
            }

            return best;
        }
    }

    /// <summary>
    /// Every boundary cell of the loaded grid, grouped by brick, with a lookup from cell to entry. Built once when a grid loads.
    /// Outdoors (outside every volume) sound travels in a straight line; these cells are the hand-over points between the grid and it.
    /// </summary>
    public struct VolumeBoundary : IDisposable
    {
        public NativeList<BoundaryCell> Cells;

        /// <summary>Per grid brick: first index in <see cref="Cells"/> and count.</summary>
        public NativeArray<int2> BrickRanges;

        /// <summary>Linear cell index -> index in <see cref="Cells"/>.</summary>
        public NativeHashMap<int, int> Index;

        public bool IsCreated => Cells.IsCreated;

        /// <summary>Loads the boundary baked into <paramref name="data"/> (cells grouped by brick).</summary>
        public static VolumeBoundary Build(in HearingGridView grid, HearingGridData data, float dbPerUnit)
        {
            int[] cells = data.BoundaryCells ?? Array.Empty<int>();
            byte[] loss = data.BoundaryLoss ?? Array.Empty<byte>();
            int bricks = grid.BrickMap.Length;
            var boundary = new VolumeBoundary
            {
                Cells = new NativeList<BoundaryCell>(math.max(1, cells.Length), Allocator.Persistent),
                BrickRanges = new NativeArray<int2>(math.max(1, bricks), Allocator.Persistent),
                Index = new NativeHashMap<int, int>(math.max(1, cells.Length), Allocator.Persistent),
            };

            if (loss.Length != cells.Length * 6 || cells.Length == 0)
                return boundary; // baked before the hand-over existed: no outdoor hearing until re-baked

            var cellArray = new NativeArray<int>(cells, Allocator.TempJob);
            var lossArray = new NativeArray<byte>(loss, Allocator.TempJob);
            new BuildJob
            {
                Grid = grid,
                CellIndices = cellArray,
                Loss = lossArray,
                DbPerUnit = dbPerUnit,
                Cells = boundary.Cells,
                BrickRanges = boundary.BrickRanges,
                Index = boundary.Index,
            }.Run();
            cellArray.Dispose();
            lossArray.Dispose();
            return boundary;
        }

        [BurstCompile(CompileSynchronously = true)]
        private struct BuildJob : IJob
        {
            public HearingGridView Grid;
            [ReadOnly] public NativeArray<int> CellIndices;
            [ReadOnly] public NativeArray<byte> Loss;
            public float DbPerUnit;
            public NativeList<BoundaryCell> Cells;
            public NativeArray<int2> BrickRanges;
            public NativeHashMap<int, int> Index;

            public void Execute()
            {
                for (int i = 0; i < CellIndices.Length; i++)
                {
                    int3 cell = Grid.CellFromLinear(CellIndices[i]);
                    float3 normal = float3.zero;
                    float3 neg = float.PositiveInfinity;
                    float3 pos = float.PositiveInfinity;
                    for (int k = 0; k < 6; k++)
                    {
                        int axis = k >> 1;
                        int3 d = int3.zero;
                        d[axis] = (k & 1) == 0 ? -1 : 1;
                        if (!Grid.IsOutside(cell + d))
                            continue;
                        normal += d;
                        byte value = Loss[i * 6 + k];
                        if (value == HearingGridData.Blocking)
                            continue;
                        float factor = math.pow(10f, value * DbPerUnit / 20f);
                        if ((k & 1) == 0)
                            neg[axis] = factor;
                        else
                            pos[axis] = factor;
                    }

                    int brick = Grid.BrickLinear(cell);
                    int2 range = BrickRanges[brick];
                    if (range.y == 0)
                        range.x = Cells.Length;
                    range.y++;
                    BrickRanges[brick] = range;
                    Index.TryAdd(CellIndices[i], Cells.Length);
                    Cells.Add(new BoundaryCell
                    {
                        Cell = cell,
                        Normal = math.normalizesafe(normal, new float3(0f, 1f, 0f)),
                        FactorNeg = neg,
                        FactorPos = pos,
                    });
                }
            }
        }

        public void Dispose()
        {
            if (Cells.IsCreated)
                Cells.Dispose();
            if (BrickRanges.IsCreated)
                BrickRanges.Dispose();
            if (Index.IsCreated)
                Index.Dispose();
        }
    }

    /// <summary>
    /// A point where a noise's sound leaves the volumes for the open air (a settled boundary cell; neighbours merged). Outdoor listeners
    /// hear the best exit: <c>key = max(1, Path + distance) * Factor</c>.
    /// </summary>
    public struct NoiseExit
    {
        /// <summary>Cell centre in cell units (grid-local, a cell's centre is cell + 0.5).</summary>
        public float3 Point;

        public float3 Normal;

        /// <summary>Path length to the exit, metres.</summary>
        public float Path;

        /// <summary>10^(material dB / 20) of the path so far.</summary>
        public float Factor;

        public float MaterialLoss;
    }
}
