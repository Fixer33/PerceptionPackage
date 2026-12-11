using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Turns the geometry voxels of a box of cells (one brick in the bake, any box for dynamic obstacles at runtime; plus the voxels of the
    /// next cells on its + sides) into sound-cell data. The bytes of a cell depend only on its own voxels and those of its + neighbours,
    /// so any box gives the same bytes for the same voxels.
    /// <para>
    /// Each cell gets an anchor: the centre of its largest pocket of open air (the cell centre when it has no air). Sound "sits" at the
    /// anchor, so a cell split by a floor or a wall belongs to the side with more air. The loss of the face between cell A and its +
    /// neighbour B is measured on n x n paths, one per face point: sideways from A's anchor to the point's column, along the axis from A's
    /// anchor depth to B's anchor depth, then sideways to B's anchor. The paths' transmitted power is averaged and turned back into dB.
    /// A barrier is paid once wherever it sits in the cells; a 0.6 m vent in a 1 m face lets about 36% through (4.4 dB); a roof running
    /// through a cell row does not leak sideways.
    /// </para>
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct FaceBakeJob : IJob
    {
        /// <summary>Voxel loss in dB per voxel length (+infinity = soundproof), region-local, x fastest.</summary>
        [ReadOnly] public NativeArray<float> Loss;

        [ReadOnly] public NativeArray<float> Fraction;

        /// <summary>Region size in voxels; the region starts at the first cell's minimum corner and covers at least <see cref="CellCount"/> + 1 cells per axis.</summary>
        public int3 RegionSize;

        /// <summary>Cells measured per axis; zero = one brick (8 x 8 x 8).</summary>
        public int3 CellCount;

        /// <summary>Voxels per cell edge.</summary>
        public int Subdivisions;

        public float DbPerUnit;

        /// <summary>Output: <see cref="CellCount"/> cells (x fastest) x <see cref="HearingGridData.CellStride"/> bytes.</summary>
        public NativeArray<byte> Cells;

        /// <summary>[0] faces with any loss, [1] 1 when every byte is 0 (the brick is air).</summary>
        public NativeArray<int> Stats;

        private int3 _anchorDims;

        public void Execute()
        {
            int n = Subdivisions;
            int cellVoxels = n * n * n;
            int3 cells = math.all(CellCount == 0) ? new int3(HearingGridData.BrickSize) : CellCount;
            _anchorDims = cells + 1;
            var anchors = new NativeArray<float3>(_anchorDims.x * _anchorDims.y * _anchorDims.z, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var hasAir = new NativeArray<bool>(anchors.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var solid = new NativeArray<int>(anchors.Length, Allocator.Temp);
            var labels = new NativeArray<int>(cellVoxels, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var stack = new NativeArray<int>(cellVoxels, Allocator.Temp, NativeArrayOptions.UninitializedMemory);

            // Voxels with any loss per cell: pure-air cells skip the pocket search and the face paths.
            int3 edge = _anchorDims * n;
            for (int z = 0; z < edge.z; z++)
            for (int y = 0; y < edge.y; y++)
            for (int x = 0; x < edge.x; x++)
            {
                if (Loss[Index(new int3(x, y, z))] != 0f)
                    solid[AnchorIndex(new int3(x, y, z) / n)]++;
            }

            for (int cz = 0; cz < _anchorDims.z; cz++)
            for (int cy = 0; cy < _anchorDims.y; cy++)
            for (int cx = 0; cx < _anchorDims.x; cx++)
            {
                var c = new int3(cx, cy, cz);
                int index = AnchorIndex(c);
                int count = solid[index];
                hasAir[index] = count < cellVoxels;
                anchors[index] = count == 0 || count == cellVoxels ? (float3)(c * n) + n * 0.5f : FindAnchor(c, labels, stack);
            }

            int closed = 0;
            bool anyByte = false;
            float paths = n * n;

            for (int cz = 0; cz < cells.z; cz++)
            for (int cy = 0; cy < cells.y; cy++)
            for (int cx = 0; cx < cells.x; cx++)
            {
                int3 cell = new int3(cx, cy, cz);
                int cellIndex = (cx + cy * cells.x + cz * cells.x * cells.y) * HearingGridData.CellStride;
                int aIndex = AnchorIndex(cell);
                float3 a = anchors[aIndex];
                bool aAir = hasAir[aIndex];

                for (int axis = 0; axis < 3; axis++)
                {
                    int u = (axis + 1) % 3;
                    int v = (axis + 2) % 3;
                    int3 next = cell;
                    next[axis] += 1;
                    int bIndex = AnchorIndex(next);
                    float3 b = anchors[bIndex];
                    bool bAir = hasAir[bIndex];
                    if (solid[aIndex] == 0 && solid[bIndex] == 0)
                    {
                        Cells[cellIndex + axis] = 0; // every path stays in open air
                        continue;
                    }

                    float transmitted = 0f;
                    for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        // The path's column: face point (i, j), running from A's anchor depth to B's anchor depth.
                        float3 columnA = a;
                        columnA[u] = cell[u] * n + i + 0.5f;
                        columnA[v] = cell[v] * n + j + 0.5f;
                        float3 columnB = columnA;
                        columnB[axis] = b[axis];

                        // A cell without air has its anchor in the material: no sideways path there (it would pay the wall twice).
                        float loss = aAir ? SegmentLoss(a, columnA) : 0f;
                        if (!float.IsPositiveInfinity(loss))
                            loss += ColumnLoss(columnA, axis, a[axis], b[axis]);
                        if (!float.IsPositiveInfinity(loss) && bAir)
                            loss += SegmentLoss(columnB, b);
                        if (!float.IsPositiveInfinity(loss))
                            transmitted += math.pow(10f, -loss / 10f);
                    }

                    byte face;
                    if (transmitted <= 0f)
                    {
                        face = HearingGridData.Blocking;
                    }
                    else
                    {
                        float db = -10f * math.log10(transmitted / paths);
                        int units = (int)math.round(db / DbPerUnit);
                        face = (byte)math.clamp(units, 0, HearingGridData.MaxLoss);
                    }

                    Cells[cellIndex + axis] = face;
                    if (face != 0)
                    {
                        closed++;
                        anyByte = true;
                    }
                }

                // Fill: mean filled share of the cell's own voxels.
                float sum = 0f;
                if (solid[aIndex] > 0)
                {
                    for (int z = 0; z < n; z++)
                    for (int y = 0; y < n; y++)
                    for (int x = 0; x < n; x++)
                        sum += Fraction[Index(cell * n + new int3(x, y, z))];
                }

                byte fill = (byte)math.clamp((int)math.round(sum / (n * n * n) * 254f), 0, 254); // 255 = outside
                Cells[cellIndex + HearingGridData.FillByte] = fill;
                anyByte |= fill != 0;
            }

            anchors.Dispose();
            hasAir.Dispose();
            solid.Dispose();
            labels.Dispose();
            stack.Dispose();
            Stats[0] = closed;
            Stats[1] = anyByte ? 0 : 1;
        }

        /// <summary>
        /// Centre of the cell's largest 6-connected pocket of open voxels (loss 0), snapped to a voxel of that pocket when the centroid
        /// falls outside it (an L-shaped room). The cell centre when the cell has no open voxel. Voxel coordinates (voxel centres at +0.5).
        /// </summary>
        private float3 FindAnchor(int3 cell, NativeArray<int> labels, NativeArray<int> stack)
        {
            int n = Subdivisions;
            int count = n * n * n;
            int3 origin = cell * n;
            for (int i = 0; i < count; i++)
                labels[i] = 0;

            int bestLabel = 0;
            int bestSize = 0;
            float3 bestSum = float3.zero;
            int label = 0;

            for (int start = 0; start < count; start++)
            {
                if (labels[start] != 0)
                    continue;
                if (Loss[Index(origin + Local(start, n))] != 0f)
                {
                    labels[start] = -1;
                    continue;
                }

                label++;
                int size = 0;
                float3 sum = float3.zero;
                int top = 0;
                stack[top++] = start;
                labels[start] = label;
                while (top > 0)
                {
                    int current = stack[--top];
                    int3 p = Local(current, n);
                    size++;
                    sum += (float3)p + 0.5f;

                    for (int k = 0; k < 6; k++)
                    {
                        int3 q = p;
                        q[k >> 1] += (k & 1) == 0 ? -1 : 1;
                        if (math.any(q < 0) || math.any(q >= n))
                            continue;
                        int qi = q.x + n * (q.y + n * q.z);
                        if (labels[qi] != 0)
                            continue;
                        if (Loss[Index(origin + q)] != 0f)
                        {
                            labels[qi] = -1;
                            continue;
                        }

                        labels[qi] = label;
                        stack[top++] = qi;
                    }
                }

                if (size > bestSize)
                {
                    bestSize = size;
                    bestSum = sum;
                    bestLabel = label;
                }
            }

            if (bestSize == 0)
                return (float3)origin + n * 0.5f;

            float3 centroid = bestSum / bestSize;
            int3 centroidVoxel = math.clamp((int3)math.floor(centroid), 0, n - 1);
            if (labels[centroidVoxel.x + n * (centroidVoxel.y + n * centroidVoxel.z)] == bestLabel)
                return (float3)origin + centroid;

            // Snap to the pocket's voxel nearest the centroid.
            float best = float.MaxValue;
            float3 snapped = centroid;
            for (int i = 0; i < count; i++)
            {
                if (labels[i] != bestLabel)
                    continue;
                float3 p = (float3)Local(i, n) + 0.5f;
                float d = math.lengthsq(p - centroid);
                if (d < best)
                {
                    best = d;
                    snapped = p;
                }
            }

            return (float3)origin + snapped;
        }

        /// <summary>Exact loss along the axis line from <paramref name="from"/> to <paramref name="to"/> (voxel coordinates) at the column's other two coordinates.</summary>
        private float ColumnLoss(float3 column, int axis, float from, float to)
        {
            int3 voxel = (int3)math.floor(column);
            int first = (int)math.floor(from);
            int last = (int)math.ceil(to) - 1;
            float loss = 0f;
            for (int k = first; k <= last; k++)
            {
                voxel[axis] = k;
                float value = Loss[Index(Clamp(voxel))];
                if (value <= 0f)
                    continue;

                float weight = math.min(k + 1f, to) - math.max(k, from);
                if (weight <= 0f)
                    continue;
                if (float.IsPositiveInfinity(value))
                    return float.PositiveInfinity;
                loss += value * weight;
            }

            return loss;
        }

        /// <summary>Loss along a straight segment (voxel coordinates), sampled every half voxel.</summary>
        private float SegmentLoss(float3 from, float3 to)
        {
            float length = math.length(to - from);
            if (length < 1e-4f)
                return 0f;

            int steps = (int)math.ceil(length * 2f);
            float step = length / steps;
            float loss = 0f;
            for (int s = 0; s < steps; s++)
            {
                float3 p = math.lerp(from, to, (s + 0.5f) / steps);
                float value = Loss[Index(Clamp((int3)math.floor(p)))];
                if (value <= 0f)
                    continue;
                if (float.IsPositiveInfinity(value))
                    return float.PositiveInfinity;
                loss += value * step;
            }

            return loss;
        }

        private int3 Clamp(int3 voxel) => math.clamp(voxel, 0, RegionSize - 1);

        private static int3 Local(int index, int n)
        {
            int z = index / (n * n);
            int rest = index - z * n * n;
            int y = rest / n;
            return new int3(rest - y * n, y, z);
        }

        private int AnchorIndex(int3 cell) => cell.x + _anchorDims.x * (cell.y + _anchorDims.y * cell.z);

        private int Index(int3 voxel) => voxel.x + RegionSize.x * (voxel.y + RegionSize.y * voxel.z);
    }
}
