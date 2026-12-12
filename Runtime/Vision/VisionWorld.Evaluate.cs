using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Synchronous queries (design 7.0, step 3): "does this eye see that target" without a viewer, and "who sees this target".
    public sealed partial class VisionWorld
    {
        // Scratch of Evaluate (main thread only).
        private static readonly float[] EvalTransmission = new float[VisionTargetLos.MaxPoints];
        private static readonly Collider[] EvalBlocker = new Collider[VisionTargetLos.MaxPoints];
        private static readonly float[] EvalDistance = new float[VisionTargetLos.MaxPoints];
        private static readonly float[] EvalAngle = new float[VisionTargetLos.MaxPoints];
        private static readonly VisionCone[] EvalCone = new VisionCone[VisionTargetLos.MaxPoints];

        /// <summary>
        /// Does an eye at <paramref name="eye"/> looking along <paramref name="rotation"/>, with the cones of <paramref name="profile"/>,
        /// see <paramref name="target"/>? Runs now on the main thread: the cone test and one <c>Physics.Raycast</c> per point (more past
        /// see-through blockers), with the same hit rules and clarity as the scanned viewers. For occasional calls (a flashlight, a scanner,
        /// a security camera, "does the player see this AI"); anything every frame or in numbers should be a <see cref="VisionViewer"/>.
        /// Factions are not filtered. Returns <see cref="VisibleTarget.Visible"/>; <paramref name="result"/> is filled either way.
        /// <paramref name="model"/> null = <see cref="DefaultClarityModel"/>. Stealth zones count (design 7.0): <paramref name="ignoreOwnStealthZones"/> skips the zones the eye is inside. When light is active (<see cref="LightActive"/>) the light on
        /// the target is measured now too (shadow rays with <c>Physics.Raycast</c>, from the visible points).
        /// </summary>
        public bool Evaluate(Vector3 eye, Quaternion rotation, VisionConeProfile profile, VisionTarget target, out VisibleTarget result,
            IClarityModel model = null, bool ignoreOwnStealthZones = true)
        {
            result = default;
            if (profile == null || target == null)
                return false;

            ViewerData viewer = ViewerData.Make(profile, eye, rotation, 0UL, -1);
            int mask = viewer.RayMask;
            uint visible = 0u;
            uint tested = 0u;
            int points = math.min(target.PointCount, VisionTargetLos.MaxPoints);
            for (int i = 0; i < points; i++)
            {
                EvalTransmission[i] = 0f;
                EvalBlocker[i] = null;
                EvalDistance[i] = 0f;
                EvalAngle[i] = 0f;
                EvalCone[i] = VisionCone.None;
            }

            if (target.Visibility > 0f)
            {
                for (int i = 0; i < points; i++)
                {
                    if (!target.TryGetPoint(i, out Vector3 position, out _))
                        continue;

                    VisionCone cone = VisionConeMath.Classify(in viewer, position, out float distance, out float angle);
                    if (cone == VisionCone.None)
                        continue;

                    tested |= 1u << i;
                    EvalDistance[i] = distance;
                    EvalAngle[i] = angle;
                    EvalCone[i] = cone;
                    if (CastPoint(eye, position, mask, target, out float transmission, out Collider blocker))
                    {
                        visible |= 1u << i;
                        EvalTransmission[i] = transmission;
                    }
                    else
                    {
                        EvalBlocker[i] = blocker;
                    }
                }
            }

            // Light: measured now with Physics.Raycast from the visible points (nothing is cached, nothing waits).
            ClarityLight light = ClarityLight.None;
            if (visible != 0u)
            {
                VisionLightPlan plan = MeasureLightNow(target, visible, false);
                if (plan != null)
                {
                    light = new ClarityLight(true, plan.Illuminance, LightFactorFor(plan.Illuminance, profile.LightSensitivity));
                    ReleaseSyncPlan(plan);
                }
            }

            float[] stealth = ResolveStealth(eye, ignoreOwnStealthZones, target, visible, EvalDistance, true);
            var input = new ClarityInput(profile, target, visible, tested, Now, EvalTransmission, EvalBlocker, EvalDistance, EvalAngle, EvalCone, in light, stealth);
            ClarityFactors factors = (model ?? DefaultModel).Compute(in input);
            result = VisibleTarget.Make(in input, in factors);
            return result.Visible;
        }

        private static readonly IClarityModel DefaultModel = new DefaultClarityModel();

        /// <summary>One point: rays from the eye, continued past see-through blockers, judged by <see cref="JudgeRay"/>.</summary>
        private bool CastPoint(Vector3 eye, Vector3 position, int mask, VisionTarget target, out float transmission, out Collider blocker) =>
            TracePoint(eye, position, mask, target, null, null, out transmission, out blocker, out _);

        /// <summary>
        /// <see cref="CastPoint"/> that also reports where the ray ended (<paramref name="end"/>: the point when seen, the hit point of the
        /// blocker when not) and, when <paramref name="path"/> is given, the polyline it followed (the eye, the start of every follow-up ray
        /// past a see-through blocker, then the end). Used by Explain and the debug lines (off the hot path); <paramref name="ownTarget"/> is
        /// the viewer's own target (its colliders are looked through), null for none.
        /// </summary>
        internal bool TracePoint(Vector3 eye, Vector3 position, int mask, VisionTarget target, VisionTarget ownTarget,
            List<Vector3> path, out float transmission, out Collider blocker, out Vector3 end)
        {
            Vector3 origin = eye;
            transmission = 1f;
            blocker = null;
            end = position;
            path?.Add(origin);
            int hops = 0;
            int selfPasses = 0;
            for (int guard = 0; guard < 64; guard++)
            {
                Vector3 delta = position - origin;
                float distance = delta.magnitude;
                RaycastHit hit = default; // colliderInstanceID 0 = nothing hit
                if (distance > HopStep)
                    Physics.Raycast(origin, delta / distance, out hit, math.max(distance, 1e-3f), mask, QueryTriggerInteraction.Ignore);

                RayJudgement judgement = JudgeRay(target, ownTarget, position, origin, transmission, hops, selfPasses, in hit, distance);
                switch (judgement.Verdict)
                {
                    case RayVerdict.Visible:
                        transmission = judgement.Transmission;
                        end = position;
                        path?.Add(position);
                        return true;
                    case RayVerdict.Blocked:
                        transmission = 0f;
                        blocker = judgement.Blocker;
                        end = hit.point;
                        path?.Add(hit.point);
                        return false;
                }

                transmission = judgement.Transmission;
                origin = judgement.Next;
                path?.Add(origin);
                hops = judgement.Hops;
                selfPasses = judgement.SelfPasses;
            }

            transmission = 0f;
            end = origin;
            return false;
        }

        /// <summary>
        /// Fills <paramref name="results"/> (cleared first, no allocation once it has room) with the viewers that see <paramref name="target"/>
        /// in their latest completed scan (witness checks). Returns how many.
        /// </summary>
        public int WhoSees(VisionTarget target, List<VisionViewer> results)
        {
            results.Clear();
            if (target == null)
                return 0;

            IReadOnlyList<VisionViewer> viewers = VisionViewer.All;
            for (int i = 0; i < viewers.Count; i++)
            {
                VisionViewer viewer = viewers[i];
                if (viewer != null && viewer.TryGetVisible(target, out _))
                    results.Add(viewer);
            }

            return results.Count;
        }
    }
}
