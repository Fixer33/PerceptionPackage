using System;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// How clearly a viewer sees a target (design 7.0), broken into factors. <see cref="Total"/> is what <see cref="VisibleTarget.Clarity"/>
    /// reports; the others are for debugging and for games that want one term (a meter that fills with distance and angle separately).
    /// A model that does not know a factor leaves it at 1.
    /// </summary>
    [Serializable]
    public struct ClarityFactors
    {
        /// <summary>Visible parts: the weights of the seen points / the target's total weight (transmission is a separate factor).</summary>
        public float Parts;

        /// <summary>1 up close (<see cref="VisionConeProfile.FullClarityDistance"/>), falling linearly to 0 at the cone's radius.</summary>
        public float Distance;

        /// <summary>1 in the main cone, <see cref="VisionConeProfile.PeripheralFactor"/> in the peripheral one.</summary>
        public float Cone;

        /// <summary>
        /// How much of the view gets through see-through blockers (glass, foliage): the weight-averaged transmission of the visible points
        /// (1 = clear view). Parts x Transmission = the weights of the seen points, each times its transmission, over the total weight.
        /// </summary>
        public float Transmission;

        /// <summary>The target's <see cref="VisionTarget.Visibility"/>.</summary>
        public float Visibility;

        /// <summary>
        /// How well lit the target is (design 8): 1 = fully lit (or light is not sampled), down to <see cref="VisionWorld.DarkFactor"/> in
        /// total darkness; closer than the full clarity distance the darkness counts only half (see <see cref="DefaultClarityModel.CloseRangeLightBlend"/>).
        /// </summary>
        public float Light;

        /// <summary>
        /// How much the stealth zones the target stands in (tall grass, a bush) let through: the weight-averaged factor of the visible points
        /// (a point in no zone counts 1). 1 = no zone (or no effect: too close, or the viewer is in the same zone).
        /// </summary>
        public float StealthZone;

        /// <summary>The product of the factors, 0..1 (what the model decided; a custom model may combine them differently).</summary>
        public float Total;

        /// <summary>Every factor 1 (a starting point for a model).</summary>
        public static ClarityFactors One => new()
        {
            Parts = 1f, Distance = 1f, Cone = 1f, Transmission = 1f, Visibility = 1f, Light = 1f, StealthZone = 1f, Total = 1f,
        };

        /// <summary>Every factor 1 except the total and the parts: nothing is seen.</summary>
        public static ClarityFactors Unseen
        {
            get
            {
                ClarityFactors factors = One;
                factors.Parts = 0f;
                factors.Total = 0f;
                return factors;
            }
        }

        /// <summary>Parts x distance x cone x transmission x visibility x light x stealth zone.</summary>
        public float Product() => Parts * Distance * Cone * Transmission * Visibility * Light * StealthZone;
    }

    /// <summary>
    /// The light on a target as a clarity model sees it (design 8): the illuminance the world measured (shared by every viewer) and the
    /// factor the world's curve makes of it for this viewer's profile (<see cref="VisionConeProfile.LightSensitivity"/> applied).
    /// <see cref="Known"/> false = light is not sampled (the world is fully lit, or no sampler): the factor is 1.
    /// </summary>
    public readonly struct ClarityLight
    {
        public ClarityLight(bool known, float illuminance, float factor)
        {
            Known = known;
            Illuminance = illuminance;
            Factor = factor;
        }

        /// <summary>No light data: fully lit.</summary>
        public static ClarityLight None => new(false, -1f, 1f);

        public bool Known { get; }

        /// <summary>The illuminance measured at the target (lights + baked light, floored by the ambient level); -1 when not known.</summary>
        public float Illuminance { get; }

        /// <summary>0..1 from the world's curve: <see cref="VisionWorld.DarkFactor"/> in darkness, 1 at <see cref="VisionWorld.FullLightLevel"/> and above.</summary>
        public float Factor { get; }
    }

    /// <summary>
    /// What a clarity model reads: the target, the profile and, per point of the target, the line-of-sight result and the cone data of the
    /// scan. A view into the viewer's result (or the scratch of <see cref="VisionWorld.Evaluate"/>): valid during the call only.
    /// </summary>
    public readonly struct ClarityInput
    {
        private readonly float[] _transmission;
        private readonly UnityEngine.Collider[] _blocker;
        private readonly float[] _distance;
        private readonly float[] _angle;
        private readonly VisionCone[] _cone;
        private readonly ClarityLight _light;
        private readonly float[] _stealth;

        internal ClarityInput(VisionConeProfile profile, VisionTarget target, uint visibleMask, uint testedMask, float time,
            float[] transmission, UnityEngine.Collider[] blocker, float[] distance, float[] angle, VisionCone[] cone, in ClarityLight light,
            float[] stealth = null)
        {
            Profile = profile;
            Target = target;
            VisibleMask = visibleMask;
            TestedMask = testedMask;
            Time = time;
            _transmission = transmission;
            _blocker = blocker;
            _distance = distance;
            _angle = angle;
            _cone = cone;
            _light = light;
            _stealth = stealth;
            BestPoint = -1;
            BestPoint = FindBestPoint(this);
        }

        public VisionConeProfile Profile { get; }
        public VisionTarget Target { get; }

        /// <summary>The light on the target was measured (the world samples light and the target has been lit at least once).</summary>
        public bool LightKnown => _light.Known;

        /// <summary>The target's illuminance (-1 when <see cref="LightKnown"/> is false): the same for every viewer.</summary>
        public float Illuminance => _light.Known ? _light.Illuminance : -1f;

        /// <summary>The factor the world's light curve gives for this viewer's profile (1 when light is not known), before the close-range rule.</summary>
        public float LightFactor => _light.Known ? _light.Factor : 1f;

        /// <summary>Stealth zones around the target's visible points were looked up (there are zones in the world): <see cref="GetStealth"/> is meaningful.</summary>
        public bool StealthKnown => _stealth != null;

        /// <summary>
        /// The stealth zone factor of a visible point for this viewer (1 = no zone, or the zone does not apply: the viewer is close, or in the
        /// same zone). 1 for a point that is not visible or when no zones exist.
        /// </summary>
        public float GetStealth(int point) => _stealth != null && (uint)point < (uint)_stealth.Length ? _stealth[point] : 1f;

        /// <summary>Bit i set = point i has a clear (or see-through) line to the eye.</summary>
        public uint VisibleMask { get; }

        /// <summary>Bit i set = point i was in a cone and its ray was cast.</summary>
        public uint TestedMask { get; }

        /// <summary>World time of the scan.</summary>
        public float Time { get; }

        /// <summary>
        /// The visible point that is seen best (the highest of its distance factor x cone factor), -1 when no point is visible. The distance,
        /// the angle and the cone <see cref="VisibleTarget"/> reports are this point's.
        /// </summary>
        public int BestPoint { get; }

        public int PointCount => Target != null ? Math.Min(Target.PointCount, VisionTargetLos.MaxPoints) : 0;

        public bool IsVisible(int point) => (uint)point < VisionTargetLos.MaxPoints && (VisibleMask & (1u << point)) != 0u;

        /// <summary>The line-of-sight result and cone data of a point (untested and invisible for an index out of range).</summary>
        public VisionPointResult GetPoint(int point)
        {
            if ((uint)point >= VisionTargetLos.MaxPoints || _transmission == null)
                return default;

            uint bit = 1u << point;
            if ((TestedMask & bit) == 0u)
                return default; // the arrays are pooled: an untested point holds what an older scan left there

            return new VisionPointResult(true, (VisibleMask & bit) != 0u, _transmission[point], _blocker[point],
                _distance[point], _angle[point], _cone[point]);
        }

        /// <summary>The weight of a point (0 when its transform is gone).</summary>
        public float GetWeight(int point) => Target != null ? Target.GetPointWeight(point) : 0f;

        private static int FindBestPoint(in ClarityInput input)
        {
            int best = -1;
            float bestScore = -1f;
            int count = input.PointCount;
            for (int i = 0; i < count; i++)
            {
                if (!input.IsVisible(i))
                    continue;

                VisionCone cone = input._cone[i];
                float score = DefaultClarityModel.DistanceFactor(input.Profile, input._distance[i], cone) * DefaultClarityModel.ConeFactor(input.Profile, cone);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = i;
                }
            }

            return best;
        }
    }

    /// <summary>
    /// Works out the clarity of a target for a viewer from the line-of-sight result (design 7.0). Set on a viewer
    /// (<see cref="VisionViewer.ClarityModel"/>) or pass to <see cref="VisionWorld.Evaluate"/>. Called on the main thread once per seen
    /// target per scan: do not allocate.
    /// </summary>
    public interface IClarityModel
    {
        ClarityFactors Compute(in ClarityInput input);
    }

    /// <summary>
    /// Clarity = visible parts x transmission x distance x cone x visibility x light x stealth zones (design 7.0, 8). Parts: the weights of the visible
    /// points over the target's total weight. Transmission: the weight-averaged transmission of the visible points. Distance and cone: the
    /// best visible point's. Light: the world's light factor for the target (<see cref="ClarityInput.LightFactor"/>), moved toward 1 up
    /// close (the close-range rule, see <see cref="CloseRangeLight"/>). Stealth zone: the weight-averaged <see cref="ClarityInput.GetStealth"/> of
    /// the visible points (a head out of the grass is partly hidden).
    /// </summary>
    [Serializable]
    public sealed class DefaultClarityModel : IClarityModel
    {
        /// <summary>Within <see cref="VisionConeProfile.FullClarityDistance"/> the light factor is lerped this far toward 1 (dark but in your face = still seen).</summary>
        public const float CloseRangeLightBlend = 0.5f;

        /// <summary>The close-range blend fades out linearly over this many times the full clarity distance past it (no cliff at the edge).</summary>
        public const float CloseRangeFade = 1f;

        public ClarityFactors Compute(in ClarityInput input)
        {
            ClarityFactors factors = ClarityFactors.Unseen;
            VisionTarget target = input.Target;
            if (target == null || input.Profile == null || input.BestPoint < 0)
                return factors;

            float totalWeight = target.TotalWeight;
            if (totalWeight <= 0f)
                return factors;

            float visibleWeight = 0f;
            float transmitted = 0f;
            float stealth = 0f;
            int count = input.PointCount;
            for (int i = 0; i < count; i++)
            {
                if (!input.IsVisible(i))
                    continue;

                float weight = input.GetWeight(i);
                visibleWeight += weight;
                transmitted += weight * input.GetPoint(i).Transmission;
                stealth += weight * input.GetStealth(i);
            }

            VisionPointResult best = input.GetPoint(input.BestPoint);
            factors.Parts = Mathf.Clamp01(visibleWeight / totalWeight);
            factors.Transmission = visibleWeight > 0f ? Mathf.Clamp01(transmitted / visibleWeight) : 1f;
            factors.Distance = DistanceFactor(input.Profile, best.Distance, best.Cone);
            factors.Cone = ConeFactor(input.Profile, best.Cone);
            factors.Visibility = Mathf.Clamp01(target.Visibility);
            factors.Light = CloseRangeLight(input.LightFactor, best.Distance, input.Profile.FullClarityDistance);
            factors.StealthZone = visibleWeight > 0f ? Mathf.Clamp01(stealth / visibleWeight) : 1f;
            factors.Total = Mathf.Clamp01(factors.Product());
            return factors;
        }

        /// <summary>
        /// The close-range rule of light: the light factor moved <see cref="CloseRangeLightBlend"/> (50 %) of the way to 1 when the target is
        /// within <paramref name="fullClarityDistance"/>, the blend fading linearly to 0 over <see cref="CloseRangeFade"/> times that distance
        /// past it. So a target in total darkness 1 m away still has about 0.58 of the clarity it would have lit, one 10 m away 0.15.
        /// </summary>
        public static float CloseRangeLight(float lightFactor, float distance, float fullClarityDistance)
        {
            if (fullClarityDistance <= 0f)
                return lightFactor;

            float fade = Mathf.Clamp01(1f - (distance - fullClarityDistance) / (fullClarityDistance * CloseRangeFade));
            return Mathf.Lerp(lightFactor, 1f, CloseRangeLightBlend * fade);
        }

        /// <summary>1 up to <see cref="VisionConeProfile.FullClarityDistance"/>, then linearly down to 0 at the radius of the cone the point is in.</summary>
        public static float DistanceFactor(VisionConeProfile profile, float distance, VisionCone cone)
        {
            if (profile == null || cone == VisionCone.None)
                return 0f;

            float full = profile.FullClarityDistance;
            if (distance <= full)
                return 1f;

            float radius = cone == VisionCone.Main ? profile.MainRadius : profile.PeripheralRadius;
            if (radius <= full)
                return 0f;
            return Mathf.Clamp01(1f - (distance - full) / (radius - full));
        }

        /// <summary>1 in the main cone, <see cref="VisionConeProfile.PeripheralFactor"/> in the peripheral one.</summary>
        public static float ConeFactor(VisionConeProfile profile, VisionCone cone)
        {
            if (profile == null || cone == VisionCone.None)
                return 0f;
            return cone == VisionCone.Main ? 1f : profile.PeripheralFactor;
        }
    }
}
