using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Line of sight (design 7.0, step 2): one ray from the eye to every candidate point, in the same tick as the cone job, collected next frame.
    public sealed partial class VisionWorld
    {
        private const int MinRaysPerJob = 16;
        private const float HopStep = 0.01f;

        /// <summary>Colliders of the viewer's own target a ray may be continued past (they do not count against <see cref="MaxHops"/>).</summary>
        private const int MaxSelfPasses = 4;

        private readonly List<VisionHopRay> _pendingHops = new(64);
        private readonly List<VisionHopRay> _flightHops = new(64);
        private readonly List<VisionViewer> _deferredViewers = new(16);

        /// <summary>What a ray's hit collider means to vision: the collider itself, the target it belongs to and its perception material (cached by instance id).</summary>
        private struct ColliderInfo
        {
            public Collider Collider;
            public VisionTarget Owner;
            public PerceptionMaterial Material;
        }

        private readonly Dictionary<int, ColliderInfo> _colliderInfo = new(256);
        private NativeArray<RaycastCommand> _rayCommands;
        private NativeArray<RaycastHit> _rayHits;
        private NativeArray<int> _rayCandidate;
        private NativeArray<int> _rayTotal;
        private int _newRayCapacity;
        private int _batchHopRays;
        private float _batchTime;
        private int _scanCounter;
        private int _colliderCacheVersion = -1;

        /// <summary>
        /// Rays one tick may cast (follow-up rays first, then one per candidate point). When the candidate rays of a viewer do not fit, that
        /// viewer is left out of the tick's line of sight and scanned first in the next one (no viewer starves). The first viewer of a tick with
        /// rays always fits, however many it needs, unless the follow-up rays took the whole budget (then new scans wait a tick). Default 512.
        /// </summary>
        public int MaxRaysPerFrame
        {
            get => _maxRaysPerFrame;
            set => _maxRaysPerFrame = Mathf.Max(1, value);
        }

        /// <summary>
        /// How many see-through blockers (<see cref="PerceptionMaterialData.SeeThrough"/>) a ray may pass before it counts as blocked. Each one
        /// is a follow-up ray in the next tick, so a result with glass arrives that many frames later. 0 = see-through blockers block. Default 3.
        /// </summary>
        public int MaxHops
        {
            get => _maxHops;
            set => _maxHops = Mathf.Clamp(value, 0, 16);
        }

        /// <summary>Follow-up rays waiting for the next tick.</summary>
        public int PendingHopCount => _pendingHops.Count;

        /// <summary>
        /// The line-of-sight result of <paramref name="viewer"/> for <paramref name="target"/> from the viewer's latest completed scan
        /// (<see cref="VisionViewer.TryGetLos"/>). False when the pair was not a candidate in it or nothing completed yet.
        /// </summary>
        public bool TryGetLos(VisionViewer viewer, VisionTarget target, out VisionTargetLos los)
        {
            if (viewer == null)
            {
                los = default;
                return false;
            }

            return viewer.TryGetLos(target, out los);
        }

        private readonly List<VisionViewer> _dirtyViewers = new(64);

        private void MarkViewerDirty(VisionViewer viewer)
        {
            if (viewer == null)
                return;
            viewer.LightOnlyRebuild = false; // a completed scan: a full rebuild, even when a light-only one was already waiting
            if (viewer.ResultsDirty)
                return;
            viewer.ResultsDirty = true;
            _dirtyViewers.Add(viewer);
        }

        /// <summary>Builds the <see cref="VisibleTarget"/>s of every viewer whose results changed (main thread): events and the sink fire here.</summary>
        private void FlushViewerResults()
        {
            // A handler may disable a viewer or add results; work from the front until the list is empty. Starting the light measurements the
            // rebuilt results asked for can finish some at once (no shadow ray needed), which rebuilds the viewers that waited for them.
            for (int round = 0; round < 8; round++)
            {
                for (int i = 0; i < _dirtyViewers.Count; i++)
                {
                    VisionViewer viewer = _dirtyViewers[i];
                    if (viewer == null)
                        continue;
                    viewer.ResultsDirty = false;
                    bool lightOnly = viewer.LightOnlyRebuild;
                    viewer.LightOnlyRebuild = false;
                    if (viewer.IsRegistered)
                        viewer.RebuildVisible(this, lightOnly);
                }

                _dirtyViewers.Clear();
                StartLightPlans();
                FlushSightViewers();
                if (_dirtyViewers.Count == 0)
                    break;
            }
        }

        /// <summary>
        /// Forgets which VisionTarget and which <see cref="PerceptionMaterial"/> each collider has (the world re-reads them on use). Needed only
        /// when colliders are re-parented, or materials are added to or removed from colliders vision has already hit, at runtime; adding or
        /// removing targets does it by itself.
        /// </summary>
        public void ClearColliderCache()
        {
            _colliderInfo.Clear();
            _colliderCacheVersion = VisionTarget.RegistryVersion;
        }

        /// <summary>Tests only: collider owner lookups that missed the cache (GetComponentInParent calls).</summary>
        internal int ColliderLookups;

        /// <summary>Tests and tools: rays cast so far, rays of the latest batch, and viewers left out by the ray budget.</summary>
        internal int RaysCast;

        internal int RaysLastBatch;
        internal int ViewersDeferred;

        private void EnsureRayCapacity(int capacity, int newCapacity)
        {
            if (!_rayTotal.IsCreated)
                _rayTotal = new NativeArray<int>(1, Allocator.Persistent);

            if (capacity > 0 && (!_rayCommands.IsCreated || _rayCommands.Length < capacity))
            {
                if (_rayCommands.IsCreated)
                    _rayCommands.Dispose();
                if (_rayHits.IsCreated)
                    _rayHits.Dispose();
                int size = math.max(64, math.ceilpow2(capacity));
                _rayCommands = new NativeArray<RaycastCommand>(size, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                _rayHits = new NativeArray<RaycastHit>(size, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                NativeAllocations++;
            }

            if (newCapacity > 0 && (!_rayCandidate.IsCreated || _rayCandidate.Length < newCapacity))
            {
                if (_rayCandidate.IsCreated)
                    _rayCandidate.Dispose();
                _rayCandidate = new NativeArray<int>(math.max(64, math.ceilpow2(newCapacity)), Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                NativeAllocations++;
            }
        }

        private JobHandle ScheduleRays(int capacity, JobHandle dependsOn) =>
            RaycastCommand.ScheduleBatch(_rayCommands.GetSubArray(0, capacity), _rayHits.GetSubArray(0, capacity), MinRaysPerJob, 1, dependsOn);

        /// <summary>Moves the first <paramref name="count"/> waiting follow-up rays into the batch in flight and writes their commands to the front of the buffer.</summary>
        private void FillHopCommands(int count, in RaycastCommand template)
        {
            _flightHops.Clear();
            _batchHopRays = count;
            for (int i = 0; i < count; i++)
            {
                VisionHopRay hop = _pendingHops[i];
                _flightHops.Add(hop);
                Vector3 delta = hop.PointPosition - hop.Origin;
                float distance = delta.magnitude;
                RaycastCommand command = template;
                command.from = hop.Origin;
                command.direction = distance > 1e-5f ? delta / distance : Vector3.forward;
                command.distance = Mathf.Max(distance, 1e-3f);
                QueryParameters query = command.queryParameters;
                query.layerMask = hop.Mask;
                command.queryParameters = query;
                _rayCommands[i] = command;
            }

            if (count > 0)
                _pendingHops.RemoveRange(0, count);
        }

        /// <summary>
        /// Immediate mode: casts the follow-up rays now, round after round, until none is waiting. Every follow-up either ends or makes one
        /// with a higher hop (or own-collider) count, both capped, so the loop ends; the round guard is only a safety net.
        /// </summary>
        private void DrainHopsInline()
        {
            RaycastCommand template = new RaycastCommand(Vector3.zero, Vector3.forward, new QueryParameters(~0, false, QueryTriggerInteraction.Ignore, false), 1f);
            for (int round = 0; round < 4096 && (_pendingHops.Count > 0 || _pendingLight.Count > 0 || _pendingSight.Count > 0); round++)
            {
                PruneStaleLight();
                PruneStaleSight();
                int hopCount = math.min(_pendingHops.Count, _maxRaysPerFrame);
                int lightCount = math.min(_pendingLight.Count, _maxRaysPerFrame - hopCount);
                int sightCount = math.min(_pendingSight.Count, _maxRaysPerFrame - hopCount - lightCount);
                int count = hopCount + lightCount + sightCount;
                if (count == 0)
                    break;

                EnsureRayCapacity(count, 0);
                FillHopCommands(hopCount, in template);
                FillLightCommands(hopCount, lightCount, in template);
                FillSightCommands(hopCount + lightCount, sightCount, in template);
                _batchHopRays = count;
                _newRayCapacity = 0;
                ScheduleRays(count, default).Complete();
                CommitHops();
                FlushViewerResults();
            }
        }

        // ---- reading the rays ----------------------------------------------------------------------------------------------------------

        /// <summary>The rays of the batch just completed are read: follow-ups first (older scans), then the candidate rays; finished pairs are published to their viewers.</summary>
        private void CommitLos()
        {
            CommitLosRays();
            FlushViewerResults();
        }

        private void CommitLosRays()
        {
            CommitHops();

            int due = _batchViewers.Count;
            if (due == 0)
                return;

            int newRays = _newRayCapacity > 0 ? _rayTotal[0] : 0;
            RaysCast += newRays;
            RaysLastBatch += newRays;

            for (int v = 0; v < due; v++)
            {
                VisionViewer viewer = _batchViewers[v];
                if (viewer == null)
                    continue;

                if (_accepted[v] != 0)
                {
                    viewer.BeginLosScan();
                    MarkViewerDirty(viewer); // every completed scan reaches the viewer's sink, even one that dropped its results
                }
                else
                {
                    viewer.DeferScan();
                    _deferredViewers.Add(viewer);
                    ViewersDeferred++;
                }
            }

            ReadCandidateRays(newRays);

            for (int v = 0; v < due; v++)
            {
                VisionViewer viewer = _batchViewers[v];
                if (viewer != null && _accepted[v] != 0 && viewer.IsRegistered)
                    viewer.EndLosScan();
            }
        }

        /// <summary>Reads the follow-up rays of the batch just completed: the see-through ones first, then the shadow rays of the light step.</summary>
        private void CommitHops()
        {
            int hops = _flightHops.Count;
            RaysLastBatch += hops;
            RaysCast += hops;
            for (int i = 0; i < hops; i++)
                ResolveHop(_flightHops[i], _rayHits[i]);
            _flightHops.Clear();
            int lightRays = _flightLight.Count;
            CommitLightRays(hops);
            CommitSightRays(hops + lightRays);
        }

        private void ReadCandidateRays(int count)
        {
            VisionLosWork work = null;
            int currentViewer = -1;
            int currentTarget = -1;
            Vector3 eye = default;
            for (int r = 0; r < count; r++)
            {
                VisionCandidate candidate = _candidates[_rayCandidate[r]];
                if (candidate.Viewer != currentViewer || candidate.Target != currentTarget)
                {
                    FinishOne(work);
                    work = null;
                    if (candidate.Viewer != currentViewer)
                        eye = _viewerData[candidate.Viewer].Eye; // once per viewer: the struct is big to copy out of the native array
                    currentViewer = candidate.Viewer;
                    currentTarget = candidate.Target;
                    VisionViewer viewer = _batchViewers[currentViewer];
                    VisionTarget target = _batchTargets[currentTarget];
                    if (viewer != null && target != null && viewer.IsRegistered)
                        work = BeginWork(viewer, target);
                }

                if (work == null)
                    continue;

                work.TestedMask |= 1u << candidate.Point;
                work.Distance[candidate.Point] = candidate.Distance;
                work.Angle[candidate.Point] = candidate.Angle;
                work.Cone[candidate.Point] = candidate.Cone;
                ResolveRay(work, candidate.Point, candidate.Position, eye, 1f, 0, 0, _rayHits[_batchHopRays + r], candidate.Distance);
            }

            FinishOne(work);
        }

        private VisionLosWork BeginWork(VisionViewer viewer, VisionTarget target)
        {
            VisionLosRecord record = viewer.GetOrAddLos(target);
            VisionLosWork work = VisionLosPool.AcquireWork();
            work.Id = ++_scanCounter;
            work.Viewer = viewer;
            work.Target = target;
            work.Record = record;
            work.RecordGeneration = record.Generation;
            work.Time = _batchTime;
            work.Unresolved = 1; // released when the first rays of the pair have been read
            record.InFlight++;
            return work;
        }

        private void ResolveHop(in VisionHopRay hop, in RaycastHit hit)
        {
            VisionLosWork work = hop.Work;
            if (IsStale(work))
            {
                AbandonOne(work); // the viewer or target is gone, or a newer scan already won: nothing to work out
                return;
            }

            float distance = (hop.PointPosition - hop.Origin).magnitude;
            ResolveRay(work, hop.Point, hop.PointPosition, hop.Origin, hop.Transmission, hop.Hops, hop.SelfPasses, hit, distance);
            FinishOne(work);
        }

        /// <summary>What <see cref="JudgeRay"/> decided about one ray.</summary>
        internal enum RayVerdict
        {
            /// <summary>The ray reached the point (see <see cref="RayJudgement.Transmission"/>).</summary>
            Visible,

            /// <summary>Something blocks it (<see cref="RayJudgement.Blocker"/>).</summary>
            Blocked,

            /// <summary>It passed a see-through blocker (or one of the viewer's own colliders): cast again from <see cref="RayJudgement.Next"/>.</summary>
            Continue,
        }

        internal struct RayJudgement
        {
            public RayVerdict Verdict;
            public float Transmission;
            public Collider Blocker;
            public Vector3 Next;
            public int Hops;
            public int SelfPasses;
        }

        /// <summary>
        /// The hit rules, in one place (batched line of sight and <see cref="Evaluate"/> both use them): nothing before the point (or a
        /// surface within <see cref="HopStep"/> of it: a point on a floor or a wall), or a collider of the target itself, means seen; a
        /// see-through material multiplies the transmission and the ray goes on past it; anything else blocks. A collider of the viewer's own
        /// target (<paramref name="ownTarget"/>, may be null) is looked through (it costs no hop). <paramref name="hit"/> is the ray's hit
        /// (<c>colliderInstanceID</c> 0 = it hit nothing); <paramref name="distance"/> is the ray's length.
        /// </summary>
        private RayJudgement JudgeRay(VisionTarget subject, VisionTarget ownTarget, Vector3 pointPosition, Vector3 origin, float transmission, int hops,
            int selfPasses, in RaycastHit hit, float distance)
        {
            var judgement = new RayJudgement { Verdict = RayVerdict.Visible, Transmission = transmission, Hops = hops, SelfPasses = selfPasses };
            if (hit.colliderInstanceID == 0 || distance <= HopStep)
                return judgement;

            ColliderInfo info = GetColliderInfo(in hit);
            Collider collider = info.Collider;
            if (collider == null)
                return judgement; // destroyed since the ray was cast

            VisionTarget owner = info.Owner;
            if (owner != null && owner == subject)
                return judgement;

            // A surface the point lies on (feet on a floor, a hand on a wall) does not hide it.
            float hitDistance = hit.distance;
            bool atPoint = hitDistance >= distance - HopStep;
            float passed = transmission;
            bool self = owner != null && owner == ownTarget;
            if (self)
            {
                if (atPoint)
                    return judgement;

                if (selfPasses >= MaxSelfPasses)
                    return Blocked(judgement, collider);
            }
            else
            {
                PerceptionMaterial material = info.Material;
                PerceptionMaterialData data = material != null ? material.Data : null;
                if (data == null || !data.SeeThrough)
                    return atPoint ? judgement : Blocked(judgement, collider);

                passed = transmission * data.SightTransmission;
                if (passed <= 0f || hops >= _maxHops)
                    return Blocked(judgement, collider);
            }

            Vector3 delta = pointPosition - origin;
            float length = delta.magnitude;
            Vector3 direction = length > 1e-5f ? delta / length : Vector3.forward;
            Vector3 next = hit.point + direction * HopStep;
            judgement.Transmission = passed;
            if (Vector3.Dot(pointPosition - next, direction) <= 1e-3f)
                return judgement; // the blocker is the last thing before the point

            judgement.Verdict = RayVerdict.Continue;
            judgement.Next = next;
            judgement.Hops = self ? hops : hops + 1;
            judgement.SelfPasses = self ? selfPasses + 1 : selfPasses;
            return judgement;
        }

        private static RayJudgement Blocked(RayJudgement judgement, Collider blocker)
        {
            judgement.Verdict = RayVerdict.Blocked;
            judgement.Transmission = 0f;
            judgement.Blocker = blocker;
            return judgement;
        }

        /// <summary>Applies <see cref="JudgeRay"/> to a pair's work: sets the point's result, or queues the follow-up ray.</summary>
        private void ResolveRay(VisionLosWork work, int point, Vector3 pointPosition, Vector3 origin, float transmission, int hops, int selfPasses,
            in RaycastHit hit, float distance)
        {
            VisionConeProfile profile = work.Viewer.Profile;
            RayJudgement judgement = JudgeRay(work.Target, work.Viewer.Self, pointPosition, origin, transmission, hops, selfPasses, in hit, distance);
            switch (judgement.Verdict)
            {
                case RayVerdict.Visible:
                    SetVisible(work, point, judgement.Transmission);
                    return;
                case RayVerdict.Blocked:
                    SetBlocked(work, point, judgement.Blocker);
                    return;
            }

            _pendingHops.Add(new VisionHopRay
            {
                Work = work,
                Point = point,
                PointPosition = pointPosition,
                Origin = judgement.Next,
                Transmission = judgement.Transmission,
                Hops = judgement.Hops,
                SelfPasses = judgement.SelfPasses,
                Mask = profile != null ? profile.BlockingLayers.value | profile.TargetLayers.value : ~0,
            });
            work.Unresolved++;
        }

        /// <summary>
        /// The pair's work can no longer publish anything useful: its result was dropped (viewer unregistered, target left), the viewer or
        /// target was destroyed, or a newer scan of the pair has already been committed (an older one never replaces it).
        /// </summary>
        private static bool IsStale(VisionLosWork work)
        {
            VisionLosRecord record = work.Record;
            return record.Generation != work.RecordGeneration || record.CommittedId > work.Id || work.Viewer == null || !work.Viewer.IsRegistered ||
                   work.Target == null;
        }

        /// <summary>Gives up one step of a pair's work without publishing it (see <see cref="FinishOne"/>).</summary>
        private static void AbandonOne(VisionLosWork work)
        {
            if (--work.Unresolved > 0)
                return;

            VisionLosRecord record = work.Record;
            if (record.Generation == work.RecordGeneration && record.InFlight > 0)
                record.InFlight--;
            VisionLosPool.ReleaseWork(work);
        }

        /// <summary>Drops the waiting follow-up rays whose work is stale before they cost a ray (no allocation: compacts in place).</summary>
        private void PruneStaleHops()
        {
            int kept = 0;
            for (int i = 0; i < _pendingHops.Count; i++)
            {
                VisionHopRay hop = _pendingHops[i];
                if (IsStale(hop.Work))
                {
                    AbandonOne(hop.Work);
                    continue;
                }

                _pendingHops[kept++] = hop;
            }

            if (kept < _pendingHops.Count)
                _pendingHops.RemoveRange(kept, _pendingHops.Count - kept);
        }

        /// <summary>Gives up every follow-up ray, waiting or in flight (the world is disabled): their pairs stop being <see cref="VisionTargetLos.Pending"/>.</summary>
        private void AbandonAllHops()
        {
            for (int i = 0; i < _flightHops.Count; i++)
                AbandonOne(_flightHops[i].Work);
            for (int i = 0; i < _pendingHops.Count; i++)
                AbandonOne(_pendingHops[i].Work);
            _flightHops.Clear();
            _pendingHops.Clear();
        }

        private static void SetVisible(VisionLosWork work, int point, float transmission)
        {
            work.Transmission[point] = transmission;
            work.Blocker[point] = null;
            work.VisibleMask |= 1u << point;
        }

        private static void SetBlocked(VisionLosWork work, int point, Collider blocker)
        {
            work.Transmission[point] = 0f;
            work.Blocker[point] = blocker;
            work.VisibleMask &= ~(1u << point);
        }

        /// <summary>One step of the pair's work is done (its first rays were read, or a follow-up ray was): at zero the result is published.</summary>
        private void FinishOne(VisionLosWork work)
        {
            if (work == null || --work.Unresolved > 0)
                return;

            VisionLosRecord record = work.Record;
            if (record.Generation == work.RecordGeneration)
            {
                if (record.InFlight > 0)
                    record.InFlight--;

                if (work.Id > record.CommittedId)
                {
                    (record.Transmission, work.Transmission) = (work.Transmission, record.Transmission);
                    (record.Blocker, work.Blocker) = (work.Blocker, record.Blocker);
                    (record.Distance, work.Distance) = (work.Distance, record.Distance);
                    (record.Angle, work.Angle) = (work.Angle, record.Angle);
                    (record.Cone, work.Cone) = (work.Cone, record.Cone);
                    record.VisibleMask = work.VisibleMask;
                    record.TestedMask = work.TestedMask;
                    record.Time = work.Time;
                    record.CommittedId = work.Id;
                    MarkViewerDirty(work.Viewer);
                }
            }

            VisionLosPool.ReleaseWork(work);
        }

        /// <summary>
        /// The collider a ray hit, the target it belongs to (the nearest parent with a <see cref="VisionTarget"/>; null for scenery) and its
        /// material, cached by instance id: a repeat hit costs one integer-keyed lookup, no native calls and no allocation (the editor
        /// allocates on every <c>GetComponentInParent</c> that finds nothing, which <see cref="PerceptionMaterial.Find"/> does uncached
        /// outside play mode). The collider is null when it no longer exists.
        /// </summary>
        private ColliderInfo GetColliderInfo(in RaycastHit hit)
        {
            // Only targets coming and going change who owns a collider: visibility, faction or point edits do not.
            if (_colliderCacheVersion != VisionTarget.RegistryVersion || _colliderInfo.Count > 8192)
            {
                _colliderInfo.Clear();
                _colliderCacheVersion = VisionTarget.RegistryVersion;
            }

            int id = hit.colliderInstanceID;
            if (_colliderInfo.TryGetValue(id, out ColliderInfo info))
                return info;

            ColliderLookups++;
            Collider collider = hit.collider;
            if (collider == null)
                return default; // gone: not cached, the id never comes back

            info = new ColliderInfo
            {
                Collider = collider,
                Owner = collider.GetComponentInParent<VisionTarget>(),
                Material = PerceptionMaterial.Find(collider),
            };
            _colliderInfo[id] = info;
            return info;
        }
    }
}
