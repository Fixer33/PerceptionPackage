using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Turns the colliders inside a box of geometry voxels into per-voxel sound data: how full each voxel is and the loss (dB) to cross
    /// it. Voxels are aligned to the grid origin, so the bake and the editor view see the same voxels. Box, sphere and capsule colliders
    /// are measured with plain maths (axis-aligned boxes exactly); convex meshes with <see cref="Collider.ClosestPoint"/>; other meshes
    /// and terrains with an overlap query per voxel (a mesh is a surface, so only the voxels its surface passes through count).
    /// Dynamic perception materials are skipped. Reuse one instance: its buffers grow and stay.
    /// </summary>
    public sealed class GeometryVoxelizer : IDisposable
    {
        private const float BlockingFraction = 0.01f;

        private Collider[] _hits = new Collider[256];

        /// <summary>Loss in dB to cross one voxel (dB per metre x voxel size x filled share); +infinity for a soundproof voxel.</summary>
        public NativeArray<float> Loss;

        /// <summary>Filled share of each voxel, 0-1.</summary>
        public NativeArray<float> Fraction;

        /// <summary>Optional (see <see cref="Rasterize"/>): 1 + index in <see cref="Palette"/> of the material with the most loss; 0 = air.</summary>
        public ushort[] Material = Array.Empty<ushort>();

        /// <summary>Materials met so far; null entry = colliders without a PerceptionMaterial (default suppression).</summary>
        public readonly List<PerceptionMaterialData> Palette = new();

        public Vector3Int RegionMin { get; private set; }
        public Vector3Int RegionSize { get; private set; }
        public int VoxelCount => RegionSize.x * RegionSize.y * RegionSize.z;
        public int CollidersLastRun { get; private set; }

        public int Index(int x, int y, int z) => x + RegionSize.x * (y + RegionSize.y * z);

        /// <summary>
        /// Rasterizes the voxels <paramref name="regionMin"/> .. <paramref name="regionMin"/> + <paramref name="regionSize"/> (indices on the
        /// geometry grid, with <paramref name="settings"/>, measured from <paramref name="origin"/>). Returns false when no collider touches the region
        /// (all air; the buffers are cleared anyway).
        /// </summary>
        public bool Rasterize(in HearingGridData.BakeSettings settings, Vector3 origin, float voxelSize, Vector3Int regionMin, Vector3Int regionSize, bool materials)
        {
            RegionMin = regionMin;
            RegionSize = regionSize;
            int count = VoxelCount;
            EnsureCapacity(count, materials);
            new ClearJob { A = Loss, B = Fraction, Count = count }.Run();
            if (materials)
                Array.Clear(Material, 0, count);

            Vector3 min = origin + (Vector3)regionMin * voxelSize;
            Vector3 size = (Vector3)regionSize * voxelSize;
            int hitCount = Overlap(min + size * 0.5f, size * 0.5f, settings.Layers);
            CollidersLastRun = 0;

            for (int i = 0; i < hitCount; i++)
            {
                Collider collider = _hits[i];
                if (!collider.enabled)
                    continue;

                PerceptionMaterial perception = PerceptionMaterial.Find(collider);
                if (perception != null && perception.Dynamic)
                    continue;

                PerceptionMaterialData materialData = perception != null ? perception.Data : null;
                float suppression = materialData != null ? materialData.SoundSuppression : settings.DefaultSuppression;
                float perVoxel = settings.DbPerMetre(suppression) * voxelSize;
                ushort materialId = materials ? PaletteIndex(materialData) : (ushort)0;

                CollidersLastRun++;
                RasterizeCollider(collider, origin, voxelSize, perVoxel, materialId, settings.SubSamples, materials);
            }

            return CollidersLastRun > 0;
        }

        /// <summary>Sets the region and clears it (all air), without rasterizing anything: callers fill it (cached voxels, <see cref="RasterizeColliders"/>).</summary>
        public void Prepare(Vector3Int regionMin, Vector3Int regionSize)
        {
            RegionMin = regionMin;
            RegionSize = regionSize;
            int count = VoxelCount;
            EnsureCapacity(count, false);
            new ClearJob { A = Loss, B = Fraction, Count = count }.Run();
            CollidersLastRun = 0;
        }

        /// <summary>
        /// Overlays the given colliders on the current region (set by <see cref="Rasterize"/> or <see cref="Prepare"/>) without clearing it:
        /// any layer, dynamic materials included (runtime obstacles, design 6.7). Voxel writes take the max, so the order of passes does
        /// not matter and the result equals a bake with these colliders static. Returns how many colliders touched the region.
        /// </summary>
        public int RasterizeColliders(in HearingGridData.BakeSettings settings, Vector3 origin, float voxelSize, IReadOnlyList<Collider> colliders)
        {
            int touched = 0;
            for (int i = 0; i < colliders.Count; i++)
            {
                Collider collider = colliders[i];
                if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy)
                    continue;

                PerceptionMaterial perception = PerceptionMaterial.Find(collider);
                PerceptionMaterialData materialData = perception != null ? perception.Data : null;
                float suppression = materialData != null ? materialData.SoundSuppression : settings.DefaultSuppression;
                float perVoxel = settings.DbPerMetre(suppression) * voxelSize;
                touched++;
                RasterizeCollider(collider, origin, voxelSize, perVoxel, 0, settings.SubSamples, false);
            }

            CollidersLastRun += touched;
            return touched;
        }

        private void RasterizeCollider(Collider collider, Vector3 origin, float voxelSize, float perVoxel, ushort materialId, int subSamples, bool materials)
        {
            Bounds bounds = collider.bounds;
            Vector3Int lo = Vector3Int.FloorToInt((bounds.min - origin) / voxelSize) - RegionMin;
            Vector3Int hi = Vector3Int.CeilToInt((bounds.max - origin) / voxelSize) - RegionMin;
            lo = Vector3Int.Max(lo, Vector3Int.zero);
            hi = Vector3Int.Min(hi, RegionSize);
            if (lo.x >= hi.x || lo.y >= hi.y || lo.z >= hi.z)
                return;

            float voxelVolume = voxelSize * voxelSize * voxelSize;
            bool blocking = float.IsPositiveInfinity(perVoxel);

            bool analytic = VoxelShape.TryFrom(collider, bounds, out VoxelShape shape);
            if (!analytic && (collider is MeshCollider { convex: false } || collider is TerrainCollider))
            {
                RasterizeMesh(collider, origin, voxelSize, perVoxel, materialId, lo, hi, materials);
                return;
            }

            if (!analytic && !SupportsClosestPoint(collider))
            {
                // ClosestPoint would log an error per sample point (millions in a bake or a runtime obstacle stamp): skip it, warn once.
                if (_unsupportedWarned.Add(collider.GetInstanceID()))
                    Debug.LogWarning($"[Perception] {collider.GetType().Name} on '{collider.name}' cannot be voxelized; it is skipped (no sound loss).", collider);
                return;
            }

            for (int z = lo.z; z < hi.z; z++)
            for (int y = lo.y; y < hi.y; y++)
            for (int x = lo.x; x < hi.x; x++)
            {
                Vector3 voxelMin = origin + (Vector3)(RegionMin + new Vector3Int(x, y, z)) * voxelSize;
                float fraction = analytic
                    ? shape.Coverage(voxelMin, voxelSize, voxelVolume, subSamples)
                    : SampleConvex(collider, voxelMin, voxelSize, subSamples);

                if (fraction <= 0f)
                    continue;

                Write(Index(x, y, z), fraction, blocking ? float.PositiveInfinity : perVoxel * fraction, blocking, materialId, materials);
            }
        }

        /// <summary>
        /// Non-convex mesh: a voxel counts as full when the mesh surface passes through it (a mesh is a surface, so the inside of a thick
        /// mesh wall stays empty; its two surface layers still give it a large loss). Blocks of 4^3 voxels are tested first. Uses an overlap
        /// query on the collider's layer (two-sided); ComputePenetration ignores triangles whose back faces the probe.
        /// </summary>
        private void RasterizeMesh(Collider collider, Vector3 origin, float voxelSize, float perVoxel, ushort materialId, Vector3Int lo, Vector3Int hi, bool materials)
        {
            const int block = 4;
            bool blocking = float.IsPositiveInfinity(perVoxel);
            int layer = 1 << collider.gameObject.layer;

            for (int bz = lo.z; bz < hi.z; bz += block)
            for (int by = lo.y; by < hi.y; by += block)
            for (int bx = lo.x; bx < hi.x; bx += block)
            {
                Vector3Int b0 = new(bx, by, bz);
                Vector3Int b1 = Vector3Int.Min(b0 + Vector3Int.one * block, hi);
                Vector3 blockMin = origin + (Vector3)(RegionMin + b0) * voxelSize;
                Vector3 blockHalf = (Vector3)(b1 - b0) * (voxelSize * 0.5f);
                if (!Touches(collider, blockMin + blockHalf, blockHalf, layer))
                    continue;

                Vector3 half = Vector3.one * (voxelSize * 0.5f);
                for (int z = b0.z; z < b1.z; z++)
                for (int y = b0.y; y < b1.y; y++)
                for (int x = b0.x; x < b1.x; x++)
                {
                    Vector3 center = origin + ((Vector3)(RegionMin + new Vector3Int(x, y, z)) + Vector3.one * 0.5f) * voxelSize;
                    if (Touches(collider, center, half, layer))
                        Write(Index(x, y, z), 1f, perVoxel, blocking, materialId, materials);
                }
            }
        }

        private Collider[] _meshHits = new Collider[32];

        private bool Touches(Collider collider, Vector3 center, Vector3 half, int layer)
        {
            int count;
            while (true)
            {
                count = Physics.OverlapBoxNonAlloc(center, half * 0.999f, _meshHits, Quaternion.identity, layer, QueryTriggerInteraction.Ignore);
                if (count < _meshHits.Length)
                    break;
                _meshHits = new Collider[_meshHits.Length * 2];
            }

            for (int i = 0; i < count; i++)
            {
                if (_meshHits[i] == collider)
                    return true;
            }

            return false;
        }

        private void Write(int index, float fraction, float loss, bool blocking, ushort materialId, bool materials)
        {
            if (blocking && fraction < BlockingFraction)
                return;

            if (fraction > Fraction[index])
                Fraction[index] = fraction;
            if (loss > Loss[index])
            {
                Loss[index] = loss;
                if (materials)
                    Material[index] = materialId;
            }
            else if (materials && Material[index] == 0)
            {
                Material[index] = materialId;
            }
        }

        private readonly HashSet<int> _unsupportedWarned = new();

        /// <summary>Colliders <see cref="Collider.ClosestPoint"/> accepts: box, sphere, capsule and convex mesh.</summary>
        private static bool SupportsClosestPoint(Collider collider) =>
            collider is BoxCollider or SphereCollider or CapsuleCollider or MeshCollider { convex: true };

        /// <summary>Convex mesh (and any other collider <see cref="SupportsClosestPoint"/> accepts): points inside it, by <see cref="Collider.ClosestPoint"/>.</summary>
        private static float SampleConvex(Collider collider, Vector3 voxelMin, float voxelSize, int n)
        {
            float step = voxelSize / n;
            int inside = 0;
            for (int z = 0; z < n; z++)
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                Vector3 p = voxelMin + new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * step;
                if ((collider.ClosestPoint(p) - p).sqrMagnitude < 1e-8f)
                    inside++;
            }

            return inside / (float)(n * n * n);
        }

        private ushort PaletteIndex(PerceptionMaterialData material)
        {
            int index = Palette.IndexOf(material);
            if (index < 0)
            {
                Palette.Add(material);
                index = Palette.Count - 1;
            }

            return (ushort)(index + 1);
        }

        private int Overlap(Vector3 center, Vector3 extents, int layers)
        {
            while (true)
            {
                int count = Physics.OverlapBoxNonAlloc(center, extents, _hits, Quaternion.identity, layers, QueryTriggerInteraction.Ignore);
                if (count < _hits.Length)
                    return count;
                _hits = new Collider[_hits.Length * 2];
            }
        }

        private void EnsureCapacity(int count, bool materials)
        {
            if (!Loss.IsCreated || Loss.Length < count)
            {
                DisposeNative();
                int capacity = Mathf.Max(count, 1024);
                Loss = new NativeArray<float>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                Fraction = new NativeArray<float>(capacity, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
            }

            if (materials && Material.Length < count)
                Material = new ushort[Mathf.Max(count, 1024)];
        }

        private void DisposeNative()
        {
            if (Loss.IsCreated)
                Loss.Dispose();
            if (Fraction.IsCreated)
                Fraction.Dispose();
        }

        public void Dispose()
        {
            DisposeNative();
        }

        [BurstCompile]
        private struct ClearJob : IJob
        {
            public NativeArray<float> A;
            public NativeArray<float> B;
            public int Count;

            public void Execute()
            {
                for (int i = 0; i < Count; i++)
                {
                    A[i] = 0f;
                    B[i] = 0f;
                }
            }
        }
    }
}
