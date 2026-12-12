using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Light (design 8): the world measures the light on every target that a viewer sees, once per target per refresh (shared by all viewers),
    // from the target's visible points. The shadow rays go through the same RaycastCommand batches and budget as line of sight (after the
    // follow-up rays of see-through blockers); results are committed in Collect, a frame behind, like line of sight.
    public sealed partial class VisionWorld
    {
        [Header("Light")]
        [Tooltip("How light on a target is measured. Default: registered Perception Lights with shadow rays, plus baked light probes. " +
                 "Empty = light is not used (everything is fully lit).")]
        [SerializeReference] private ILightSampler _lightSampler = new AnalyticLightSampler();

        [Tooltip("The least light anywhere (a floor, not added to the lights). 1 = fully lit: light is not sampled at all and costs nothing (the default). " +
                 "Lower it (0.05 at night) to make Perception Lights matter. Same units as Full Light Level.")]
        [SerializeField, Min(0f)] private float _ambientLevel = 1f;

        [Tooltip("The illuminance at which a target counts as fully lit (light factor 1). A lamp of intensity 1 gives 1 right at it.")]
        [SerializeField, Min(0.001f)] private float _fullLightLevel = 0.5f;

        [Tooltip("The light factor in total darkness: a target nobody lights is still a bit visible. 0.15 by default.")]
        [SerializeField, Range(0f, 1f)] private float _darkFactor = 0.15f;

        [Tooltip("Seconds a measured light value stays valid before a target is measured again (a switched light is noticed at once). " +
                 "Lower = more shadow rays.")]
        [SerializeField, Min(0f)] private float _lightRefreshInterval = 0.1f;

        private struct LightRayRef
        {
            public VisionLightPlan Plan;
            public int Generation;
            public int Ray;
        }

        private readonly List<LightRayRef> _pendingLight = new(64);
        private readonly List<LightRayRef> _flightLight = new(64);
        private readonly List<VisionTarget> _lightRequests = new(32);
        private int _lightCycle = 1;

        /// <summary>Tests and tools: light measurements completed so far.</summary>
        internal int LightPlansCommitted;

        /// <summary>How light on a target is measured (null = light is off, everything fully lit). Default <see cref="AnalyticLightSampler"/>.</summary>
        public ILightSampler LightSampler
        {
            get => _lightSampler;
            set => _lightSampler = value;
        }

        /// <summary>
        /// The least illuminance anywhere: the light on a target is at least this (a floor; it is not added to the lights). At or above
        /// <see cref="FullLightLevel"/> (the default, 1) light is off: nothing is sampled, no ray is cast, the light factor is 1.
        /// </summary>
        public float AmbientLevel
        {
            get => _ambientLevel;
            set => _ambientLevel = Mathf.Max(0f, value);
        }

        /// <summary>The illuminance at which a target is fully lit (light factor 1). Default 0.5.</summary>
        public float FullLightLevel
        {
            get => _fullLightLevel;
            set => _fullLightLevel = Mathf.Max(0.001f, value);
        }

        /// <summary>The light factor in total darkness (default 0.15): a target in the dark is still a bit visible up close.</summary>
        public float DarkFactor
        {
            get => _darkFactor;
            set => _darkFactor = Mathf.Clamp01(value);
        }

        /// <summary>Seconds a measured light value stays valid (default 0.1). A light switched on or off makes it stale at once.</summary>
        public float LightRefreshInterval
        {
            get => _lightRefreshInterval;
            set => _lightRefreshInterval = Mathf.Max(0f, value);
        }

        /// <summary>Light matters: there is a sampler and the ambient level is below <see cref="FullLightLevel"/>. When false nothing is sampled.</summary>
        public bool LightActive => _lightSampler != null && _ambientLevel < _fullLightLevel;

        /// <summary>Shadow rays waiting for the next tick (tests and tools).</summary>
        public int PendingLightRayCount => _pendingLight.Count;

        /// <summary>
        /// The light factor of an illuminance: <see cref="DarkFactor"/> at 0, rising linearly to 1 at <see cref="FullLightLevel"/>.
        /// <paramref name="sensitivity"/> (night vision, <see cref="VisionConeProfile.LightSensitivity"/>) multiplies the illuminance first.
        /// </summary>
        public float LightFactorFor(float illuminance, float sensitivity = 1f)
        {
            float t = Mathf.Clamp01(illuminance * Mathf.Max(0f, sensitivity) / _fullLightLevel);
            return Mathf.Lerp(_darkFactor, 1f, t);
        }

        /// <summary>
        /// The light the world last measured on <paramref name="target"/> (lights + baked light, at least the ambient level). False when light
        /// is not active or the target has not been lit yet (only targets some viewer sees are measured).
        /// </summary>
        public bool TryGetLight(VisionTarget target, out float illuminance)
        {
            VisionLightState state = target != null ? target.LightState : null;
            if (state == null || !state.HasResult || !LightActive)
            {
                illuminance = -1f;
                return false;
            }

            illuminance = state.Illuminance;
            return true;
        }

        /// <summary>The target's last light value as a clarity model reads it, without asking for a new one (Explain).</summary>
        internal ClarityLight PeekLight(VisionTarget target, VisionConeProfile profile)
        {
            VisionLightState state = target != null ? target.LightState : null;
            if (state == null || !state.HasResult || !LightActive)
                return ClarityLight.None;
            return MakeLight(state, profile);
        }

        private ClarityLight MakeLight(VisionLightState state, VisionConeProfile profile) =>
            new(true, state.Illuminance, LightFactorFor(state.Illuminance, profile != null ? profile.LightSensitivity : 1f));

        /// <summary>
        /// The light of <paramref name="target"/> for <paramref name="viewer"/>'s result (called while results are rebuilt): the last value
        /// the world measured, and a request to measure it again when it is old. A target that has never been measured has nothing to
        /// show yet: <paramref name="waiting"/> is true, the viewer holds that sighting back and is rebuilt when the first value arrives
        /// (a target that is lit would otherwise flash at full clarity for a frame or two; a dark one would flash too bright).
        /// </summary>
        internal ClarityLight ResolveLight(VisionViewer viewer, VisionTarget target, uint visibleMask, VisionConeProfile profile, out bool waiting)
        {
            waiting = false;
            if (visibleMask == 0u || !LightActive)
                return ClarityLight.None;

            VisionLightState state = target.GetLightState();
            if (state.RequestCycle != _lightCycle)
            {
                state.RequestCycle = _lightCycle;
                state.WantedMask = 0u;
                _lightRequests.Add(target);
            }

            state.WantedMask |= visibleMask;
            if (!state.HasResult)
            {
                waiting = true;
                if (!state.Waiters.Contains(viewer))
                    state.Waiters.Add(viewer);
                return ClarityLight.None;
            }

            return MakeLight(state, profile);
        }

        private bool LightIsFresh(VisionLightState state, float now)
        {
            float age = now - state.Time;
            return state.HasResult && state.Version == PerceptionLight.StateVersion && age >= 0f && age < _lightRefreshInterval;
        }

        /// <summary>Starts the measurements the rebuilt results asked for: every target whose value is old gets a plan; one without shadow rays is done at once.</summary>
        private void StartLightPlans()
        {
            if (_lightRequests.Count == 0)
                return;

            float now = Now;
            for (int i = 0; i < _lightRequests.Count; i++)
            {
                VisionTarget target = _lightRequests[i];
                VisionLightState state = target != null ? target.LightState : null;
                if (state == null || state.Plan != null || !LightActive || LightIsFresh(state, now))
                    continue;

                VisionLightPlan plan = BeginPlan(target, state.WantedMask, now, false);
                state.Plan = plan;
                if (plan.Unresolved == 0)
                {
                    CommitLight(plan);
                    continue;
                }

                for (int r = 0; r < plan.RayCount; r++)
                    _pendingLight.Add(new LightRayRef { Plan = plan, Generation = plan.Generation, Ray = r });
            }

            _lightRequests.Clear();
            _lightCycle++;
        }

        /// <summary>A plan for <paramref name="target"/>: its heaviest points among <paramref name="wanted"/> (bit i = point i), filled by the sampler.</summary>
        private VisionLightPlan BeginPlan(VisionTarget target, uint wanted, float time, bool detailed)
        {
            VisionLightPlan plan = VisionLightPlan.Acquire(this, target, time, _lightSampler);
            plan.Detailed = detailed;
            int count = math.min(target.PointCount, VisionTargetLos.MaxPoints);
            if (wanted == 0u)
                wanted = 1u;
            for (int i = 0; i < count; i++)
            {
                if ((wanted & (1u << i)) != 0u && target.TryGetPoint(i, out Vector3 position, out float weight))
                    plan.AddPoint(i, position, weight);
            }

            plan.SealPoints();
            plan.Sampler.Begin(plan);
            return plan;
        }

        /// <summary>All of a plan's rays are resolved: works out the illuminance, stores it on the target and rebuilds the viewers that waited for it.</summary>
        private void CommitLight(VisionLightPlan plan)
        {
            VisionTarget target = plan.Target;
            if (target != null)
            {
                VisionLightState state = target.GetLightState();
                float measured = plan.Sampler.Finish(plan);
                state.Illuminance = Mathf.Max(_ambientLevel, measured);
                state.Direct = plan.Direct;
                state.Probe = plan.Probe;
                state.Time = plan.Time;
                state.Version = plan.Version;
                state.HasResult = true;
                int stored = math.min(plan.Contributions.Count, VisionLightState.MaxStoredContributions);
                for (int i = 0; i < stored; i++)
                    state.Contributions[i] = plan.Contributions[i];
                state.ContributionCount = stored;

                for (int i = 0; i < state.Waiters.Count; i++)
                {
                    VisionViewer viewer = state.Waiters[i];
                    if (viewer != null && viewer.IsRegistered)
                        MarkViewerDirtyForLight(viewer);
                }

                state.Waiters.Clear();
                LightPlansCommitted++;
            }

            ReleaseLightPlan(plan);
        }

        private static void ReleaseLightPlan(VisionLightPlan plan)
        {
            VisionTarget target = plan.Target;
            VisionLightState state = target != null ? target.LightState : null;
            if (state != null && state.Plan == plan)
                state.Plan = null;
            VisionLightPlan.Release(plan);
        }

        private void MarkViewerDirtyForLight(VisionViewer viewer)
        {
            if (viewer.ResultsDirty)
                return;
            viewer.ResultsDirty = true;
            viewer.LightOnlyRebuild = true;
            _dirtyViewers.Add(viewer);
        }

        // ---- the ray queue -------------------------------------------------------------------------------------------------------------

        /// <summary>Drops the waiting shadow rays whose plan is gone or whose target was destroyed.</summary>
        private void PruneStaleLight()
        {
            int kept = 0;
            for (int i = 0; i < _pendingLight.Count; i++)
            {
                LightRayRef reference = _pendingLight[i];
                if (reference.Plan.Generation != reference.Generation)
                    continue; // its plan was released already (the world was reset)

                if (reference.Plan.Target == null)
                {
                    AbandonLightRay(in reference);
                    continue;
                }

                _pendingLight[kept++] = reference;
            }

            if (kept < _pendingLight.Count)
                _pendingLight.RemoveRange(kept, _pendingLight.Count - kept);
        }

        private static void AbandonLightRay(in LightRayRef reference)
        {
            VisionLightPlan plan = reference.Plan;
            if (plan.Generation != reference.Generation)
                return;
            if (--plan.Unresolved <= 0)
                ReleaseLightPlan(plan);
        }

        /// <summary>Gives up every shadow ray, waiting or in flight (the world is disabled).</summary>
        private void AbandonAllLight()
        {
            for (int i = 0; i < _flightLight.Count; i++)
                AbandonLightRay(_flightLight[i]);
            for (int i = 0; i < _pendingLight.Count; i++)
                AbandonLightRay(_pendingLight[i]);
            _flightLight.Clear();
            _pendingLight.Clear();
            _lightRequests.Clear();
        }

        /// <summary>How many of the waiting shadow rays this tick takes: at most half of what the follow-up rays of see-through blockers left of the budget.</summary>
        private int LightRaysForTick(int hopRays)
        {
            int room = _maxRaysPerFrame - hopRays;
            if (room <= 0 || _pendingLight.Count == 0)
                return 0;
            return math.min(_pendingLight.Count, room <= 1 ? room : room / 2);
        }

        /// <summary>Moves the first <paramref name="count"/> waiting shadow rays into the batch in flight, after the follow-up rays (at <paramref name="offset"/>).</summary>
        private void FillLightCommands(int offset, int count, in RaycastCommand template)
        {
            _flightLight.Clear();
            for (int i = 0; i < count; i++)
            {
                LightRayRef reference = _pendingLight[i];
                _flightLight.Add(reference);
                reference.Plan.GetRayState(reference.Ray, out Vector3 origin, out Vector3 end, out int mask, out _, out _, out _);
                Vector3 delta = end - origin;
                float distance = delta.magnitude;
                RaycastCommand command = template;
                command.from = origin;
                command.direction = distance > 1e-5f ? delta / distance : Vector3.up;
                command.distance = Mathf.Max(distance, 1e-3f);
                QueryParameters query = command.queryParameters;
                query.layerMask = mask;
                command.queryParameters = query;
                _rayCommands[offset + i] = command;
            }

            if (count > 0)
                _pendingLight.RemoveRange(0, count);
        }

        /// <summary>Reads the shadow rays of the batch just completed (they follow the see-through follow-up rays in the hit array).</summary>
        private void CommitLightRays(int offset)
        {
            int count = _flightLight.Count;
            RaysLastBatch += count;
            RaysCast += count;
            for (int i = 0; i < count; i++)
                ResolveLightRay(_flightLight[i], _rayHits[offset + i]);
            _flightLight.Clear();
        }

        private void ResolveLightRay(in LightRayRef reference, in RaycastHit hit)
        {
            VisionLightPlan plan = reference.Plan;
            if (plan.Generation != reference.Generation)
                return;

            if (plan.Target == null)
            {
                AbandonLightRay(in reference);
                return;
            }

            plan.GetRayState(reference.Ray, out Vector3 origin, out Vector3 end, out _, out float transmission, out int hops, out int selfPasses);
            float distance = (end - origin).magnitude;
            RayJudgement judgement = JudgeRay(null, plan.Target, end, origin, transmission, hops, selfPasses, in hit, distance);
            switch (judgement.Verdict)
            {
                case RayVerdict.Visible:
                    plan.CompleteRay(reference.Ray, judgement.Transmission, end);
                    break;
                case RayVerdict.Blocked:
                    plan.CompleteRay(reference.Ray, 0f, hit.point);
                    break;
                default:
                    plan.ContinueRay(reference.Ray, judgement.Next, judgement.Transmission, judgement.Hops, judgement.SelfPasses);
                    _pendingLight.Add(reference);
                    return;
            }

            if (--plan.Unresolved <= 0)
                CommitLight(plan);
        }

        // ---- synchronous measuring (Evaluate, Explain, debug lines) --------------------------------------------------------------------

        /// <summary>
        /// Measures the light on <paramref name="target"/> now, on the main thread with <c>Physics.Raycast</c> (not the batch): the plan is
        /// returned with its rays resolved and <see cref="VisionLightPlan.Illuminance"/> worked out (the ambient floor applied). The caller
        /// reads it and gives it back with <see cref="ReleaseSyncPlan"/>. Null when light is not active.
        /// </summary>
        internal VisionLightPlan MeasureLightNow(VisionTarget target, uint visibleMask, bool detailed)
        {
            if (target == null || !LightActive)
                return null;

            VisionLightPlan plan = BeginPlan(target, visibleMask, Now, detailed);
            for (int r = 0; r < plan.RayCount; r++)
                CastLightRayNow(plan, r);
            plan.Unresolved = 0;
            plan.Illuminance = Mathf.Max(_ambientLevel, plan.Sampler.Finish(plan));
            return plan;
        }

        internal static void ReleaseSyncPlan(VisionLightPlan plan)
        {
            if (plan != null)
                VisionLightPlan.Release(plan);
        }

        private void CastLightRayNow(VisionLightPlan plan, int index)
        {
            plan.GetRayState(index, out Vector3 origin, out Vector3 end, out int mask, out float transmission, out int hops, out int selfPasses);
            for (int guard = 0; guard < 64; guard++)
            {
                Vector3 delta = end - origin;
                float distance = delta.magnitude;
                RaycastHit hit = default; // colliderInstanceID 0 = nothing hit
                if (distance > HopStep)
                    Physics.Raycast(origin, delta / distance, out hit, math.max(distance, 1e-3f), mask, QueryTriggerInteraction.Ignore);

                RayJudgement judgement = JudgeRay(null, plan.Target, end, origin, transmission, hops, selfPasses, in hit, distance);
                switch (judgement.Verdict)
                {
                    case RayVerdict.Visible:
                        plan.CompleteRay(index, judgement.Transmission, end);
                        return;
                    case RayVerdict.Blocked:
                        plan.CompleteRay(index, 0f, hit.point);
                        return;
                }

                origin = judgement.Next;
                transmission = judgement.Transmission;
                hops = judgement.Hops;
                selfPasses = judgement.SelfPasses;
            }

            plan.CompleteRay(index, 0f, origin);
        }
    }
}
