using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>A noise released while recording explanations that nobody could hear at all (no event was made).</summary>
    public struct DroppedNoise
    {
        public float Time;
        public Vector3 Position;
        public float SourceDb;
        public string Name;
        public UnityEngine.Object Emitter;
    }

    /// <summary>
    /// Believability debugging (design 6.9): <see cref="Explain"/> says why a listener does or does not hear an event, and while recording is
    /// on the world keeps the last explanations per listener for the Hearing Debugger. Nothing here runs unless asked.
    /// </summary>
    public sealed partial class HearingWorld
    {
        [Header("Debugging")]
        [Tooltip("Keep the latest explanation of every active noise for every listener (up to 8), for the Hearing Debugger window. " +
                 "The window turns it on by itself while it is open. Costs a little every update; off in builds by default.")]
        [SerializeField] private bool _recordExplanations;

        /// <summary>How many explanations of the latest events are kept per listener.</summary>
        public const int ExplainHistoryCapacity = 48;

        private const int MaxLoggedListeners = 8;
        private const int DroppedCapacity = 16;
        private const float RecordInterval = 0.05f;

        /// <summary>Debug tools (the Hearing Debugger window) hold one request each while they are open; recording is on while any is.</summary>
        public static int HistoryRequests;

        private readonly Dictionary<NoiseListener, List<HearingExplanation>> _explainLogs = new();
        private readonly List<DroppedNoise> _dropped = new();
        private float _lastRecordTime = float.NegativeInfinity;

        /// <summary>Record explanations (the debug flag; the debugger window records on its own while it is open).</summary>
        public bool RecordExplanations
        {
            get => _recordExplanations;
            set => _recordExplanations = value;
        }

        /// <summary>True while explanations are being kept.</summary>
        public bool IsRecordingExplanations => _recordExplanations || HistoryRequests > 0;

        /// <summary>
        /// The latest explanation of each recent event for a listener, oldest first (at most <see cref="ExplainHistoryCapacity"/>). An event
        /// that ended keeps the last explanation in which it could be explained, marked <see cref="HearingExplanation.EventEnded"/>.
        /// Empty unless recording was on.
        /// </summary>
        public IReadOnlyList<HearingExplanation> ExplainHistory(NoiseListener listener) =>
            listener != null && _explainLogs.TryGetValue(listener, out List<HearingExplanation> log) ? log : Array.Empty<HearingExplanation>();

        /// <summary>Noises released while recording that nobody could hear at all, oldest first.</summary>
        public IReadOnlyList<DroppedNoise> DroppedNoises => _dropped;

        /// <summary>Forgets the recorded explanations.</summary>
        public void ClearExplainHistory()
        {
            _explainLogs.Clear();
            _dropped.Clear();
            _lastRecordTime = float.NegativeInfinity;
        }

        private void LogDropped(Vector3 position, in NoiseSpec spec, UnityEngine.Object emitter)
        {
            if (_dropped.Count >= DroppedCapacity)
                _dropped.RemoveAt(0);
            _dropped.Add(new DroppedNoise
            {
                Time = Now,
                Position = position,
                SourceDb = spec.LevelDb,
                Name = spec.Profile != null ? spec.Profile.name : "noise",
                Emitter = emitter,
            });
        }

        /// <summary>Called by <see cref="Tick"/> while recording: explains every active event for every listener and keeps the results.</summary>
        private void RecordExplanationsNow()
        {
            float now = Now;
            if (now >= _lastRecordTime && now - _lastRecordTime < RecordInterval)
                return;
            _lastRecordTime = now;

            IReadOnlyList<NoiseListener> listeners = NoiseListener.All;
            int count = Mathf.Min(listeners.Count, MaxLoggedListeners);
            for (int l = 0; l < count; l++)
            {
                NoiseListener listener = listeners[l];
                if (listener == null)
                    continue;
                if (!_explainLogs.TryGetValue(listener, out List<HearingExplanation> log))
                {
                    log = new List<HearingExplanation>(ExplainHistoryCapacity);
                    _explainLogs.Add(listener, log);
                }

                for (int i = 0; i < log.Count; i++)
                {
                    if (!log[i].EventEnded && !IsActive(log[i].EventId))
                        log[i].EventEnded = true;
                }

                for (int i = 0; i < _events.Count; i++)
                    Remember(log, Explain(listener, _events[i]));
            }
        }

        private static void Remember(List<HearingExplanation> log, HearingExplanation fresh)
        {
            for (int i = 0; i < log.Count; i++)
            {
                if (log[i].EventId != fresh.EventId)
                    continue;
                // Once it is over at the ear the last explanation that had a path says more than "Ended".
                if (fresh.Verdict == HearingVerdict.Ended && log[i].Verdict != HearingVerdict.Ended)
                {
                    log[i].EventEnded = true;
                    return;
                }

                log[i] = fresh;
                return;
            }

            if (log.Count >= ExplainHistoryCapacity)
                log.RemoveAt(0);
            log.Add(fresh);
        }

        // ---- Explain ------------------------------------------------------------------------------------------------------------

        private enum PathStatus
        {
            Ok,
            NotFilled,
            OutOfRange,
            NoPath,
        }

        private struct EarContext
        {
            public Vector3 Ear;
            public int3 Cell;
            public bool Outdoors;

            /// <summary>The listener's threshold with sleep (what the sampler's first pass compares with).</summary>
            public float Threshold;

            /// <summary>The listener's own field when it is ready.</summary>
            public FillBuffers Own;

            /// <summary>The listener has a field that is still being filled (an event looked up there cannot be answered yet).</summary>
            public bool OwnPending;

            public float Now;
        }

        private struct PathResult
        {
            public PathStatus Status;
            public HearingPathKind Kind;
            public float Attenuation;
            public float Path;
            public float Material;

            /// <summary>Cell the face walk starts from (listener field: the source cell or the exit's cell; exit kind: the exit's cell).</summary>
            public int3 WalkFrom;

            /// <summary>Index of the exit used in the listener's (ListenerField kind) or the event's (Exit kind) exit list, -1 = none.</summary>
            public int ExitIndex;
        }

        /// <summary>
        /// Why <paramref name="listener"/> does or does not hear <paramref name="noise"/> right now: the verdict and every number behind it
        /// (levels, threshold parts, path, the faces that cost something). The same rules as <see cref="Sample(in ListenerQuery, List{HeardNoise}, PerceivedCache)"/>,
        /// evaluated one event at a time. Never waits: a fill still running gives <see cref="HearingVerdict.NotFilledYet"/> (in
        /// <see cref="FillMode.Immediate"/> fills are done at once). Allocates; for debugging tools and tests.
        /// </summary>
        public unsafe HearingExplanation Explain(NoiseListener listener, NoiseEvent noise)
        {
            if (listener == null)
                throw new ArgumentNullException(nameof(listener));
            if (noise == null)
                throw new ArgumentNullException(nameof(noise));

            float now = Now;
            Vector3 ear = listener.EarPosition;
            float straight = Vector3.Distance(ear, noise.FieldPosition);
            float baseThreshold = listener.EffectiveThresholdDb;
            float margin = listener.MaskingMarginDb;
            var x = new HearingExplanation
            {
                EventId = noise.Id,
                EventName = noise.Profile != null ? noise.Profile.name : "noise",
                Listener = listener,
                Time = now,
                EventStartTime = noise.StartTime,
                SourcePosition = noise.FieldPosition,
                EarPosition = ear,
                StraightLineDistance = straight,
                SourceDb = noise.SourceDb,
                DistanceLossDb = 20f * Mathf.Log10(Mathf.Max(1f, straight)),
                ListenerThresholdDb = listener.ThresholdDb,
                SleepDb = baseThreshold - listener.ThresholdDb,
                AmbientFloorDb = _ambientDb > 0f ? _ambientDb - margin : float.NegativeInfinity,
                MaterialLossScale = noise.MaterialLossScale,
                MaterialLossDownwardOnly = noise.DownwardOnly,
            };
            x.LevelAtEarDb = x.SourceDb - x.DistanceLossDb;
            x.EffectiveThresholdDb = Mathf.Max(baseThreshold, x.AmbientFloorDb);
            x.MarginDb = x.LevelAtEarDb - x.EffectiveThresholdDb;

            if (!IsReady)
            {
                x.Verdict = HearingVerdict.NotFilledYet;
                return x;
            }

            if (listener.IsDeaf)
            {
                x.Verdict = HearingVerdict.Deaf;
                return x;
            }

            if (listener.Ignores(noise.FactionId, noise.CategoryId))
            {
                x.Verdict = HearingVerdict.IgnoredFaction;
                return x;
            }

            int index = _events.IndexOf(noise);
            if (index < 0)
            {
                x.Verdict = HearingVerdict.Ended;
                x.EventEnded = true;
                return x;
            }

            noise.TryComplete(); // never waits: a finished job is swapped in, a running one is left alone
            ListenerField listenerField = ListenerFieldOf(listener);
            if (listenerField != null)
                CollectListenerField(listenerField);

            int3 earCell = _view.WorldToCell(ear);
            bool ownUsable = listenerField != null && listenerField.UsableAt(earCell); // the same rule the sampler uses
            var ctx = new EarContext
            {
                Ear = ear,
                Cell = earCell,
                Outdoors = _outside.IsOutside(earCell),
                Threshold = baseThreshold,
                Own = ownUsable ? listenerField.Slot.Current : null,
                OwnPending = listenerField != null && !ownUsable,
                Now = now,
            };

            NoiseSampler.EventView view = MakeView(noise, index);
            PathResult p = ResolvePath(noise, view, ctx);
            x.PathKind = p.Kind;
            if (p.Status == PathStatus.Ok)
            {
                x.PathLength = p.Path;
                x.MaterialLossDb = p.Material;
                x.DistanceLossDb = p.Attenuation - p.Material;
                x.LevelAtEarDb = x.SourceDb - p.Attenuation;
                x.ArrivalTime = noise.StartTime + p.Path * view.InvSpeed;
                CollectFaces(x, noise, p, ctx);
            }

            x.EffectiveThresholdDb = Mathf.Max(baseThreshold, x.AmbientFloorDb);
            x.MarginDb = x.LevelAtEarDb - x.EffectiveThresholdDb;

            switch (p.Status)
            {
                case PathStatus.NotFilled:
                    x.Verdict = HearingVerdict.NotFilledYet;
                    return x;
                case PathStatus.OutOfRange:
                    x.Verdict = HearingVerdict.OutOfRange;
                    return x;
                case PathStatus.NoPath:
                    // No route within the budget: the level above (distance only) is an upper bound the walls never let through.
                    x.Verdict = HearingVerdict.NoPath;
                    x.MarginDb = float.NegativeInfinity;
                    return x;
            }

            // The wave: not at the ear before start + path / speed (the sampler also rejects on the straight line, which is never longer).
            float sinceStart = now - noise.StartTime;
            float t = sinceStart - p.Path * view.InvSpeed;
            if (sinceStart < 0f || sinceStart - straight * view.InvSpeed < 0f || t < 0f)
            {
                ApplyThresholds(x, listener, noise, ctx, baseThreshold, margin);
                x.Verdict = HearingVerdict.NotArrivedYet;
                return x;
            }

            float gain = NoiseSampler.Gain(&view, t);
            if (gain <= 0f)
            {
                x.EnvelopeGainDb = float.NegativeInfinity;
                x.LevelAtEarDb = float.NegativeInfinity;
                x.MarginDb = float.NegativeInfinity;
                x.Verdict = HearingVerdict.Ended;
                return x;
            }

            if (gain < 1f)
            {
                x.EnvelopeGainDb = 20f * Mathf.Log10(gain);
                x.LevelAtEarDb += x.EnvelopeGainDb;
            }

            ApplyThresholds(x, listener, noise, ctx, baseThreshold, margin);
            if (x.LevelAtEarDb <= baseThreshold)
                x.Verdict = HearingVerdict.BelowThreshold;
            else if (x.LevelAtEarDb <= x.EffectiveThresholdDb)
                x.Verdict = HearingVerdict.Masked;
            else
                x.Verdict = HearingVerdict.Heard;
            return x;
        }

        /// <summary>Fills in the masking floor (the loudest continuous noise at the ear, unless it is this noise) and the effective threshold.</summary>
        private void ApplyThresholds(HearingExplanation x, NoiseListener listener, NoiseEvent target, in EarContext ctx, float baseThreshold, float margin)
        {
            float loudest = float.NegativeInfinity;
            NoiseEvent loudestEvent = null;
            for (int i = 0; i < _events.Count; i++)
            {
                NoiseEvent other = _events[i];
                if (!other.IsContinuous || listener.Ignores(other.FactionId, other.CategoryId))
                    continue;
                if (TryLevelAtEar(other, i, ctx, out float level) && level > loudest)
                {
                    loudest = level;
                    loudestEvent = other;
                }
            }

            if (loudestEvent != null && loudestEvent != target)
            {
                x.MaskingFloorDb = loudest - margin;
                x.MaskedByEventId = loudestEvent.Id;
                x.MaskedByName = loudestEvent.Profile != null ? loudestEvent.Profile.name : "noise";
                x.MaskerLevelDb = loudest;
            }

            x.EffectiveThresholdDb = Mathf.Max(baseThreshold, Mathf.Max(x.AmbientFloorDb, x.MaskingFloorDb));
            x.MarginDb = x.LevelAtEarDb - x.EffectiveThresholdDb;
        }

        /// <summary>The level of an event at the ear when it counts as a candidate masker (the sampler's first pass), false otherwise.</summary>
        private unsafe bool TryLevelAtEar(NoiseEvent other, int index, in EarContext ctx, out float level)
        {
            level = float.NegativeInfinity;
            other.TryComplete();
            NoiseSampler.EventView v = MakeView(other, index);
            if (v.Level - ctx.Threshold <= 0f)
                return false;

            float sinceStart = ctx.Now - v.Start;
            float straight = Vector3.Distance(ctx.Ear, v.Position);
            if (sinceStart < 0f || sinceStart - straight * v.InvSpeed < 0f)
                return false;

            PathResult p = ResolvePath(other, v, ctx);
            if (p.Status != PathStatus.Ok)
                return false;
            level = v.Level - p.Attenuation;
            if (level <= ctx.Threshold)
                return false;
            float t = sinceStart - p.Path * v.InvSpeed;
            if (t < 0f)
                return false;
            float gain = NoiseSampler.Gain(&v, t);
            if (gain <= 0f)
                return false;
            if (gain < 1f)
                level += 20f * Mathf.Log10(gain);
            return level > ctx.Threshold;
        }

        /// <summary>
        /// Finds how the sampler would reach the ear for one event: the same branches (listener field, outdoor straight line, exits, own
        /// field), but with a reason when it cannot. Reads fields only (never the grid), so a running stamp job does not matter.
        /// </summary>
        private PathResult ResolvePath(NoiseEvent n, in NoiseSampler.EventView e, in EarContext c)
        {
            var r = new PathResult { ExitIndex = -1 };
            float budget = e.Level - c.Threshold;
            float reach = Mathf.Min(e.MaxPath, Mathf.Pow(10f, budget / 20f));
            float3 eventPosition = e.Position;
            float straight = math.length((float3)c.Ear - eventPosition);
            bool outdoorEvent = e.Outdoor != 0;
            if (reach > 1f && straight > reach)
            {
                r.Status = PathStatus.OutOfRange;
                return r;
            }

            FillBuffers own = c.Own;
            bool useListener = own != null && e.LookupOk != 0 && e.Continuous == 0
                               && budget <= own.MaxAttenuation + ListenerField.CoverTolerance
                               && reach <= own.MaxRadius + ListenerField.CoverTolerance
                               && !(outdoorEvent && c.Outdoors);
            if (useListener)
            {
                r.Kind = HearingPathKind.ListenerField;
                if (outdoorEvent)
                {
                    if (own.OutdoorSource)
                        return Fail(r, PathStatus.NoPath, e, c, straight); // seeded outdoors, ear inside now: a refill is in flight
                    float3 sourceCells = (eventPosition - _view.Origin) / _view.CellSize;
                    if (!BestExit(own.Exits, sourceCells, e.MaxPath, out int bestIndex, out float bestKey, out float bestDistance))
                        return Fail(r, PathStatus.NoPath, e, c, straight);
                    NoiseExit chosen = own.Exits[bestIndex];
                    r.Attenuation = 20f * math.log10(bestKey);
                    r.Path = chosen.Path + bestDistance;
                    r.Material = chosen.MaterialLoss;
                    r.ExitIndex = bestIndex;
                    r.WalkFrom = (int3)math.floor(chosen.Point);
                }
                else
                {
                    int3 cell = e.LookupCell;
                    int3 brick = cell >> 3;
                    if (math.any(cell < 0) || math.any(cell >= _view.CellDims) || math.any(brick < own.ReachedMin) || math.any(brick > own.ReachedMax)
                        || !own.Field.TryGet(_view, cell, out FieldCell value) || value.PathLength > e.MaxPath)
                        return Fail(r, PathStatus.NoPath, e, c, straight);
                    r.Attenuation = 20f * math.log10(value.Key);
                    r.Path = value.PathLength;
                    r.Material = value.MaterialLoss;
                    r.WalkFrom = cell;
                }

                r.Status = PathStatus.Ok;
                return r;
            }

            if (e.HasField == 0 && !(outdoorEvent && c.Outdoors))
            {
                // Still filling, or an event that only listener fields look up (and this listener's does not cover it).
                r.Status = n.Fieldless && !c.OwnPending ? PathStatus.OutOfRange : PathStatus.NotFilled;
                return r;
            }

            if (c.Outdoors)
            {
                if (outdoorEvent)
                {
                    if (straight > e.MaxPath)
                    {
                        r.Status = PathStatus.OutOfRange;
                        return r;
                    }

                    r.Kind = HearingPathKind.OutdoorStraightLine;
                    r.Attenuation = 20f * math.log10(math.max(1f, straight));
                    r.Path = straight;
                }
                else
                {
                    r.Kind = HearingPathKind.Exit;
                    float3 earCells = ((float3)c.Ear - _view.Origin) / _view.CellSize;
                    if (!BestExit(n.Exits, earCells, e.MaxPath, out int bestIndex, out float bestKey, out float bestDistance))
                        return Fail(r, PathStatus.NoPath, e, c, straight);
                    NoiseExit chosen = n.Exits[bestIndex];
                    r.Attenuation = 20f * math.log10(bestKey);
                    r.Path = chosen.Path + bestDistance;
                    r.Material = chosen.MaterialLoss;
                    r.ExitIndex = bestIndex;
                    r.WalkFrom = (int3)math.floor(chosen.Point);
                }

                r.Status = PathStatus.Ok;
                return r;
            }

            r.Kind = HearingPathKind.EventField;
            int3 earBrick = c.Cell >> 3;
            if (!_view.InBounds(c.Cell) || math.any(earBrick < e.ReachedMin) || math.any(earBrick > e.ReachedMax)
                || !n.Field.TryGet(_view, c.Cell, out FieldCell reached))
                return Fail(r, PathStatus.NoPath, e, c, straight);
            r.Attenuation = 20f * math.log10(reached.Key);
            r.Path = reached.PathLength;
            r.Material = reached.MaterialLoss;
            r.Status = PathStatus.Ok;
            return r;
        }

        /// <summary>Nothing reached the ear: too far (even a straight line is below the threshold) or walled in.</summary>
        private static PathResult Fail(PathResult r, PathStatus fallback, in NoiseSampler.EventView e, in EarContext c, float straight)
        {
            float straightLevel = e.Level - 20f * math.log10(math.max(1f, straight));
            r.Status = straightLevel <= c.Threshold ? PathStatus.OutOfRange : fallback;
            return r;
        }

        /// <summary>The exit that faces <paramref name="target"/> (cell units) with the lowest key, as the sampler picks it.</summary>
        private bool BestExit(NativeList<NoiseExit> exits, float3 target, float maxPath, out int bestIndex, out float bestKey, out float bestDistance)
        {
            bestIndex = -1;
            bestKey = float.MaxValue;
            bestDistance = 0f;
            if (!exits.IsCreated)
                return false;
            for (int x = 0; x < exits.Length; x++)
            {
                NoiseExit exit = exits[x];
                float3 v = target - exit.Point;
                if (math.dot(exit.Normal, v) <= 0f)
                    continue;
                float distance = math.length(v) * _view.CellSize;
                if (exit.Path + distance > maxPath)
                    continue;
                float key = math.max(1f, exit.Path + distance) * exit.Factor;
                if (key < bestKey)
                {
                    bestKey = key;
                    bestIndex = x;
                    bestDistance = distance;
                }
            }

            return bestIndex >= 0;
        }

        // ---- the faces on the path ----------------------------------------------------------------------------------------------

        private void CollectFaces(HearingExplanation x, NoiseEvent n, in PathResult p, in EarContext c)
        {
            List<PathFace> faces = x.Faces;
            List<Vector3> points = x.PathPoints;
            Vector3 source = x.SourcePosition;
            switch (p.Kind)
            {
                case HearingPathKind.OutdoorStraightLine:
                    points.Add(source);
                    points.Add(c.Ear);
                    return;

                case HearingPathKind.EventField:
                case HearingPathKind.Exit:
                {
                    NoiseField field = n.Field;
                    NativeList<NoiseExit> exits = n.Exits;
                    var walkFaces = new List<PathFace>();
                    var walkPoints = new List<Vector3>();
                    WalkChain(field, exits, n.OutdoorSource, p.Kind == HearingPathKind.Exit ? p.WalkFrom : c.Cell, walkFaces, walkPoints);
                    walkFaces.Reverse(); // the walk went from the ear (or the exit) back to the source
                    walkPoints.Reverse();
                    points.Add(source);
                    points.AddRange(walkPoints);
                    faces.AddRange(walkFaces);
                    if (p.Kind == HearingPathKind.Exit && exits.IsCreated)
                        AddExitFace(field, exits[p.ExitIndex], faces, points);
                    points.Add(c.Ear);
                    return;
                }

                case HearingPathKind.ListenerField:
                {
                    FillBuffers own = c.Own;
                    points.Add(source);
                    if (p.ExitIndex >= 0)
                        AddExitFace(own.Field, own.Exits[p.ExitIndex], faces, points);
                    WalkChain(own.Field, own.Exits, own.OutdoorSource, p.WalkFrom, faces, points);
                    points.Add(c.Ear);
                    return;
                }
            }
        }

        /// <summary>The face a sound crosses to leave a volume at an exit: the exit's loss minus the loss up to its cell.</summary>
        private void AddExitFace(NoiseField field, NoiseExit exit, List<PathFace> faces, List<Vector3> points)
        {
            int3 cell = (int3)math.floor(exit.Point);
            float inside = field.TryGet(_view, cell, out FieldCell value) ? value.MaterialLoss : 0f;
            float loss = exit.MaterialLoss - inside;
            float3 world = _view.Origin + (exit.Point + exit.Normal * 0.5f) * _view.CellSize;
            if (loss > 0.05f)
            {
                faces.Add(new PathFace
                {
                    Position = world,
                    Db = loss,
                    Axis = DominantAxis(exit.Normal),
                    Kind = PathFaceKind.ExitFace,
                });
            }

            points.Add(world);
        }

        private static int DominantAxis(float3 v)
        {
            float3 a = math.abs(v);
            if (a.x >= a.y && a.x >= a.z)
                return a.x > 0f ? 0 : -1;
            return a.y >= a.z ? 1 : 2;
        }

        /// <summary>
        /// Follows a field's parents from <paramref name="start"/> to the field's own start cell. Every step whose material loss goes up
        /// is a face that costs something; a hand-over through the open air (parent <see cref="FieldCell.FromOutdoors"/>) is an entry face,
        /// and for an indoor field it continues from the exit that faces that cell (like the perceived-position walk does).
        /// </summary>
        private void WalkChain(NoiseField field, NativeList<NoiseExit> exits, bool outdoorField, int3 start, List<PathFace> faces, List<Vector3> points)
        {
            const int maxSteps = 4096;
            int3 cell = start;
            bool usedExit = false;
            for (int step = 0; step < maxSteps; step++)
            {
                if (!field.TryGet(_view, cell, out FieldCell value))
                    break;
                points.Add(_view.CellCenter(cell));
                if (value.Parent == -1)
                    break;

                if (value.Parent == FieldCell.FromOutdoors)
                {
                    float seed = 0f;
                    int exitIndex = -1;
                    if (!outdoorField && !usedExit && exits.IsCreated)
                    {
                        float3 point = (float3)cell + 0.5f;
                        float best = float.MaxValue;
                        for (int x = 0; x < exits.Length; x++)
                        {
                            NoiseExit exit = exits[x];
                            float3 v = point - exit.Point;
                            if (math.dot(exit.Normal, v) <= 0f)
                                continue;
                            float key = math.max(1f, exit.Path + math.length(v) * _view.CellSize) * exit.Factor;
                            if (key < best)
                            {
                                best = key;
                                exitIndex = x;
                            }
                        }

                        if (exitIndex >= 0)
                            seed = exits[exitIndex].MaterialLoss;
                    }

                    float entry = value.MaterialLoss - seed;
                    if (entry > 0.05f)
                    {
                        faces.Add(new PathFace
                        {
                            Position = _view.CellCenter(cell),
                            Db = entry,
                            Axis = -1,
                            Kind = PathFaceKind.EntryFace,
                        });
                    }

                    if (exitIndex < 0)
                        break;
                    usedExit = true;
                    NoiseExit chosen = exits[exitIndex];
                    AddExitFace(field, chosen, faces, points);
                    cell = (int3)math.floor(chosen.Point);
                    continue;
                }

                int3 parent = _view.CellFromLinear(value.Parent);
                if (!field.TryGet(_view, parent, out FieldCell parentValue))
                    break;
                float loss = value.MaterialLoss - parentValue.MaterialLoss;
                if (loss > 0.05f)
                {
                    int3 d = parent - cell;
                    faces.Add(new PathFace
                    {
                        Position = (_view.CellCenter(cell) + _view.CellCenter(parent)) * 0.5f,
                        Db = loss,
                        Axis = d.x != 0 ? 0 : (d.y != 0 ? 1 : 2),
                        Kind = PathFaceKind.Face,
                    });
                }

                cell = parent;
            }
        }
    }
}
