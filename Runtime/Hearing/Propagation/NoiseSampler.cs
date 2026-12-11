using Unity.Burst;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Burst sampling of every finished noise for one ear, called directly from <see cref="HearingWorld.Sample"/>. Event data is read
    /// through raw pointers to the (finished, no longer written) native containers of each event, so there are no per-access safety
    /// checks and no per-event managed work. Handles the wave (arrival time, envelope), faction filter and masking (6.6).
    /// </summary>
    [BurstCompile]
    internal static unsafe class NoiseSampler
    {
        public struct EventView
        {
            /// <summary>Where the field was filled from (straight-line rejects and outdoor sources measure from here).</summary>
            public float3 Position;

            /// <summary>Live level at 1 m, dB (a continuous noise changes it; patched in place).</summary>
            public float Level;

            public float MaxPath;
            public int Outdoor;
            public int3 ReachedMin;
            public int3 ReachedMax;
            /// <summary>1 when the event has a finished field of its own (0: still filling, or none because listener fields cover it).</summary>
            public int HasField;

            public int* BrickSlots;
            public FieldCell* Cells;
            public NoiseExit* Exits;
            public int ExitCount;

            /// <summary>Where listener fields look the event up (its fill's start cell), valid when <see cref="LookupOk"/> is 1 (pulses only).</summary>
            public int3 LookupCell;

            public int LookupOk;

            /// <summary>Index in the world's event list.</summary>
            public int ListIndex;

            /// <summary>The event's id: the key of the perceived-position cache.</summary>
            public int EventId;

            /// <summary>The event's field version (the cache key of a perceived position walked through its own field).</summary>
            public int FieldVersion;

            // Time and envelope (6.6).
            public float Start;

            /// <summary>Stop time of a continuous noise, +infinity while it plays (patched in place).</summary>
            public float Stop;

            /// <summary>Pulse: its length. Continuous: the attack length.</summary>
            public float EnvLen;

            public float Release;

            /// <summary>1 / wave speed, 0 = instant.</summary>
            public float InvSpeed;

            /// <summary>Envelope gains, <see cref="NoiseProfile.EnvelopeSamples"/> of them over <see cref="EnvLen"/>; null = flat 1.</summary>
            public float* Table;

            public int Continuous;

            /// <summary>Mask bit of the faction / category ids, 0 = none or beyond the mask (never filtered).</summary>
            public ulong FactionBit;

            public ulong CategoryBit;
        }

        public struct Query
        {
            public float3 Ear;
            public int3 EarCell;
            public int EarOutdoors;

            /// <summary>The listener's own threshold with the sleep penalty, dB (masking and ambient can only raise it).</summary>
            public float Threshold;

            public float MaskMargin;
            public float Ambient;
            public float Now;
            public ulong IgnoredFactions;
            public ulong AlwaysCategories;
            public int3 CellDims;
            public int3 BrickDims;
            public float3 Origin;
            public float CellSize;

            // The listener's own field (design 6.8), when it has one ready.
            public int LReady;

            /// <summary>The listener field was seeded from outdoors (the ear was outside every volume when it was filled).</summary>
            public int LOutdoor;

            public int* LBrickSlots;
            public FieldCell* LCells;
            public NoiseExit* LExits;
            public int LExitCount;

            /// <summary>Attenuation the listener field was filled to (dB), and its path cap (m).</summary>
            public float LBudget;

            public float LRadius;
            public int3 LReachedMin;
            public int3 LReachedMax;

            /// <summary>World-unique id of the listener field (the cache key of a position walked through it is its negative).</summary>
            public int LFieldId;

            /// <summary>Perceived-position error (see <see cref="ListenerQuery"/>): metres at the threshold (0 = off), fade in dB, seed.</summary>
            public float ErrorAtThreshold;

            public float ErrorFadeDb;
            public uint ErrorSeed;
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

            /// <summary>Level at the ear now (after the envelope gain), dB.</summary>
            public float Level;

            /// <summary>The effective threshold this hit had to beat.</summary>
            public float Threshold;

            /// <summary>When the wave front reached the ear.</summary>
            public float Arrival;

            public int Continuous;

            /// <summary>1 when it was heard through the listener's field; then <see cref="WalkFrom"/> (linear cell) starts the perceived-position walk.</summary>
            public int Listener;

            public int WalkFrom;

            /// <summary>Batched sampling only: 1 when the perceived position was walked now (not found in the cache), to be stored under <see cref="WalkKey"/>.</summary>
            public int Walked;

            public int WalkKey;

            /// <summary>Radius of the perceived-position error of this hit (0 = none); set by <see cref="ResolvePerceived"/> in batches.</summary>
            public float PositionError;
        }

        /// <summary>
        /// Writes the noises heard at the ear into <paramref name="hits"/> (room for <paramref name="count"/>); returns how many.
        /// Pass 1 finds each candidate's level at the ear (early rejects first: faction filter, straight line, wave not arrived, reached
        /// box) and the loudest continuous one; pass 2 applies the effective threshold
        /// <c>max(threshold, loudest continuous - margin, ambient - margin)</c>. The loudest continuous noise is never masked by itself.
        /// </summary>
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
            float loudest = float.NegativeInfinity;
            int loudestHit = -1;
            float floor = math.max(q.Threshold, q.Ambient - q.MaskMargin);

            for (int i = 0; i < count; i++)
            {
                EventView* e = events + i;
                float budget = e->Level - q.Threshold;
                if (budget <= 0f)
                    continue;

                // Ignored faction (unless its category is always heard).
                if ((e->FactionBit & q.IgnoredFactions) != 0 && (e->CategoryBit & q.AlwaysCategories) == 0)
                    continue;

                // No path is shorter than the straight line and walls only add loss; the wave cannot be faster than the straight line either.
                float sinceStart = q.Now - e->Start;
                if (sinceStart < 0f)
                    continue;
                float reach = math.min(e->MaxPath, math.pow(10f, budget / 20f));
                float straight = math.length(q.Ear - e->Position);
                if (reach > 1f && straight > reach)
                    continue;
                if (sinceStart - straight * e->InvSpeed < 0f)
                    continue;

                Hit hit = default;
                hit.View = i;

                // Covered by the listener's field (6.8): it holds every cell the noise can be heard from. Continuous noises keep their own.
                bool useListener = q.LReady != 0 && e->LookupOk != 0 && e->Continuous == 0 && budget <= q.LBudget && reach <= q.LRadius
                                   && !(e->Outdoor != 0 && q.EarOutdoors != 0);
                if (useListener)
                {
                    hit.Listener = 1;
                    if (e->Outdoor != 0)
                    {
                        if (q.LOutdoor != 0)
                            continue; // the field was seeded outdoors but the ear is inside now (refill in flight): it has no exits
                        // Mirror of 6.3a: the best exit of the listener field that faces the source.
                        float3 sourceCells = (e->Position - q.Origin) / q.CellSize;
                        float best = float.MaxValue;
                        int bestIndex = -1;
                        float bestDistance = 0f;
                        for (int x = 0; x < q.LExitCount; x++)
                        {
                            NoiseExit exit = q.LExits[x];
                            float3 v = sourceCells - exit.Point;
                            if (math.dot(exit.Normal, v) <= 0f)
                                continue;
                            float distance = math.length(v) * q.CellSize;
                            if (exit.Path + distance > e->MaxPath)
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
                        NoiseExit chosen = q.LExits[bestIndex];
                        hit.Attenuation = 20f * math.log10(best);
                        hit.Path = chosen.Path + bestDistance;
                        hit.Material = chosen.MaterialLoss;
                        int3 exitCell = (int3)math.floor(chosen.Point);
                        hit.WalkFrom = exitCell.x + exitCell.y * q.CellDims.x + exitCell.z * q.CellDims.x * q.CellDims.y;
                    }
                    else
                    {
                        // The noise's start cell in the listener field: sound paths are symmetric.
                        int3 c = e->LookupCell;
                        int3 brick = c >> 3;
                        if (math.any(c < 0) || math.any(c >= q.CellDims) || math.any(brick < q.LReachedMin) || math.any(brick > q.LReachedMax))
                            continue;
                        int slot = q.LBrickSlots[brick.x + brick.y * q.BrickDims.x + brick.z * q.BrickDims.x * q.BrickDims.y];
                        if (slot < 0)
                            continue;
                        FieldCell cell = q.LCells[slot * HearingGridData.BrickCells + (c.x & 7) + ((c.y & 7) << 3) + ((c.z & 7) << 6)];
                        if (!cell.Reached || cell.PathLength > e->MaxPath)
                            continue;
                        hit.Attenuation = 20f * math.log10(cell.Key);
                        hit.Path = cell.PathLength;
                        hit.Material = cell.MaterialLoss;
                        hit.WalkFrom = c.x + c.y * q.CellDims.x + c.z * q.CellDims.x * q.CellDims.y;
                    }
                }
                else if (e->HasField == 0 && !(e->Outdoor != 0 && q.EarOutdoors != 0))
                {
                    continue; // still filling, or heard only through listener fields
                }
                else if (q.EarOutdoors != 0)
                {
                    if (e->Outdoor != 0)
                    {
                        if (straight > e->MaxPath)
                            continue;
                        hit.Attenuation = 20f * math.log10(math.max(1f, straight));
                        hit.Path = straight;
                        hit.Perceived = e->Position;
                        hit.Plain = 1;
                    }
                    else
                    {
                        // The best exit that faces the ear.
                        float best = float.MaxValue;
                        int bestIndex = -1;
                        float bestDistance = 0f;
                        for (int x = 0; x < e->ExitCount; x++)
                        {
                            NoiseExit exit = e->Exits[x];
                            float3 v = earCells - exit.Point;
                            if (math.dot(exit.Normal, v) <= 0f)
                                continue;
                            float distance = math.length(v) * q.CellSize;
                            if (exit.Path + distance > e->MaxPath)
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
                        NoiseExit chosen = e->Exits[bestIndex];
                        hit.Attenuation = 20f * math.log10(best);
                        hit.Path = chosen.Path + bestDistance;
                        hit.Material = chosen.MaterialLoss;
                        hit.Perceived = q.Origin + chosen.Point * q.CellSize;
                        hit.Plain = 0;
                    }
                }
                else
                {
                    if (!inGrid || math.any(earBrick < e->ReachedMin) || math.any(earBrick > e->ReachedMax))
                        continue;
                    int slot = e->BrickSlots[brickLinear];
                    if (slot < 0)
                        continue;
                    FieldCell cell = e->Cells[slot * HearingGridData.BrickCells + local];
                    if (!cell.Reached)
                        continue;
                    hit.Attenuation = 20f * math.log10(cell.Key);
                    hit.Path = cell.PathLength;
                    hit.Material = cell.MaterialLoss;
                }

                float level = e->Level - hit.Attenuation;
                if (level <= q.Threshold)
                    continue;

                // The wave: seconds since this noise began at the ear, and its envelope gain there.
                float t = sinceStart - hit.Path * e->InvSpeed;
                if (t < 0f)
                    continue;
                float gain = Gain(e, t);
                if (gain <= 0f)
                    continue;
                if (gain < 1f)
                {
                    level += 20f * math.log10(gain);
                    if (level <= q.Threshold)
                        continue;
                }

                hit.Level = level;
                hit.Arrival = e->Start + hit.Path * e->InvSpeed;
                hit.Continuous = e->Continuous;
                hit.Threshold = q.Threshold;
                if (e->Continuous != 0 && level > loudest)
                {
                    loudest = level;
                    loudestHit = found;
                }

                hits[found++] = hit;
            }

            if (found == 0)
                return 0;

            if (loudestHit < 0 && floor <= q.Threshold)
                return found; // nothing continuous and no ambient floor: the plain threshold stands

            float masked = loudestHit >= 0 ? loudest - q.MaskMargin : float.NegativeInfinity;
            int kept = 0;
            for (int j = 0; j < found; j++)
            {
                Hit h = hits[j];
                float threshold = j == loudestHit ? floor : math.max(floor, masked);
                if (h.Level <= threshold)
                    continue;
                h.Threshold = threshold;
                hits[kept++] = h;
            }

            return kept;
        }

        /// <summary>
        /// Envelope gain of an event <paramref name="t"/> seconds after it began at the ear; 0 when it is over there.
        /// Pulse: the table over its length. Continuous: the attack table, then 1; after the stop reaches the ear a linear fade over the
        /// release, starting from the gain the noise had when it was stopped.
        /// </summary>
        internal static float Gain(EventView* e, float t)
        {
            if (e->Continuous == 0)
                return t >= e->EnvLen ? 0f : Envelope(e, t);

            float stopAt = e->Stop - e->Start; // +infinity while it plays
            if (t < stopAt)
                return Envelope(e, t);
            if (e->Release <= 0f)
                return 0f;
            float fade = (t - stopAt) / e->Release;
            return fade >= 1f ? 0f : Envelope(e, stopAt) * (1f - fade);
        }

        private static float Envelope(EventView* e, float t)
        {
            if (e->Table == null || t >= e->EnvLen)
                return 1f;
            float x = t / e->EnvLen * (NoiseProfile.EnvelopeSamples - 1);
            int index = (int)x;
            int next = math.min(index + 1, NoiseProfile.EnvelopeSamples - 1);
            return math.lerp(e->Table[index], e->Table[next], x - index);
        }

        /// <summary>What <see cref="PerceiveInListenerField"/> walks: a listener field, where to start and the ear.</summary>
        public struct ListenerWalk
        {
            public int* BrickSlots;
            public FieldCell* Cells;
            public NoiseExit* Exits;
            public int ExitCount;
            public int OutdoorField;
            public int3 From;

            /// <summary>1 when <see cref="From"/> is the source's own cell (in plain line from there = the source itself is heard).</summary>
            public int FromIsSource;

            public int3 Ear;
            public int OpenUnits;
        }

        private static bool TryGet(HearingGridView* grid, ListenerWalk* w, int3 cell, out FieldCell value)
        {
            value = default;
            if (!grid->InBounds(cell))
                return false;
            int slot = w->BrickSlots[grid->BrickLinear(cell)];
            if (slot < 0)
                return false;
            value = w->Cells[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)];
            return value.Reached;
        }

        /// <summary>
        /// Perceived position through a listener field (Burst, design 6.8). The field's parents run from the source cell toward the ear;
        /// that chain is collected (where it came in from the open air, i.e. from another volume, it goes on from the field's exit facing
        /// that cell), then walked from the ear end with exactly the rule of <see cref="Perceive"/>: the farthest cell the ear has an open
        /// line to (more than 3 misses in a row stop it), stopping at the cell where the sound crossed the open air. Returns 1 when that is
        /// the source itself in plain line, 0 with <paramref name="position"/> set otherwise. A field seeded outdoors (outdoor ear) gives
        /// the boundary cell where it entered: the exit the noise leaves through.
        /// </summary>
        [BurstCompile]
        public static int PerceiveInListenerField(HearingGridView* grid, ListenerWalk* walk, float3* position)
        {
            int3 ear = walk->Ear;
            *position = grid->CellCenter(ear);
            const int maxChain = 4096;
            var chain = new Unity.Collections.NativeArray<int3>(maxChain, Unity.Collections.Allocator.Temp,
                Unity.Collections.NativeArrayOptions.UninitializedMemory);
            int count = 0;
            int exitIndex = -1;
            int3 cell = walk->From;
            while (count < maxChain && TryGet(grid, walk, cell, out FieldCell value))
            {
                chain[count++] = cell;
                if (value.Parent == -1)
                    break; // the ear's own start cell

                if (value.Parent == FieldCell.FromOutdoors)
                {
                    if (walk->OutdoorField != 0 || exitIndex >= 0)
                        break;

                    // Reached through the open air from the ear's volume: on from the exit that faces this cell.
                    float3 point = (float3)cell + 0.5f;
                    float best = float.MaxValue;
                    int bestIndex = -1;
                    for (int x = 0; x < walk->ExitCount; x++)
                    {
                        NoiseExit exit = walk->Exits[x];
                        float3 v = point - exit.Point;
                        if (math.dot(exit.Normal, v) <= 0f)
                            continue;
                        float key = math.max(1f, exit.Path + math.length(v) * grid->CellSize) * exit.Factor;
                        if (key < best)
                        {
                            best = key;
                            bestIndex = x;
                        }
                    }

                    if (bestIndex < 0)
                        break;
                    exitIndex = count;
                    cell = (int3)math.floor(walk->Exits[bestIndex].Point);
                    continue;
                }

                cell = grid->CellFromLinear(value.Parent);
            }

            int result = 0;
            if (count == 0)
            {
                // The source cell is not in the field (should not happen for a hit): the ear.
            }
            else if (walk->OutdoorField != 0)
            {
                *position = grid->CellCenter(chain[count - 1]); // where the ear's sound came in = where the noise goes out
            }
            else
            {
                // The emitter fill's walk, from the ear end of the chain toward the source.
                int3 best = ear;
                int misses = 0;
                for (int k = count - 2; k >= 0; k--)
                {
                    int3 candidate = chain[k];
                    if (grid->IsOpenLine(ear, candidate, walk->OpenUnits))
                    {
                        best = candidate;
                        misses = 0;
                    }
                    else if (++misses > 3)
                    {
                        break;
                    }

                    if (k == exitIndex)
                        break; // the sound crossed the open air here: the opening is what the ear hears
                    if (k == 0)
                    {
                        if (walk->FromIsSource != 0 && misses == 0 && math.all(best == candidate))
                            result = 1;
                        break;
                    }
                }

                *position = grid->CellCenter(best);
            }

            chain.Dispose();
            return result;
        }

        /// <summary>
        /// Perceived position (Burst): walks the sound path back from the ear and returns the farthest cell the ear has a clear line to
        /// (an opening); 1 when that is the source itself (in plain line), with <paramref name="position"/> left for the caller to set.
        /// </summary>
        [BurstCompile]
        public static int Perceive(HearingGridView* grid, NoiseField* field, int3* earCell, int openUnits, float3* position) =>
            PerceiveRaw(grid, (int*)field->BrickSlots.GetUnsafeReadOnlyPtr(), (FieldCell*)field->Cells.GetUnsafeReadOnlyPtr(), *earCell, openUnits, position);

        private static bool TryGetRaw(HearingGridView* grid, int* brickSlots, FieldCell* cells, int3 cell, out FieldCell value)
        {
            value = FieldCell.Unreached;
            if (!grid->InBounds(cell))
                return false;
            int slot = brickSlots[grid->BrickLinear(cell)];
            if (slot < 0)
                return false;
            value = cells[slot * HearingGridData.BrickCells + HearingGridView.LocalIndex(cell)];
            return value.Reached;
        }

        /// <summary>
        /// <see cref="Perceive"/> over the raw pointers of a finished field (an event view's): the walk the batched sampling job runs.
        /// </summary>
        public static int PerceiveRaw(HearingGridView* grid, int* brickSlots, FieldCell* cells, int3 ear, int openUnits, float3* position)
        {
            *position = grid->CellCenter(ear);
            if (!TryGetRaw(grid, brickSlots, cells, ear, out FieldCell cell))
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

                if (!TryGetRaw(grid, brickSlots, cells, candidate, out FieldCell next))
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

        /// <summary>
        /// Batched sampling (design 6.10): where each kept hit of one listener is heard from. Outdoor ears already have it from
        /// <see cref="Sample"/>; otherwise the listener's cache is asked first (same key as the direct path: the event's field version, or the
        /// negative listener-field id, and the ear cell), and a miss is walked here, in the job, and flagged for the collector to store.
        /// The result matches <c>HearingWorld.FindPerceivedPosition</c> / <c>FindPerceivedPositionInListenerField</c> exactly.
        /// </summary>
        public static void ResolvePerceived(HearingGridView* grid, EventView* views, Query* q, Hit* hit,
            UnsafeParallelHashMap<int, PerceivedCache.Entry>.ReadOnly cache, int openUnits)
        {
            EventView* e = views + hit->View;
            hit->PositionError = 0f;
            bool errorOn = q->ErrorAtThreshold > 0f;
            bool outdoorEar = hit->Listener == 0 && q->EarOutdoors != 0;
            if (outdoorEar && !errorOn)
                return; // set by Sample: an exit, or the source in plain line

            int key = hit->Listener != 0 ? -q->LFieldId : e->FieldVersion;
            bool known = cache.TryGetValue(e->EventId, out PerceivedCache.Entry entry);
            if (known && entry.Version == key && math.all(entry.EarCell == q->EarCell))
            {
                hit->Perceived = entry.Position;
                hit->Plain = entry.Plain;
                hit->PositionError = entry.Radius;
                return;
            }

            float3 position;
            int result;
            if (outdoorEar)
            {
                // Sample has the base position; the error below makes it worth caching.
            }
            else if (hit->Listener != 0)
            {
                var walk = new ListenerWalk
                {
                    BrickSlots = q->LBrickSlots,
                    Cells = q->LCells,
                    Exits = q->LExits,
                    ExitCount = q->LExitCount,
                    OutdoorField = q->LOutdoor,
                    From = grid->CellFromLinear(hit->WalkFrom),
                    FromIsSource = e->Outdoor != 0 ? 0 : 1,
                    Ear = q->EarCell,
                    OpenUnits = openUnits,
                };
                result = PerceiveInListenerField(grid, &walk, &position);
                if (result > 0)
                {
                    hit->Perceived = e->Position;
                    hit->Plain = 1;
                }
                else
                {
                    hit->Perceived = position;
                    hit->Plain = 0;
                }
            }
            else
            {
                result = PerceiveRaw(grid, e->BrickSlots, e->Cells, q->EarCell, openUnits, &position);
                if (result != 0)
                {
                    hit->Perceived = e->Position;
                    hit->Plain = result > 0 ? 1 : 0;
                }
                else
                {
                    hit->Perceived = position;
                    hit->Plain = 0;
                }
            }

            if (errorOn)
            {
                // The radius is fixed when the event is first heard (an older entry keeps it), the direction by the seed: stable for its life.
                float radius = known ? entry.Radius : ErrorRadius(q->ErrorAtThreshold, q->ErrorFadeDb, hit->Level - hit->Threshold);
                hit->Perceived = OffsetPosition(grid, hit->Perceived, q->ErrorSeed, e->EventId, radius);
                hit->PositionError = radius;
            }

            hit->Walked = 1;
            hit->WalkKey = key;
        }

        /// <summary>Radius of the perceived-position error: <c>error * (1 - clamp01(margin / fade))</c>; 0 when errors are off or fade is 0.</summary>
        public static float ErrorRadius(float errorAtThreshold, float fadeDb, float marginDb)
        {
            if (errorAtThreshold <= 0f || fadeDb <= 0f)
                return 0f;
            return errorAtThreshold * (1f - math.saturate(marginDb / fadeDb));
        }

        /// <summary>
        /// <paramref name="position"/> moved by a horizontal vector of at most <paramref name="radius"/> whose direction and length come from
        /// (seed, event id) only: the same inputs give the same offset anywhere (Burst or not, direct or batched). The offset must end in an
        /// air cell of the grid; when it lands in a wall or outside the grid it is shrunk toward the original point (4 steps), and the
        /// original is returned when none fits. Indoor positions stay in the volume, outdoor ones in the open air.
        /// </summary>
        public static float3 OffsetPosition(HearingGridView* grid, float3 position, uint seed, int eventId, float radius)
        {
            if (radius <= 0f)
                return position;

            uint h1 = math.hash(new uint2(seed, (uint)eventId));
            uint h2 = math.hash(new uint2(h1, 0x9E3779B9u));
            float angle = (h1 >> 16) * (math.PI * 2f / 65536f);
            float length = radius * math.sqrt((h2 >> 16) / 65536f);
            float3 direction = new float3(math.cos(angle), 0f, math.sin(angle));
            int3 own = grid->WorldToCell(position);
            bool outdoors = grid->IsOutside(own);
            for (int step = 0; step < 4; step++)
            {
                float3 candidate = position + direction * (length * (1f - step * 0.25f));
                int3 cell = grid->WorldToCell(candidate);
                if (!grid->InBounds(cell) || grid->IsOutside(cell) != outdoors)
                    continue; // never across the volume's edge: indoors stays indoors, the open air stays open air
                if (outdoors || grid->Fill(cell) < AirFill)
                    return candidate;
            }

            return position;
        }

        /// <summary>A cell with less fill than this counts as air (the fill job's start-cell rule).</summary>
        public const int AirFill = 128;
    }
}
