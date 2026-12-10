using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Bakes physics colliders into a <see cref="HearingGridData"/>. Works in the Editor and at runtime (procedural levels).
    /// Each cell gets the loss of the strongest collider in it: dB per metre of its material x the thickness it fills in the cell
    /// (exact for axis-aligned boxes, sub-box sampling otherwise). Dynamic materials are skipped.
    /// </summary>
    public static class HearingGridBaker
    {
        private static readonly Collider[] Hits = new Collider[64];

        /// <summary>Bakes every enabled <see cref="PlayableVolume"/> in the loaded scenes.</summary>
        public static void Bake(HearingGridData data)
        {
            var volumes = new List<Bounds>();
            foreach (var volume in Object.FindObjectsByType<PlayableVolume>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (volume.enabled)
                    volumes.Add(volume.WorldBounds);
            }

            Bake(data, volumes);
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
            var cells = new List<byte>(1024 * HearingGridData.BrickCells);
            var brickCells = new byte[HearingGridData.BrickCells];
            int layers = data.BakeLayers.value;
            float brickSize = cell * bs;
            int solid = 0;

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

                if (!Physics.CheckBox(brickBounds.center, brickBounds.extents, Quaternion.identity, layers, QueryTriggerInteraction.Ignore))
                {
                    brickMap[linear] = HearingGridData.BrickAir;
                    continue;
                }

                bool anySolid = false;
                for (int z = 0; z < bs; z++)
                for (int y = 0; y < bs; y++)
                for (int x = 0; x < bs; x++)
                {
                    Vector3 cellMin = brickMin + new Vector3(x, y, z) * cell;
                    byte value = BakeCell(data, new Bounds(cellMin + Vector3.one * (cell * 0.5f), Vector3.one * cell), layers);
                    brickCells[x + y * 8 + z * 64] = value;
                    if (value != 0)
                    {
                        anySolid = true;
                        solid++;
                    }
                }

                if (!anySolid)
                {
                    brickMap[linear] = HearingGridData.BrickAir;
                    continue;
                }

                brickMap[linear] = cells.Count / HearingGridData.BrickCells;
                cells.AddRange(brickCells);
            }

            data.SetBaked(origin, brickDims, brickMap, cells.ToArray(), (float)timer.Elapsed.TotalSeconds, solid);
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

        private static byte BakeCell(HearingGridData data, Bounds cellBounds, int layers)
        {
            // Slightly smaller box: a wall that only touches the cell face does not count.
            Vector3 half = cellBounds.extents * 0.999f;
            int count = Physics.OverlapBoxNonAlloc(cellBounds.center, half, Hits, Quaternion.identity, layers, QueryTriggerInteraction.Ignore);
            if (count == 0)
                return 0;

            float loss = 0f;
            for (int i = 0; i < count; i++)
            {
                Collider collider = Hits[i];
                PerceptionMaterial material = PerceptionMaterial.Find(collider);
                if (material != null && material.Dynamic)
                    continue;

                float suppression = material != null && material.Data != null ? material.Data.SoundSuppression : data.DefaultSuppression;
                float perMetre = data.DbPerMetre(suppression);
                if (float.IsPositiveInfinity(perMetre))
                    return HearingGridData.Blocking;

                float thickness = FilledFraction(collider, cellBounds, data.SubSamples) * data.CellSize;
                loss = Mathf.Max(loss, perMetre * thickness);
            }

            if (loss <= 0f)
                return 0;

            int units = Mathf.Max(1, Mathf.RoundToInt(loss / data.DbPerUnit));
            return (byte)Mathf.Min(units, HearingGridData.MaxLoss);
        }

        /// <summary>
        /// Share of the cell the collider fills, as the thickness a sound would cross. Exact for an axis-aligned box; sampled with
        /// sub-boxes otherwise (at least one sub-box, so a very thin wall is never lost).
        /// </summary>
        internal static float FilledFraction(Collider collider, Bounds cellBounds, int subSamples)
        {
            if (collider is BoxCollider && IsAxisAligned(collider.transform.rotation))
            {
                Bounds box = collider.bounds;
                Vector3 min = Vector3.Max(box.min, cellBounds.min);
                Vector3 max = Vector3.Min(box.max, cellBounds.max);
                Vector3 size = Vector3.Max(max - min, Vector3.zero);
                float cellVolume = cellBounds.size.x * cellBounds.size.y * cellBounds.size.z;
                return Mathf.Clamp01(size.x * size.y * size.z / cellVolume);
            }

            int n = Mathf.Max(1, subSamples);
            float sub = cellBounds.size.x / n;
            Vector3 subHalf = Vector3.one * (sub * 0.5f);
            bool canClosest = collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider
                              || (collider is MeshCollider mesh && mesh.convex);
            int layerMask = 1 << collider.gameObject.layer;
            int filled = 0;

            for (int z = 0; z < n; z++)
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                Vector3 center = cellBounds.min + (new Vector3(x, y, z) + Vector3.one * 0.5f) * sub;
                bool inside;
                if (canClosest)
                {
                    Vector3 delta = collider.ClosestPoint(center) - center;
                    inside = Mathf.Abs(delta.x) <= subHalf.x && Mathf.Abs(delta.y) <= subHalf.y && Mathf.Abs(delta.z) <= subHalf.z;
                }
                else
                {
                    inside = Physics.CheckBox(center, subHalf, Quaternion.identity, layerMask, QueryTriggerInteraction.Ignore);
                }

                if (inside)
                    filled++;
            }

            return Mathf.Max(1, filled) / (float)(n * n * n);
        }

        private static bool IsAxisAligned(Quaternion rotation)
        {
            Vector3 e = rotation.eulerAngles;
            return IsRightAngle(e.x) && IsRightAngle(e.y) && IsRightAngle(e.z);
        }

        private static bool IsRightAngle(float degrees)
        {
            float r = Mathf.Repeat(degrees, 90f);
            return r < 0.01f || r > 89.99f;
        }
    }
}
