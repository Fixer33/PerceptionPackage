using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>What one light did to a target (<see cref="VisionLightContribution.State"/>).</summary>
    public enum LightContributionState
    {
        /// <summary>Reaches the target (a clear or see-through ray from a sampled point to the light).</summary>
        Lit,

        /// <summary>In range, but every shadow ray was blocked (a wall, a roof).</summary>
        Shadowed,

        /// <summary>Too far, outside the spot cone, or too weak to count at the sampled points.</summary>
        OutOfRange,

        /// <summary>The light's logical <see cref="PerceptionLight.IsOn"/> is false.</summary>
        Off,
    }

    /// <summary>One light's share of a target's illuminance, averaged over the sampled points by their weights.</summary>
    public struct VisionLightContribution
    {
        public PerceptionLight Light;
        public LightContributionState State;

        /// <summary>What this light adds to the target's illuminance (after shadows and see-through blockers).</summary>
        public float Contribution;

        /// <summary>What it would add with nothing in the way.</summary>
        public float Unshadowed;
    }

    /// <summary>One sample a sampler asked for: light x sampled point, the analytic value and (once the shadow ray is done) the share that gets through.</summary>
    public readonly struct VisionLightSample
    {
        public VisionLightSample(PerceptionLight light, int point, float unshadowed, float transmission)
        {
            Light = light;
            Point = point;
            Unshadowed = unshadowed;
            Transmission = transmission;
        }

        public PerceptionLight Light { get; }

        /// <summary>Index among the plan's sampled points (<see cref="VisionLightPlan.GetPointPosition"/>).</summary>
        public int Point { get; }

        /// <summary>The light's illuminance at the point with nothing in the way.</summary>
        public float Unshadowed { get; }

        /// <summary>1 = no shadow ray or a clear one, between 0 and 1 = through see-through blockers (glass), 0 = blocked.</summary>
        public float Transmission { get; }
    }

    /// <summary>One shadow ray of a plan, for debugging: from a sampled point toward a light, where it ended and whether the light got through.</summary>
    public readonly struct VisionLightRayInfo
    {
        public VisionLightRayInfo(PerceptionLight light, int point, Vector3 from, Vector3 to, float transmission)
        {
            Light = light;
            Point = point;
            From = from;
            To = to;
            Transmission = transmission;
        }

        public PerceptionLight Light { get; }
        public int Point { get; }
        public Vector3 From { get; }

        /// <summary>Where the ray ended: the light (or the end of its range for the sun) when it got through, the blocker's hit point when not.</summary>
        public Vector3 To { get; }

        public float Transmission { get; }

        /// <summary>The light got through (possibly dimmed by see-through blockers).</summary>
        public bool Lit => Transmission > 0f;
    }

    /// <summary>
    /// How the vision world measures the light on a target (design 8). The world picks the sampled points, calls <see cref="Begin"/> on the
    /// main thread (the sampler adds its samples and shadow rays to the plan), casts the shadow rays in its <c>RaycastCommand</c> batches
    /// (or with <c>Physics.Raycast</c> for synchronous queries), and calls <see cref="Finish"/> once they are all resolved. Called per
    /// target per refresh, on the main thread: do not allocate once warmed up.
    /// </summary>
    public interface ILightSampler
    {
        /// <summary>Adds the samples (<see cref="VisionLightPlan.AddSample"/>) and sets <see cref="VisionLightPlan.Probe"/>.</summary>
        void Begin(VisionLightPlan plan);

        /// <summary>
        /// All rays are resolved: returns the target's illuminance from lights and baked light (before the world's ambient floor) and fills
        /// <see cref="VisionLightPlan.Direct"/> and <see cref="VisionLightPlan.Contributions"/>.
        /// </summary>
        float Finish(VisionLightPlan plan);
    }

    /// <summary>
    /// The measuring of the light on one target: the sampled points (at most <see cref="MaxPoints"/>, the heaviest of the target's visible
    /// points), the samples and their shadow rays. Pooled by the world; valid during <see cref="ILightSampler.Begin"/> and
    /// <see cref="ILightSampler.Finish"/> only.
    /// </summary>
    public sealed class VisionLightPlan
    {
        /// <summary>Points per target that are sampled for light: bounds the shadow rays (points x lights per point).</summary>
        public const int MaxPoints = 3;

        private struct PlanRay
        {
            public PerceptionLight Light;
            public int Point;
            public Vector3 From;
            public Vector3 Origin;
            public Vector3 End;
            public Vector3 Stop;
            public int Mask;
            public float Transmission;
            public int Hops;
            public int SelfPasses;
            public bool Done;
        }

        private struct PlanSample
        {
            public PerceptionLight Light;
            public int Point;
            public float Unshadowed;
            public int Ray;
        }

        private static readonly Stack<VisionLightPlan> Pool = new();

        private readonly Vector3[] _positions = new Vector3[MaxPoints];
        private readonly float[] _weights = new float[MaxPoints];
        private readonly int[] _indices = new int[MaxPoints];
        private readonly List<PlanSample> _samples = new(16);
        private readonly List<PlanRay> _rays = new(16);
        private readonly List<VisionLightContribution> _skipped = new(8);

        /// <summary>The contributions <see cref="ILightSampler.Finish"/> fills: one per light that was lit or shadowed (all lights when <see cref="Detailed"/>).</summary>
        public readonly List<VisionLightContribution> Contributions = new(8);

        public VisionWorld World { get; private set; }
        public VisionTarget Target { get; private set; }

        /// <summary>World time the plan was made.</summary>
        public float Time { get; private set; }

        /// <summary>The caller wants every light listed, also the ones that are off or out of range (Explain, debug lines).</summary>
        public bool Detailed { get; internal set; }

        public int PointCount { get; private set; }

        /// <summary>Sum of the weights of the sampled points.</summary>
        public float TotalWeight { get; private set; }

        /// <summary>Illuminance of baked light at the target (light probes, already scaled): the sampler sets it in <see cref="ILightSampler.Begin"/>.</summary>
        public float Probe { get; set; }

        /// <summary>Illuminance from the lights alone: the sampler sets it in <see cref="ILightSampler.Finish"/>.</summary>
        public float Direct { get; set; }

        public int SampleCount => _samples.Count;
        public int RayCount => _rays.Count;

        internal int Generation;
        internal int Version;
        internal ILightSampler Sampler;

        /// <summary>Shadow rays not resolved yet (queued, or in a batch in flight).</summary>
        internal int Unresolved;

        /// <summary>The final illuminance the world worked out (after the ambient floor); set by the world.</summary>
        internal float Illuminance;

        public Vector3 GetPointPosition(int point) => _positions[point];
        public float GetPointWeight(int point) => _weights[point];

        /// <summary>Index of a sampled point in the target's points (<see cref="VisionTarget.TryGetPoint"/>).</summary>
        public int GetPointIndex(int point) => _indices[point];

        public VisionLightSample GetSample(int index)
        {
            PlanSample sample = _samples[index];
            float transmission = sample.Ray < 0 ? 1f : (_rays[sample.Ray].Done ? Mathf.Clamp01(_rays[sample.Ray].Transmission) : 0f);
            return new VisionLightSample(sample.Light, sample.Point, sample.Unshadowed, transmission);
        }

        public VisionLightRayInfo GetRay(int index)
        {
            PlanRay ray = _rays[index];
            return new VisionLightRayInfo(ray.Light, ray.Point, ray.From, ray.Done ? ray.Stop : ray.End, ray.Done ? Mathf.Clamp01(ray.Transmission) : 0f);
        }

        /// <summary>
        /// Adds one light x point sample. With <paramref name="shadowRay"/> a ray goes from the point to <paramref name="rayTo"/> on
        /// <paramref name="layerMask"/> (what blocks light: see-through materials pass it dimmed, the target's own colliders are ignored);
        /// without it the sample counts as unshadowed.
        /// </summary>
        public void AddSample(PerceptionLight light, int point, float unshadowed, bool shadowRay, Vector3 rayTo, int layerMask)
        {
            int rayIndex = -1;
            if (shadowRay)
            {
                rayIndex = _rays.Count;
                Vector3 from = _positions[point];
                _rays.Add(new PlanRay { Light = light, Point = point, From = from, Origin = from, End = rayTo, Stop = rayTo, Mask = layerMask, Transmission = 1f });
                Unresolved++;
            }

            _samples.Add(new PlanSample { Light = light, Point = point, Unshadowed = unshadowed, Ray = rayIndex });
        }

        /// <summary>Notes a light that gives nothing (off, out of range). Kept only when <see cref="Detailed"/>.</summary>
        public void AddSkipped(PerceptionLight light, LightContributionState state)
        {
            if (!Detailed || light == null)
                return;

            for (int i = 0; i < _skipped.Count; i++)
            {
                if (_skipped[i].Light == light)
                    return;
            }

            _skipped.Add(new VisionLightContribution { Light = light, State = state });
        }

        /// <summary>Adds the skipped lights that did not light anything to <see cref="Contributions"/> (a sampler calls it at the end of <see cref="ILightSampler.Finish"/>).</summary>
        public void AppendSkipped()
        {
            for (int i = 0; i < _skipped.Count; i++)
            {
                bool listed = false;
                for (int c = 0; c < Contributions.Count; c++)
                {
                    if (Contributions[c].Light == _skipped[i].Light)
                    {
                        listed = true;
                        break;
                    }
                }

                if (!listed)
                    Contributions.Add(_skipped[i]);
            }
        }

        // ---- the world's side ----------------------------------------------------------------------------------------------------------

        internal static VisionLightPlan Acquire(VisionWorld world, VisionTarget target, float time, ILightSampler sampler)
        {
            VisionLightPlan plan = Pool.Count > 0 ? Pool.Pop() : new VisionLightPlan();
            plan.World = world;
            plan.Target = target;
            plan.Time = time;
            plan.Sampler = sampler;
            plan.Version = PerceptionLight.StateVersion;
            plan.Detailed = false;
            plan.PointCount = 0;
            plan.TotalWeight = 0f;
            plan.Probe = 0f;
            plan.Direct = 0f;
            plan.Illuminance = 0f;
            plan.Unresolved = 0;
            plan._samples.Clear();
            plan._rays.Clear();
            plan._skipped.Clear();
            plan.Contributions.Clear();
            return plan;
        }

        internal static void Release(VisionLightPlan plan)
        {
            plan.Generation++;
            plan.World = null;
            plan.Target = null;
            plan.Sampler = null;
            Pool.Push(plan);
        }

        /// <summary>Adds a point to sample; when the plan is full the lightest sampled point is replaced if this one weighs more.</summary>
        internal void AddPoint(int index, Vector3 position, float weight)
        {
            if (PointCount < MaxPoints)
            {
                _indices[PointCount] = index;
                _positions[PointCount] = position;
                _weights[PointCount] = weight;
                PointCount++;
            }
            else
            {
                int lightest = 0;
                for (int i = 1; i < MaxPoints; i++)
                {
                    if (_weights[i] < _weights[lightest])
                        lightest = i;
                }

                if (weight <= _weights[lightest])
                    return;
                _indices[lightest] = index;
                _positions[lightest] = position;
                _weights[lightest] = weight;
            }
        }

        internal void SealPoints()
        {
            TotalWeight = 0f;
            for (int i = 0; i < PointCount; i++)
                TotalWeight += _weights[i];
            if (TotalWeight <= 0f)
                TotalWeight = 1f;
        }

        internal void GetRayState(int index, out Vector3 origin, out Vector3 end, out int mask, out float transmission, out int hops, out int selfPasses)
        {
            PlanRay ray = _rays[index];
            origin = ray.Origin;
            end = ray.End;
            mask = ray.Mask;
            transmission = ray.Transmission;
            hops = ray.Hops;
            selfPasses = ray.SelfPasses;
        }

        /// <summary>The ray goes on past a see-through blocker (or one of the target's own colliders), from <paramref name="origin"/>.</summary>
        internal void ContinueRay(int index, Vector3 origin, float transmission, int hops, int selfPasses)
        {
            PlanRay ray = _rays[index];
            ray.Origin = origin;
            ray.Transmission = transmission;
            ray.Hops = hops;
            ray.SelfPasses = selfPasses;
            _rays[index] = ray;
        }

        /// <summary>The ray is done: <paramref name="transmission"/> 0 = blocked at <paramref name="stop"/>, else it reached the light.</summary>
        internal void CompleteRay(int index, float transmission, Vector3 stop)
        {
            PlanRay ray = _rays[index];
            ray.Done = true;
            ray.Transmission = transmission;
            ray.Stop = stop;
            _rays[index] = ray;
        }
    }
}
