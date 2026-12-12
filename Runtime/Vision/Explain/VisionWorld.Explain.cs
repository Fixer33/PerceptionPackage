using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Debugging (design 7.0): why does this viewer see (or not see) that target. Allocates; off the hot path.
    public sealed partial class VisionWorld
    {
        private static readonly List<Vector3> ExplainPath = new();

        /// <summary>
        /// Explains what <paramref name="viewer"/> makes of <paramref name="target"/> now: the cone test is run fresh (eye pose, profile and
        /// factions as they are), the line-of-sight result and the clarity factors are those of the viewer's latest completed scan, and the ray
        /// of every point in a cone is traced again for its start, end and hop points. Allocates: for tools and tests, not for every frame.
        /// </summary>
        public VisionExplanation Explain(VisionViewer viewer, VisionTarget target)
        {
            var explanation = new VisionExplanation { Viewer = viewer, Target = target, Time = Now, Factors = ClarityFactors.Unseen };
            if (viewer == null || target == null)
            {
                explanation.Verdict = VisionVerdict.NotScanned;
                explanation.Points = new VisionPointExplanation[0];
                return explanation;
            }

            explanation.Kind = target.Kind;
            explanation.Category = target.Category;
            explanation.NoticeThreshold = target.NoticeThreshold;
            explanation.StateVersion = target.StateVersion;
            explanation.Noticed = viewer.HasNoticed(target);

            VisionConeProfile profile = viewer.Profile;
            int count = Mathf.Min(target.PointCount, VisionTargetLos.MaxPoints);
            var points = new List<VisionPointExplanation>(count);
            explanation.Points = null;

            VisionVerdict early = VisionVerdict.Seen;
            if (viewer.Self == target)
                early = VisionVerdict.Self;
            else if (viewer.Ignores(target.Faction))
                early = VisionVerdict.IgnoredFaction;
            else if (viewer.IgnoresObject(target))
                early = VisionVerdict.IgnoredObject;
            else if (target.Visibility <= 0f)
                early = VisionVerdict.Invisible;

            StealthZone.RefreshAll();
            viewer.TryGetRecord(target, out VisionLosRecord record);
            Vector3 eye = viewer.EyePosition;
            Quaternion rotation = viewer.EyeRotation;
            int mask = profile != null ? profile.BlockingLayers.value | profile.TargetLayers.value : 0;
            int inCone = 0;
            int inConeTested = 0;
            int heaviest = -1;
            float heaviestWeight = -1f;
            for (int i = 0; i < count; i++)
            {
                if (!target.TryGetPoint(i, out Vector3 position, out float weight))
                    continue;

                var point = new VisionPointExplanation { Index = i, Position = position, Weight = weight, Stealth = 1f };
                VisionVerdict classified = profile != null
                    ? ClassifyPoint(profile, eye, rotation, position, out point.Cone, out point.Distance, out point.Angle, out point.Pitch)
                    : VisionVerdict.OutOfCone;
                bool tested = record != null && (record.TestedMask & (1u << i)) != 0u;
                if (early != VisionVerdict.Seen)
                {
                    point.Verdict = early;
                }
                else if (classified != VisionVerdict.Seen)
                {
                    point.Verdict = classified;
                }
                else
                {
                    inCone++;
                    point.Tested = tested;
                    point.HasRay = true;
                    ExplainPath.Clear();
                    bool traced = TracePoint(eye, position, mask, target, viewer.Self, ExplainPath, out float traceTransmission,
                        out Collider traceBlocker, out Vector3 end);
                    point.RayStart = eye;
                    point.RayEnd = end;
                    point.HopPoints = ExplainPath.Count > 2 ? ExplainPath.GetRange(1, ExplainPath.Count - 2).ToArray() : System.Array.Empty<Vector3>();
                    if (tested)
                    {
                        inConeTested++;
                        point.Visible = (record.VisibleMask & (1u << i)) != 0u;
                        point.Transmission = point.Visible ? record.Transmission[i] : 0f;
                        point.Blocker = point.Visible ? null : record.Blocker[i];
                        point.Verdict = point.Visible ? VisionVerdict.Seen : VisionVerdict.Blocked;
                    }
                    else
                    {
                        point.Verdict = VisionVerdict.NotScanned;
                    }

                    if (!point.Visible && point.Blocker == null && !traced)
                        point.Blocker = traceBlocker;
                    if (!point.Visible && point.Blocker != null)
                        point.BlockerName = point.Blocker.name;
                }

                if (StealthZone.All.Count > 0)
                {
                    point.Stealth = DescribeStealth(eye, viewer.IgnoreOwnStealthZones, target, position, point.Distance, out point.StealthZones);
                    if (point.StealthZones.Length == 0)
                        point.StealthZones = null;
                }

                if (weight > heaviestWeight)
                {
                    heaviestWeight = weight;
                    heaviest = points.Count;
                }

                points.Add(point);
            }

            explanation.Points = points.ToArray();
            bool lightWaiting = false;
            explanation.Light = new VisionLightExplanation { Active = LightActive, Illuminance = -1f, Cached = -1f, Factor = 1f };
            if (record != null && profile != null)
            {
                ClarityLight cached = PeekLight(target, profile);
                lightWaiting = LightActive && record.VisibleMask != 0u && !cached.Known;
                float[] stealth = ResolveStealth(eye, viewer.IgnoreOwnStealthZones, target, record.VisibleMask, record.Distance, true);
                var input = new ClarityInput(profile, target, record.VisibleMask, record.TestedMask, record.Time, record.Transmission,
                    record.Blocker, record.Distance, record.Angle, record.Cone, in cached, stealth);
                explanation.Factors = viewer.ClarityModel.Compute(in input);
                explanation.VisibleMask = record.VisibleMask;
                explanation.ScanTime = record.Time;
                explanation.Light.Cached = cached.Known ? cached.Illuminance : -1f;
                if (LightActive && record.VisibleMask != 0u)
                    ExplainLight(explanation.Light, target, record.VisibleMask, profile);
            }

            if (early != VisionVerdict.Seen)
                explanation.Verdict = early;
            else if (inCone == 0)
                explanation.Verdict = heaviest >= 0 ? explanation.Points[heaviest].Verdict : VisionVerdict.OutOfCone;
            else if (record == null || inConeTested == 0)
                explanation.Verdict = VisionVerdict.NotScanned;
            else if (record.InFlight > 0 || lightWaiting)
                explanation.Verdict = VisionVerdict.Pending;
            else
                explanation.Verdict = explanation.Factors.Total > 0f ? VisionVerdict.Seen : VisionVerdict.Blocked;

            return explanation;
        }

        /// <summary>Measures the light on the target now (shadow rays with Physics.Raycast) and describes it: the illuminance, its parts and each light.</summary>
        private void ExplainLight(VisionLightExplanation light, VisionTarget target, uint visibleMask, VisionConeProfile profile)
        {
            VisionLightPlan plan = MeasureLightNow(target, visibleMask, true);
            if (plan == null)
                return;

            light.Illuminance = plan.Illuminance;
            light.Direct = plan.Direct;
            light.Probe = plan.Probe;
            light.Ambient = _ambientLevel;
            light.Factor = LightFactorFor(plan.Illuminance, profile.LightSensitivity);
            light.SampledPoints = plan.PointCount;
            light.Contributions = plan.Contributions.ToArray();
            ReleaseSyncPlan(plan);
        }

        /// <summary>
        /// The cone test of <see cref="VisionConeProfile.Classify"/> with the reason when the point is in neither cone. Returns
        /// <see cref="VisionVerdict.Seen"/> when it is in one (<paramref name="cone"/>), else why not.
        /// </summary>
        private static VisionVerdict ClassifyPoint(VisionConeProfile profile, Vector3 eye, Quaternion rotation, Vector3 point, out VisionCone cone,
            out float distance, out float angle, out float pitch)
        {
            Vector3 offset = point - eye;
            distance = offset.magnitude;
            Vector3 local = distance > 1e-4f ? Quaternion.Inverse(rotation) * (offset / distance) : Vector3.forward;
            pitch = Mathf.Asin(Mathf.Clamp(local.y, -1f, 1f)) * Mathf.Rad2Deg;
            angle = Mathf.Acos(Mathf.Clamp(local.z, -1f, 1f)) * Mathf.Rad2Deg;
            cone = profile.Classify(eye, rotation, point, out _, out _);
            if (cone != VisionCone.None)
                return VisionVerdict.Seen;

            if (distance > profile.MaxRadius)
                return VisionVerdict.OutOfRange;
            if (pitch > profile.UpAngle || pitch < -profile.DownAngle)
                return VisionVerdict.AboveOrBelowCone;
            return angle <= profile.MainHalfAngle || angle <= profile.PeripheralHalfAngle ? VisionVerdict.OutOfRange : VisionVerdict.OutOfCone;
        }
    }
}
