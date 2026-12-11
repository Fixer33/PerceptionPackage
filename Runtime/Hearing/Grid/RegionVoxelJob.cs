using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// The voxels of a dynamic obstacle region (design 6.7), built on a worker: clears the region, copies the cached static voxels of the
    /// cells that have some, then rasterizes the captured obstacle shapes (<see cref="VoxelShape"/>: box, sphere, capsule) with the
    /// voxelizer's own rule (<see cref="VoxelShape.Coverage"/>, max on overlap). Reads the static cache and the captured shapes only; writes
    /// only its own arrays, so it needs no other job to finish first. The result equals what the main-thread voxelizer gives for the same
    /// colliders, byte for byte.
    /// </summary>
    [BurstCompile(FloatPrecision.High, FloatMode.Strict, CompileSynchronously = true)]
    internal struct RegionVoxelJob : IJob
    {
        public const int Air = -1;
        private const float BlockingFraction = 0.01f;

        /// <summary>Per cell of the region (x fastest): block index in the cache, or <see cref="Air"/>.</summary>
        [ReadOnly] public NativeArray<int> Blocks;

        [ReadOnly] public NativeArray<float> CacheLoss;
        [ReadOnly] public NativeArray<float> CacheFraction;
        [ReadOnly] public NativeArray<VoxelShape> Shapes;

        public int3 CellCount;
        public int3 RegionSize;
        public int3 RegionMin;
        public int Subdivisions;
        public Vector3 Origin;
        public float VoxelSize;
        public int SubSamples;

        public NativeArray<float> Loss;
        public NativeArray<float> Fraction;

        public void Execute()
        {
            for (int i = 0; i < Loss.Length; i++)
            {
                Loss[i] = 0f;
                Fraction[i] = 0f;
            }

            CopyStatic();
            for (int i = 0; i < Shapes.Length; i++)
                Rasterize(Shapes[i]);
        }

        private void CopyStatic()
        {
            int n = Subdivisions;
            int per = n * n * n;
            for (int i = 0; i < Blocks.Length; i++)
            {
                int block = Blocks[i];
                if (block == Air)
                    continue;

                int3 o = new int3(i % CellCount.x, i / CellCount.x % CellCount.y, i / (CellCount.x * CellCount.y)) * n;
                int from = block * per;
                for (int v = 0; v < per; v++)
                {
                    int z = v / (n * n);
                    int rest = v - z * n * n;
                    int y = rest / n;
                    int3 p = o + new int3(rest - y * n, y, z);
                    int index = p.x + RegionSize.x * (p.y + RegionSize.y * p.z);
                    Loss[index] = CacheLoss[from + v];
                    Fraction[index] = CacheFraction[from + v];
                }
            }
        }

        /// <summary>The voxelizer's loop for box, sphere and capsule colliders (<see cref="GeometryVoxelizer"/>, without materials).</summary>
        private void Rasterize(in VoxelShape shape)
        {
            Vector3Int regionMin = new Vector3Int(RegionMin.x, RegionMin.y, RegionMin.z);
            Vector3Int lo = Vector3Int.FloorToInt((shape.BoundsMin - Origin) / VoxelSize) - regionMin;
            Vector3Int hi = Vector3Int.CeilToInt((shape.BoundsMax - Origin) / VoxelSize) - regionMin;
            lo = Vector3Int.Max(lo, Vector3Int.zero);
            hi = Vector3Int.Min(hi, new Vector3Int(RegionSize.x, RegionSize.y, RegionSize.z));
            if (lo.x >= hi.x || lo.y >= hi.y || lo.z >= hi.z)
                return;

            float voxelVolume = VoxelSize * VoxelSize * VoxelSize;
            float perVoxel = shape.PerVoxel;
            bool blocking = float.IsPositiveInfinity(perVoxel);

            for (int z = lo.z; z < hi.z; z++)
            for (int y = lo.y; y < hi.y; y++)
            for (int x = lo.x; x < hi.x; x++)
            {
                Vector3 voxelMin = Origin + (Vector3)(regionMin + new Vector3Int(x, y, z)) * VoxelSize;
                float fraction = shape.Coverage(voxelMin, VoxelSize, voxelVolume, SubSamples);
                if (fraction <= 0f)
                    continue;

                if (blocking && fraction < BlockingFraction)
                    continue;

                int index = x + RegionSize.x * (y + RegionSize.y * z);
                float loss = blocking ? float.PositiveInfinity : perVoxel * fraction;
                if (fraction > Fraction[index])
                    Fraction[index] = fraction;
                if (loss > Loss[index])
                    Loss[index] = loss;
            }
        }
    }
}
