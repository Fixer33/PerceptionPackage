using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Fixer33.Perception.Vision
{
    /// <summary>One viewer of a batch, in the form the scan job reads: the eye pose, the cone thresholds precomputed, the filters.</summary>
    internal struct ViewerData
    {
        public float3 Eye;

        /// <summary>Takes a world direction into the eye's space (x right, y up, z forward).</summary>
        public quaternion InverseRotation;

        public float MainCos;
        public float MainRadiusSq;
        public float PeripheralCos;
        public float PeripheralRadiusSq;
        public float MaxRadiusSq;

        /// <summary>sin of the up / down limit: a direction passes when its eye-space y is within them.</summary>
        public float SinUp;

        public float SinDown;
        public ulong IgnoredMask;

        /// <summary>Non-zero: object targets are skipped (<see cref="VisionViewer.IgnoreObjects"/>).</summary>
        public byte IgnoreObjects;

        /// <summary>Non-zero: only objects with one of these category bits are scanned (0 = every category). A first cut only (ids above 64 pass): the results re-check with <see cref="VisionViewer.IgnoresObject"/>.</summary>
        public ulong ObjectCategoryMask;

        /// <summary>Index (in the batch) of the viewer's own target, which it never sees; -1 = none.</summary>
        public int SelfTarget;

        /// <summary>Layers the line-of-sight rays hit: the profile's blocking layers and target layers.</summary>
        public int RayMask;

        public static ViewerData Make(VisionConeProfile profile, float3 eye, quaternion rotation, ulong ignoredMask, int selfTarget,
            bool ignoreObjects = false, ulong objectCategoryMask = 0UL)
        {
            float main = profile.MainRadius;
            float peripheral = profile.PeripheralRadius;
            return new ViewerData
            {
                Eye = eye,
                InverseRotation = math.inverse(rotation),
                MainCos = CosOf(profile.MainHalfAngle),
                MainRadiusSq = main * main,
                PeripheralCos = CosOf(profile.PeripheralHalfAngle),
                PeripheralRadiusSq = peripheral * peripheral,
                MaxRadiusSq = math.max(main, peripheral) * math.max(main, peripheral),
                SinUp = SinOf(profile.UpAngle),
                SinDown = SinOf(profile.DownAngle),
                IgnoredMask = ignoredMask,
                IgnoreObjects = ignoreObjects ? (byte)1 : (byte)0,
                ObjectCategoryMask = objectCategoryMask,
                SelfTarget = selfTarget,
                RayMask = profile.BlockingLayers.value | profile.TargetLayers.value,
            };
        }

        // Limits at the extremes (180 degrees around, 90 up or down) must not reject a direction that float error puts a hair outside.
        private static float CosOf(float halfAngleDegrees) => halfAngleDegrees >= 180f ? -2f : math.cos(math.radians(halfAngleDegrees));

        private static float SinOf(float angleDegrees) => angleDegrees >= 90f ? 2f : math.sin(math.radians(angleDegrees));
    }

    internal static class VisionConeMath
    {
        /// <summary>
        /// The cone test of design 7.0: within the larger radius; vertical pitch relative to the eye within the up / down limits; then
        /// the main cone (angle and radius), else the peripheral cone. <paramref name="angle"/> is degrees between the eye's forward and the
        /// direction to the point. A point at the eye counts as straight ahead.
        /// </summary>
        public static VisionCone Classify(in ViewerData viewer, float3 point, out float distance, out float angle)
        {
            float3 offset = point - viewer.Eye;
            float distanceSq = math.lengthsq(offset);
            distance = math.sqrt(distanceSq);
            angle = 0f;
            if (distanceSq > viewer.MaxRadiusSq)
                return VisionCone.None;

            float3 local = distance > 1e-4f ? math.mul(viewer.InverseRotation, offset / distance) : new float3(0f, 0f, 1f);
            if (local.y > viewer.SinUp || local.y < -viewer.SinDown)
                return VisionCone.None;

            float cos = local.z;
            VisionCone cone;
            if (distanceSq <= viewer.MainRadiusSq && cos >= viewer.MainCos)
                cone = VisionCone.Main;
            else if (distanceSq <= viewer.PeripheralRadiusSq && cos >= viewer.PeripheralCos)
                cone = VisionCone.Peripheral;
            else
                return VisionCone.None;

            angle = math.degrees(math.acos(math.clamp(cos, -1f, 1f)));
            return cone;
        }
    }

    /// <summary>What the scan job needs to know of a target besides its faction: an object, and the mask bit of its category (0 = none).</summary>
    internal struct TargetKindData
    {
        public byte IsObject;
        public ulong CategoryBits;
    }

    /// <summary>One test point of a batch: where it is and which target it belongs to.</summary>
    internal struct PointData
    {
        public float3 Position;
        public int Target;

        /// <summary>Index in the target's <see cref="VisionTarget.Points"/>.</summary>
        public int Point;
    }

    /// <summary>
    /// Every viewer x every point in one parallel job (design 7.0), one viewer per index: skips its own target, ignored factions and the objects it does not notice, runs
    /// <see cref="VisionConeMath.Classify"/> and writes the points that are in a cone to its own slice of <see cref="Candidates"/>
    /// (<c>PointCount</c> entries per viewer), the number written to <see cref="Counts"/>.
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct VisionScanJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<ViewerData> Viewers;
        [ReadOnly] public NativeArray<PointData> Points;
        [ReadOnly] public NativeArray<ulong> TargetFactionBits;
        [ReadOnly] public NativeArray<TargetKindData> TargetKinds;
        [NativeDisableParallelForRestriction] public NativeArray<VisionCandidate> Candidates;
        public NativeArray<int> Counts;
        public int PointCount;

        public void Execute(int index)
        {
            ViewerData viewer = Viewers[index];
            long start = (long)index * PointCount;
            int count = 0;
            for (int i = 0; i < PointCount; i++)
            {
                PointData point = Points[i];
                if (point.Target == viewer.SelfTarget || (TargetFactionBits[point.Target] & viewer.IgnoredMask) != 0)
                    continue;

                TargetKindData kind = TargetKinds[point.Target];
                if (kind.IsObject != 0 && (viewer.IgnoreObjects != 0 || (viewer.ObjectCategoryMask != 0UL && (kind.CategoryBits & viewer.ObjectCategoryMask) == 0UL)))
                    continue;

                VisionCone cone = VisionConeMath.Classify(in viewer, point.Position, out float distance, out float angle);
                if (cone == VisionCone.None)
                    continue;

                Candidates[(int)(start + count++)] = new VisionCandidate
                {
                    Viewer = index,
                    Target = point.Target,
                    Point = point.Point,
                    Position = point.Position,
                    Distance = distance,
                    Angle = angle,
                    Cone = cone,
                };
            }

            Counts[index] = count;
        }
    }
}
