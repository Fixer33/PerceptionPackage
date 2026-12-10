using System;
using Unity.Collections;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>One reached cell of a noise field.</summary>
    public struct FieldCell
    {
        /// <summary>
        /// Fill key: <c>max(1, path) * 10^(material dB / 20)</c>, the "effective distance". <c>20 log10(Key)</c> is the attenuation;
        /// the fill compares keys so it needs no logarithm per step. float.MaxValue = not reached.
        /// </summary>
        public float Key;

        /// <summary>Length of the sound path from the source, metres.</summary>
        public float PathLength;

        /// <summary>dB lost to materials on the path.</summary>
        public float MaterialLoss;

        /// <summary>
        /// Linear index of the previous cell on the path (toward the source); -1 at the source, <see cref="FromOutdoors"/> where the sound
        /// came in from the open air (a straight line from the source or from where it left a volume).
        /// </summary>
        public int Parent;

        public const int FromOutdoors = -2;

        public bool Reached => Key < float.MaxValue;

        /// <summary>dB lost between the source and this cell (distance + materials).</summary>
        public float Attenuation => Reached ? 20f * math.log10(Key) : float.MaxValue;

        public static FieldCell Unreached => new() { Key = float.MaxValue, PathLength = float.MaxValue, MaterialLoss = 0f, Parent = -1 };
    }

    /// <summary>
    /// The sparse field of one noise event: only the bricks the fill reached hold cells. A flat table (one int per grid brick, a few KB)
    /// maps a brick to its slot, so lookups in the fill are plain array reads. Native memory, dispose when the event ends.
    /// </summary>
    public struct NoiseField : IDisposable
    {
        /// <summary>Slot of each grid brick in <see cref="Cells"/>, -1 = not reached.</summary>
        public NativeArray<int> BrickSlots;

        /// <summary>Grid bricks that have a slot (to reset <see cref="BrickSlots"/> quickly).</summary>
        public NativeList<int> UsedBricks;

        public NativeList<FieldCell> Cells;

        public bool IsCreated => BrickSlots.IsCreated;
        public int BrickCount => UsedBricks.IsCreated ? UsedBricks.Length : 0;

        public NoiseField(int gridBricks, int initialBricks, Allocator allocator)
        {
            BrickSlots = new NativeArray<int>(math.max(1, gridBricks), allocator, NativeArrayOptions.UninitializedMemory);
            for (int i = 0; i < BrickSlots.Length; i++)
                BrickSlots[i] = -1;
            UsedBricks = new NativeList<int>(initialBricks, allocator);
            Cells = new NativeList<FieldCell>(initialBricks * HearingGridData.BrickCells, allocator);
        }

        public void Clear()
        {
            for (int i = 0; i < UsedBricks.Length; i++)
                BrickSlots[UsedBricks[i]] = -1;
            UsedBricks.Clear();
            Cells.Clear();
        }

        public bool TryGet(in HearingGridView grid, int3 cell, out FieldCell value)
        {
            value = FieldCell.Unreached;
            if (!grid.InBounds(cell))
                return false;

            int slot = BrickSlots[grid.BrickLinear(cell)];
            if (slot < 0)
                return false;

            value = Cells[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)];
            return value.Reached;
        }

        public void Dispose()
        {
            if (BrickSlots.IsCreated)
                BrickSlots.Dispose();
            if (UsedBricks.IsCreated)
                UsedBricks.Dispose();
            if (Cells.IsCreated)
                Cells.Dispose();
        }
    }
}
