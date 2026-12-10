using Unity.Burst;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Burst sampling of every finished noise for one ear, called directly from <see cref="HearingWorld.Sample"/>. Event data is read
    /// through raw pointers to the (finished, no longer written) native containers of each event, so there are no per-access safety
    /// checks and no per-event managed work. The perceived position walk stays in managed code (once per listener and event).
    /// </summary>
    [BurstCompile]
    internal static unsafe class NoiseSampler
    {
        public struct EventView
        {
            public float3 Position;
            public float SourceDb;
            public float MaxPath;
            public int Outdoor;
            public int3 ReachedMin;
            public int3 ReachedMax;
            public int* BrickSlots;
            public FieldCell* Cells;
            public NoiseExit* Exits;
            public int ExitCount;

            /// <summary>Index in the world's event list.</summary>
            public int ListIndex;
        }

        public struct Query
        {
            public float3 Ear;
            public int3 EarCell;
            public int EarOutdoors;
            public float Threshold;
            public int3 CellDims;
            public int3 BrickDims;
            public float3 Origin;
            public float CellSize;
        }

        public struct Hit
        {
            public int View;
            public float Attenuation;
            public float Path;
            public float Material;

            /// <summary>Outdoor ears only: where it is heard from (an exit, or the source), and whether the source is in plain line.</summary>
            public float3 Perceived;

            public int Plain;
        }

        /// <summary>Writes the noises heard above the threshold into <paramref name="hits"/> (room for <paramref name="count"/>); returns how many.</summary>
        [BurstCompile]
        public static int Sample(EventView* events, int count, Query* query, Hit* hits)
        {
            Query q = *query;
            int3 earBrick = q.EarCell >> 3;
            bool inGrid = math.all(q.EarCell >= 0) && math.all(q.EarCell < q.CellDims);
            int brickLinear = earBrick.x + earBrick.y * q.BrickDims.x + earBrick.z * q.BrickDims.x * q.BrickDims.y;
            int local = (q.EarCell.x & 7) + ((q.EarCell.y & 7) << 3) + ((q.EarCell.z & 7) << 6);
            float3 earCells = (q.Ear - q.Origin) / q.CellSize;
            int found = 0;

            for (int i = 0; i < count; i++)
            {
                EventView e = events[i];
                float budget = e.SourceDb - q.Threshold;
                if (budget <= 0f)
                    continue;

                // No path is shorter than the straight line and walls only add loss.
                float reach = math.min(e.MaxPath, math.pow(10f, budget / 20f));
                float straight = math.length(q.Ear - e.Position);
                if (reach > 1f && straight > reach)
                    continue;

                Hit hit = default;
                hit.View = i;
                if (q.EarOutdoors != 0)
                {
                    if (e.Outdoor != 0)
                    {
                        if (straight > e.MaxPath)
                            continue;
                        hit.Attenuation = 20f * math.log10(math.max(1f, straight));
                        hit.Path = straight;
                        hit.Perceived = e.Position;
                        hit.Plain = 1;
                    }
                    else
                    {
                        // The best exit that faces the ear.
                        float best = float.MaxValue;
                        int bestIndex = -1;
                        float bestDistance = 0f;
                        for (int x = 0; x < e.ExitCount; x++)
                        {
                            NoiseExit exit = e.Exits[x];
                            float3 v = earCells - exit.Point;
                            if (math.dot(exit.Normal, v) <= 0f)
                                continue;
                            float distance = math.length(v) * q.CellSize;
                            if (exit.Path + distance > e.MaxPath)
                                continue;
                            float key = math.max(1f, exit.Path + distance) * exit.Factor;
                            if (key < best)
                            {
                                best = key;
                                bestIndex = x;
                                bestDistance = distance;
                            }
                        }

                        if (bestIndex < 0)
                            continue;
                        NoiseExit chosen = e.Exits[bestIndex];
                        hit.Attenuation = 20f * math.log10(best);
                        hit.Path = chosen.Path + bestDistance;
                        hit.Material = chosen.MaterialLoss;
                        hit.Perceived = q.Origin + chosen.Point * q.CellSize;
                        hit.Plain = 0;
                    }
                }
                else
                {
                    if (!inGrid || math.any(earBrick < e.ReachedMin) || math.any(earBrick > e.ReachedMax))
                        continue;
                    int slot = e.BrickSlots[brickLinear];
                    if (slot < 0)
                        continue;
                    FieldCell cell = e.Cells[slot * HearingGridData.BrickCells + local];
                    if (!cell.Reached)
                        continue;
                    hit.Attenuation = 20f * math.log10(cell.Key);
                    hit.Path = cell.PathLength;
                    hit.Material = cell.MaterialLoss;
                }

                if (e.SourceDb - hit.Attenuation <= q.Threshold)
                    continue;
                hits[found++] = hit;
            }

            return found;
        }

        /// <summary>
        /// Perceived position (Burst): walks the sound path back from the ear and returns the farthest cell the ear has a clear line to
        /// (an opening); 1 when that is the source itself (in plain line), with <paramref name="position"/> left for the caller to set.
        /// </summary>
        [BurstCompile]
        public static int Perceive(HearingGridView* grid, NoiseField* field, int3* earCell, int openUnits, float3* position)
        {
            int3 ear = *earCell;
            *position = grid->CellCenter(ear);
            if (!field->TryGet(*grid, ear, out FieldCell cell))
                return -1;

            int3 best = ear;
            int misses = 0;
            int parent = cell.Parent;
            for (int step = 0; step < 4096 && parent >= 0; step++)
            {
                int3 candidate = grid->CellFromLinear(parent);
                if (grid->IsOpenLine(ear, candidate, openUnits))
                {
                    best = candidate;
                    misses = 0;
                }
                else if (++misses > 3)
                {
                    break;
                }

                if (!field->TryGet(*grid, candidate, out FieldCell next))
                    break;
                if (next.Parent == FieldCell.FromOutdoors)
                    break; // came in from the open air here: the opening is what the ear hears
                if (next.Parent < 0)
                {
                    // Reached the source cell.
                    if (misses == 0 && math.all(best == candidate))
                        return 1;
                    break;
                }

                parent = next.Parent;
            }

            *position = grid->CellCenter(best);
            return 0;
        }
    }
}
