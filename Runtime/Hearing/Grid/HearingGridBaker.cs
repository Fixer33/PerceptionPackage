using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Bakes physics colliders into a <see cref="HearingGridData"/>. Works in the Editor and at runtime (procedural levels).
    /// For each brick inside a <see cref="PlayableVolume"/>: rasterize the colliders into geometry voxels (<see cref="GeometryVoxelizer"/>),
    /// then measure each sound cell's faces on those voxels (<see cref="FaceBakeJob"/>). Dynamic materials are skipped.
    /// </summary>
    public static class HearingGridBaker
    {
        /// <summary>Bakes every enabled <see cref="PlayableVolume"/> in the loaded scenes.</summary>
        public static void Bake(HearingGridData data)
        {
            Bake(data, FindVolumes());
        }

        public static List<Bounds> FindVolumes()
        {
            var volumes = new List<Bounds>();
            foreach (var volume in Object.FindObjectsByType<PlayableVolume>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (volume.enabled)
                    volumes.Add(volume.WorldBounds);
            }

            return volumes;
        }

        public static void Bake(HearingGridData data, IReadOnlyList<Bounds> volumes)
        {
            var timer = Stopwatch.StartNew();
            if (volumes == null || volumes.Count == 0)
            {
                data.Clear();
                UnityEngine.Debug.LogWarning("[Perception] No PlayableVolume to bake.");
                return;
            }

            Physics.SyncTransforms();

            float cell = data.CellSize;
            int n = data.GeometrySubdivisions;
            float voxel = cell / n;
            Bounds all = volumes[0];
            for (int i = 1; i < volumes.Count; i++)
                all.Encapsulate(volumes[i]);

            // Snap the origin to the cell grid (one cell of outside below every volume, so every boundary face has voxels on both sides),
            // so re-bakes of a moved volume line up with the old cells.
            Vector3 origin = new(Mathf.Floor(all.min.x / cell) * cell - cell, Mathf.Floor(all.min.y / cell) * cell - cell, Mathf.Floor(all.min.z / cell) * cell - cell);
            Vector3 extent = all.max - origin;
            var cellDims = new Vector3Int(Mathf.CeilToInt(extent.x / cell), Mathf.CeilToInt(extent.y / cell), Mathf.CeilToInt(extent.z / cell));
            int bs = HearingGridData.BrickSize;
            var brickDims = new Vector3Int((cellDims.x + bs - 1) / bs, (cellDims.y + bs - 1) / bs, (cellDims.z + bs - 1) / bs);

            int brickCount = brickDims.x * brickDims.y * brickDims.z;
            var brickMap = new int[brickCount];
            var cells = new List<byte>(256 * HearingGridData.BrickCells * HearingGridData.CellStride);
            float brickSize = cell * bs;
            int closedFaces = 0;

            // Which cells are inside a volume (cell centre in a volume box).
            var partial = new bool[brickCount];
            var inside = new BitArray(brickCount * HearingGridData.BrickCells);
            for (int bz = 0; bz < brickDims.z; bz++)
            for (int by = 0; by < brickDims.y; by++)
            for (int bx = 0; bx < brickDims.x; bx++)
            {
                int linear = bx + by * brickDims.x + bz * brickDims.x * brickDims.y;
                Vector3 brickMin = origin + new Vector3(bx, by, bz) * brickSize;
                var brickBounds = new Bounds(brickMin + Vector3.one * (brickSize * 0.5f), Vector3.one * brickSize);
                int insideCells = CountInside(brickBounds, origin, cell, new Vector3Int(bx, by, bz), volumes, inside, linear);
                brickMap[linear] = insideCells == 0 ? HearingGridData.BrickOutside : HearingGridData.BrickAir;
                partial[linear] = insideCells > 0 && insideCells < HearingGridData.BrickCells;
            }

            // The region covers the brick plus the voxels up to the next cells' centres on the + sides (the + faces reach there).
            int regionEdge = bs * n + n + 1;
            var regionSize = new Vector3Int(regionEdge, regionEdge, regionEdge);

            using var voxelizer = new GeometryVoxelizer();
            var brickCells = new NativeArray<byte>(HearingGridData.BrickCells * HearingGridData.CellStride, Allocator.TempJob);
            var stats = new NativeArray<int>(2, Allocator.TempJob);
            var managed = new byte[brickCells.Length];
            // Outside bricks on the - side of a volume brick: baked only for the faces they share with it (the walls at the volume edge).
            var outsideBytes = new Dictionary<int, byte[]>();

            try
            {
                for (int bz = 0; bz < brickDims.z; bz++)
                for (int by = 0; by < brickDims.y; by++)
                for (int bx = 0; bx < brickDims.x; bx++)
                {
                    int linear = bx + by * brickDims.x + bz * brickDims.x * brickDims.y;
                    bool outside = brickMap[linear] == HearingGridData.BrickOutside;
                    if (outside && !HasInsideNeighbourAbove(new Vector3Int(bx, by, bz), brickDims, brickMap))
                        continue;

                    var regionMin = new Vector3Int(bx, by, bz) * (bs * n);
                    if (!voxelizer.Rasterize(data.LiveSettings, origin, voxel, regionMin, regionSize, false))
                        continue; // air (or an outside brick with nothing at the edge)

                    new FaceBakeJob
                    {
                        Loss = voxelizer.Loss,
                        Fraction = voxelizer.Fraction,
                        RegionSize = new Unity.Mathematics.int3(regionEdge, regionEdge, regionEdge),
                        Subdivisions = n,
                        DbPerUnit = data.DbPerUnit,
                        Cells = brickCells,
                        Stats = stats,
                    }.Run();

                    if (stats[1] != 0)
                        continue;

                    if (outside)
                    {
                        outsideBytes[linear] = brickCells.ToArray();
                        continue;
                    }

                    closedFaces += stats[0];
                    brickMap[linear] = cells.Count / (HearingGridData.BrickCells * HearingGridData.CellStride);
                    brickCells.CopyTo(managed);
                    cells.AddRange(managed);
                }
            }
            finally
            {
                brickCells.Dispose();
                stats.Dispose();
            }

            CollectBoundary(data, brickDims, brickMap, cells, partial, inside, outsideBytes);
            closedFaces += MarkOutsideCells(brickDims, brickMap, cells, partial, inside);
            data.SetBaked(origin, brickDims, brickMap, cells.ToArray(), (float)timer.Elapsed.TotalSeconds, closedFaces);
        }

        private static bool HasInsideNeighbourAbove(Vector3Int brick, Vector3Int brickDims, int[] brickMap)
        {
            for (int axis = 0; axis < 3; axis++)
            {
                Vector3Int next = brick;
                next[axis] += 1;
                if (next[axis] >= brickDims[axis])
                    continue;
                if (brickMap[next.x + next.y * brickDims.x + next.z * brickDims.x * brickDims.y] != HearingGridData.BrickOutside)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Every inside cell with an outside neighbour, with the loss of each of its outside faces, read before those faces are closed.
        /// A face's byte sits on its lower cell: the inside cell for + faces, the outside cell (a partly covered brick or a baked
        /// outside brick) for - faces.
        /// </summary>
        private static void CollectBoundary(HearingGridData data, Vector3Int brickDims, int[] brickMap, List<byte> cells, bool[] partial, BitArray inside,
            Dictionary<int, byte[]> outsideBytes)
        {
            const int stride = HearingGridData.CellStride;
            int bs = HearingGridData.BrickSize;
            var cellDims = brickDims * bs;
            var boundaryCells = new List<int>();
            var boundaryLoss = new List<byte>();

            int BrickOf(Vector3Int c) => (c.x >> 3) + (c.y >> 3) * brickDims.x + (c.z >> 3) * brickDims.x * brickDims.y;
            int Local(Vector3Int c) => (c.x & 7) + (c.y & 7) * 8 + (c.z & 7) * 64;
            bool InGrid(Vector3Int c) => c.x >= 0 && c.y >= 0 && c.z >= 0 && c.x < cellDims.x && c.y < cellDims.y && c.z < cellDims.z;

            bool IsOutside(Vector3Int c)
            {
                if (!InGrid(c))
                    return true;
                int brick = BrickOf(c);
                if (brickMap[brick] == HearingGridData.BrickOutside)
                    return true;
                return partial[brick] && !inside[brick * HearingGridData.BrickCells + Local(c)];
            }

            // Face byte stored on cell c (the lower cell of the face) along axis; 0 where nothing was baked (air).
            byte FaceOn(Vector3Int c, int axis)
            {
                if (!InGrid(c))
                    return 0;
                int brick = BrickOf(c);
                int slot = brickMap[brick];
                if (slot >= 0)
                    return cells[(slot * HearingGridData.BrickCells + Local(c)) * stride + axis];
                if (slot == HearingGridData.BrickOutside && outsideBytes.TryGetValue(brick, out byte[] bytes))
                    return bytes[Local(c) * stride + axis];
                return 0;
            }

            for (int bz = 0; bz < brickDims.z; bz++)
            for (int by = 0; by < brickDims.y; by++)
            for (int bx = 0; bx < brickDims.x; bx++)
            {
                int brick = bx + by * brickDims.x + bz * brickDims.x * brickDims.y;
                if (brickMap[brick] == HearingGridData.BrickOutside)
                    continue;

                for (int local = 0; local < HearingGridData.BrickCells; local++)
                {
                    var c = new Vector3Int(bx * bs + (local & 7), by * bs + ((local >> 3) & 7), bz * bs + (local >> 6));
                    if (IsOutside(c))
                        continue;

                    bool any = false;
                    for (int k = 0; k < 6; k++)
                    {
                        Vector3Int d = Vector3Int.zero;
                        d[k >> 1] = (k & 1) == 0 ? -1 : 1;
                        any |= IsOutside(c + d);
                    }

                    if (!any)
                        continue;

                    boundaryCells.Add(c.x + c.y * cellDims.x + c.z * cellDims.x * cellDims.y);
                    for (int k = 0; k < 6; k++)
                    {
                        int axis = k >> 1;
                        Vector3Int d = Vector3Int.zero;
                        d[axis] = (k & 1) == 0 ? -1 : 1;
                        if (!IsOutside(c + d))
                        {
                            boundaryLoss.Add(HearingGridData.Blocking);
                            continue;
                        }

                        boundaryLoss.Add((k & 1) == 0 ? FaceOn(c + d, axis) : FaceOn(c, axis));
                    }
                }
            }

            data.SetBoundary(boundaryCells.ToArray(), boundaryLoss.ToArray());
        }

        /// <summary>Marks which cells of a brick have their centre inside a volume; returns how many.</summary>
        private static int CountInside(Bounds brickBounds, Vector3 origin, float cell, Vector3Int brick, IReadOnlyList<Bounds> volumes, BitArray inside, int linear)
        {
            if (!IntersectsAny(brickBounds, volumes))
                return 0;

            int count = 0;
            int bs = HearingGridData.BrickSize;
            for (int local = 0; local < HearingGridData.BrickCells; local++)
            {
                var c = new Vector3Int(local & 7, (local >> 3) & 7, local >> 6);
                Vector3 center = origin + ((Vector3)(brick * bs + c) + Vector3.one * 0.5f) * cell;
                bool isInside = false;
                for (int i = 0; i < volumes.Count && !isInside; i++)
                    isInside = volumes[i].Contains(center);
                inside[linear * HearingGridData.BrickCells + local] = isInside;
                if (isInside)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Cells outside every volume (in partly covered bricks) get <see cref="HearingGridData.OutsideFill"/> and blocking faces; so does every
        /// face between an inside cell and an outside one. A face is stored on its lower cell, so a brick below/behind a partly covered brick
        /// is stored even when it is air. Returns the faces closed here.
        /// </summary>
        private static int MarkOutsideCells(Vector3Int brickDims, int[] brickMap, List<byte> cells, bool[] partial, BitArray inside)
        {
            const int stride = HearingGridData.CellStride;
            int brickBytes = HearingGridData.BrickCells * stride;
            int bs = HearingGridData.BrickSize;
            int closed = 0;

            int BrickLinear(int x, int y, int z) => x + y * brickDims.x + z * brickDims.x * brickDims.y;
            bool InsideBrickGrid(Vector3Int b) => b.x >= 0 && b.y >= 0 && b.z >= 0 && b.x < brickDims.x && b.y < brickDims.y && b.z < brickDims.z;

            bool IsOutside(Vector3Int c)
            {
                Vector3Int b = new(c.x >> 3, c.y >> 3, c.z >> 3);
                if (c.x < 0 || c.y < 0 || c.z < 0 || !InsideBrickGrid(b))
                    return true;
                int linear = BrickLinear(b.x, b.y, b.z);
                if (brickMap[linear] == HearingGridData.BrickOutside)
                    return true;
                if (!partial[linear])
                    return false;
                return !inside[linear * HearingGridData.BrickCells + (c.x & 7) + (c.y & 7) * 8 + (c.z & 7) * 64];
            }

            for (int bz = 0; bz < brickDims.z; bz++)
            for (int by = 0; by < brickDims.y; by++)
            for (int bx = 0; bx < brickDims.x; bx++)
            {
                int linear = BrickLinear(bx, by, bz);
                if (brickMap[linear] == HearingGridData.BrickOutside)
                    continue;

                bool touches = partial[linear];
                for (int axis = 0; axis < 3 && !touches; axis++)
                {
                    var next = new Vector3Int(bx, by, bz);
                    next[axis] += 1;
                    touches = InsideBrickGrid(next) && partial[BrickLinear(next.x, next.y, next.z)];
                }

                if (!touches)
                    continue;

                if (brickMap[linear] == HearingGridData.BrickAir)
                {
                    brickMap[linear] = cells.Count / brickBytes;
                    for (int i = 0; i < brickBytes; i++)
                        cells.Add(0);
                }

                int baseIndex = brickMap[linear] * brickBytes;
                for (int local = 0; local < HearingGridData.BrickCells; local++)
                {
                    var c = new Vector3Int(bx * bs + (local & 7), by * bs + ((local >> 3) & 7), bz * bs + (local >> 6));
                    int index = baseIndex + local * stride;
                    if (IsOutside(c))
                    {
                        for (int axis = 0; axis < 3; axis++)
                            cells[index + axis] = HearingGridData.Blocking;
                        cells[index + HearingGridData.FillByte] = HearingGridData.OutsideFill;
                        continue;
                    }

                    for (int axis = 0; axis < 3; axis++)
                    {
                        Vector3Int upper = c;
                        upper[axis] += 1;
                        if (IsOutside(upper) && cells[index + axis] != HearingGridData.Blocking)
                        {
                            if (cells[index + axis] == 0)
                                closed++;
                            cells[index + axis] = HearingGridData.Blocking;
                        }
                    }
                }
            }

            return closed;
        }

        private static bool IntersectsAny(Bounds bounds, IReadOnlyList<Bounds> volumes)
        {
            for (int i = 0; i < volumes.Count; i++)
            {
                if (volumes[i].Intersects(bounds))
                    return true;
            }

            return false;
        }
    }
}
