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

            // Snap the origin to the cell grid so re-bakes of a moved volume line up with the old cells.
            Vector3 origin = new(Mathf.Floor(all.min.x / cell) * cell, Mathf.Floor(all.min.y / cell) * cell, Mathf.Floor(all.min.z / cell) * cell);
            Vector3 extent = all.max - origin;
            var cellDims = new Vector3Int(Mathf.CeilToInt(extent.x / cell), Mathf.CeilToInt(extent.y / cell), Mathf.CeilToInt(extent.z / cell));
            int bs = HearingGridData.BrickSize;
            var brickDims = new Vector3Int((cellDims.x + bs - 1) / bs, (cellDims.y + bs - 1) / bs, (cellDims.z + bs - 1) / bs);

            int brickCount = brickDims.x * brickDims.y * brickDims.z;
            var brickMap = new int[brickCount];
            var cells = new List<byte>(256 * HearingGridData.BrickCells * HearingGridData.CellStride);
            float brickSize = cell * bs;
            int closedFaces = 0;

            // The region covers the brick plus the voxels up to the next cells' centres on the + sides (the + faces reach there).
            int regionEdge = bs * n + n + 1;
            var regionSize = new Vector3Int(regionEdge, regionEdge, regionEdge);

            using var voxelizer = new GeometryVoxelizer();
            var brickCells = new NativeArray<byte>(HearingGridData.BrickCells * HearingGridData.CellStride, Allocator.TempJob);
            var stats = new NativeArray<int>(2, Allocator.TempJob);
            var managed = new byte[brickCells.Length];

            try
            {
                for (int bz = 0; bz < brickDims.z; bz++)
                for (int by = 0; by < brickDims.y; by++)
                for (int bx = 0; bx < brickDims.x; bx++)
                {
                    int linear = bx + by * brickDims.x + bz * brickDims.x * brickDims.y;
                    Vector3 brickMin = origin + new Vector3(bx, by, bz) * brickSize;
                    var brickBounds = new Bounds(brickMin + Vector3.one * (brickSize * 0.5f), Vector3.one * brickSize);

                    if (!IntersectsAny(brickBounds, volumes))
                    {
                        brickMap[linear] = HearingGridData.BrickOutside;
                        continue;
                    }

                    var regionMin = new Vector3Int(bx, by, bz) * (bs * n);
                    if (!voxelizer.Rasterize(data, origin, voxel, regionMin, regionSize, false))
                    {
                        brickMap[linear] = HearingGridData.BrickAir;
                        continue;
                    }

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
                    {
                        brickMap[linear] = HearingGridData.BrickAir;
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

            data.SetBaked(origin, brickDims, brickMap, cells.ToArray(), (float)timer.Elapsed.TotalSeconds, closedFaces);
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
