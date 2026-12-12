using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// The light a target has been measured with, cached on the target (design 8). One per target, shared by every viewer that sees it:
    /// light on a target does not depend on who looks.
    /// </summary>
    internal sealed class VisionLightState
    {
        public const int MaxStoredContributions = 8;

        /// <summary>A measurement has completed at least once.</summary>
        public bool HasResult;

        /// <summary>Lights + probe, floored by the world's ambient level.</summary>
        public float Illuminance;

        public float Direct;
        public float Probe;

        /// <summary>World time of the measurement and the <see cref="PerceptionLight.StateVersion"/> it saw.</summary>
        public float Time;

        public int Version;

        /// <summary>The measurement in flight (its shadow rays are in the world's queue); null when none.</summary>
        public VisionLightPlan Plan;

        /// <summary>The world's request cycle this target was last asked for, and the union of the visible points of the viewers that asked.</summary>
        public int RequestCycle;

        public uint WantedMask;

        /// <summary>Viewers that hold a first sighting back until this target has a light value.</summary>
        public readonly List<VisionViewer> Waiters = new(4);

        public readonly VisionLightContribution[] Contributions = new VisionLightContribution[MaxStoredContributions];
        public int ContributionCount;

        // The probe cache: refreshed when the target moved or the value got old.
        public bool HasProbe;
        public Vector3 ProbePosition;
        public float ProbeTime;
        public float ProbeLuminance;
    }

    /// <summary>
    /// The default light sampler (design 8): the registered <see cref="PerceptionLight"/>s plus baked light from the light probes. For each
    /// sampled point of a target (at most 3, the heaviest visible ones) it works out every light's analytic illuminance (range falloff,
    /// spot cone), keeps the strongest <see cref="MaxLightsPerPoint"/> and sends a shadow ray from the point to each; see-through
    /// materials dim the light, other blockers and the target's own colliders are ignored / blocking as in line of sight. Directional lights
    /// cast their ray along <c>-direction</c>, <see cref="DirectionalRayLength"/> long. Baked light: <c>LightProbes.GetInterpolatedProbe</c>
    /// at the target (main thread), cached until the target moves <see cref="ProbeRefreshDistance"/> or <see cref="ProbeRefreshSeconds"/>
    /// pass, luminance of the L0 term times <see cref="ProbeScale"/>. Reads <see cref="PerceptionLight.IsOn"/>, never <c>Light.enabled</c>.
    /// </summary>
    [Serializable]
    public sealed class AnalyticLightSampler : ILightSampler
    {
        private const float Epsilon = 1e-4f;
        private const int ScratchSize = 16;

        [Tooltip("Strongest lights kept per sampled point; each gets one shadow ray. Weaker ones are ignored (bounds the rays: points x lights).")]
        [SerializeField, Range(1, ScratchSize)] private int _maxLightsPerPoint = 4;

        [Tooltip("Layers that cast shadows (walls, roofs, doors). Normally the same as the viewers' blocking layers. The target's own colliders never shadow it.")]
        [SerializeField] private LayerMask _blockingLayers = 1;

        [Tooltip("Metres a directional light's (the sun's) shadow ray reaches toward the sky.")]
        [SerializeField, Min(1f)] private float _directionalRayLength = 200f;

        [Tooltip("Metres before the light the shadow ray stops, so a lamp sitting in its ceiling or fixture does not shadow itself.")]
        [SerializeField, Min(0f)] private float _rayEndMargin = 0.1f;

        [Tooltip("Baked light: multiplier of the light probe luminance (0 = ignore light probes). Only used when the scene has baked probes.")]
        [SerializeField, Min(0f)] private float _probeScale = 1f;

        [Tooltip("Baked light: the probe is sampled again when the target moved farther than this (m)...")]
        [SerializeField, Min(0f)] private float _probeRefreshDistance = 0.5f;

        [Tooltip("...or when its value is older than this (s).")]
        [SerializeField, Min(0f)] private float _probeRefreshSeconds = 2f;

        [NonSerialized] private PerceptionLight[] _topLight;
        [NonSerialized] private float[] _topValue;

        public int MaxLightsPerPoint { get => _maxLightsPerPoint; set => _maxLightsPerPoint = Mathf.Clamp(value, 1, ScratchSize); }
        public LayerMask BlockingLayers { get => _blockingLayers; set => _blockingLayers = value; }
        public float DirectionalRayLength { get => _directionalRayLength; set => _directionalRayLength = Mathf.Max(1f, value); }
        public float RayEndMargin { get => _rayEndMargin; set => _rayEndMargin = Mathf.Max(0f, value); }
        public float ProbeScale { get => _probeScale; set => _probeScale = Mathf.Max(0f, value); }
        public float ProbeRefreshDistance { get => _probeRefreshDistance; set => _probeRefreshDistance = Mathf.Max(0f, value); }
        public float ProbeRefreshSeconds { get => _probeRefreshSeconds; set => _probeRefreshSeconds = Mathf.Max(0f, value); }

        public void Begin(VisionLightPlan plan)
        {
            _topLight ??= new PerceptionLight[ScratchSize];
            _topValue ??= new float[ScratchSize];
            IReadOnlyList<PerceptionLight> lights = PerceptionLight.All;
            int keep = Mathf.Clamp(_maxLightsPerPoint, 1, ScratchSize);
            int mask = _blockingLayers.value;
            for (int p = 0; p < plan.PointCount; p++)
            {
                Vector3 position = plan.GetPointPosition(p);
                int top = 0;
                for (int i = 0; i < lights.Count; i++)
                {
                    PerceptionLight light = lights[i];
                    if (light == null)
                        continue;

                    if (!light.IsOn)
                    {
                        plan.AddSkipped(light, LightContributionState.Off);
                        continue;
                    }

                    float value = light.IlluminanceAt(position);
                    if (value <= Epsilon)
                    {
                        plan.AddSkipped(light, LightContributionState.OutOfRange);
                        continue;
                    }

                    top = Insert(light, value, top, keep);
                }

                for (int t = 0; t < top; t++)
                {
                    PerceptionLight light = _topLight[t];
                    Vector3 to = default;
                    bool ray = light.CastsShadows && TryShadowRay(light, position, out to);
                    plan.AddSample(light, p, _topValue[t], ray, to, mask);
                    _topLight[t] = null;
                }
            }

            plan.Probe = SampleProbe(plan);
        }

        /// <summary>Puts a light into the sorted (strongest first) scratch arrays of at most <paramref name="keep"/> entries; returns the new count.</summary>
        private int Insert(PerceptionLight light, float value, int count, int keep)
        {
            int at = count;
            while (at > 0 && _topValue[at - 1] < value)
                at--;
            if (at >= keep)
                return count;

            int last = Math.Min(count, keep - 1);
            for (int i = last; i > at; i--)
            {
                _topLight[i] = _topLight[i - 1];
                _topValue[i] = _topValue[i - 1];
            }

            _topLight[at] = light;
            _topValue[at] = value;
            return Math.Min(count + 1, keep);
        }

        /// <summary>Where a light's shadow ray from <paramref name="point"/> ends; false when the light is on top of the point (nothing can shadow it).</summary>
        private bool TryShadowRay(PerceptionLight light, Vector3 point, out Vector3 to)
        {
            if (light.Type == PerceptionLightType.Directional)
            {
                to = point - light.Direction * _directionalRayLength;
                return true;
            }

            Vector3 lightPosition = light.Position;
            Vector3 offset = lightPosition - point;
            float distance = offset.magnitude;
            if (distance <= _rayEndMargin + 0.02f)
            {
                to = lightPosition;
                return false;
            }

            to = lightPosition - offset / distance * _rayEndMargin;
            return true;
        }

        public float Finish(VisionLightPlan plan)
        {
            float total = plan.TotalWeight;
            float direct = 0f;
            List<VisionLightContribution> contributions = plan.Contributions;
            for (int i = 0; i < plan.SampleCount; i++)
            {
                VisionLightSample sample = plan.GetSample(i);
                float share = plan.GetPointWeight(sample.Point) / total;
                float lit = sample.Unshadowed * sample.Transmission;
                direct += share * lit;

                int at = -1;
                for (int c = 0; c < contributions.Count; c++)
                {
                    if (contributions[c].Light == sample.Light)
                    {
                        at = c;
                        break;
                    }
                }

                if (at < 0)
                {
                    at = contributions.Count;
                    contributions.Add(new VisionLightContribution { Light = sample.Light });
                }

                VisionLightContribution entry = contributions[at];
                entry.Contribution += share * lit;
                entry.Unshadowed += share * sample.Unshadowed;
                contributions[at] = entry;
            }

            for (int c = 0; c < contributions.Count; c++)
            {
                VisionLightContribution entry = contributions[c];
                entry.State = entry.Contribution > Epsilon ? LightContributionState.Lit : LightContributionState.Shadowed;
                contributions[c] = entry;
            }

            plan.AppendSkipped();
            plan.Direct = direct;
            return direct + plan.Probe;
        }

        // ---- baked light ---------------------------------------------------------------------------------------------------------------

        private float SampleProbe(VisionLightPlan plan)
        {
            if (_probeScale <= 0f || plan.Target == null || !ProbesAvailable())
                return 0f;

            VisionLightState state = plan.Target.GetLightState();
            Vector3 position = plan.Target.transform.position;
            float age = plan.Time - state.ProbeTime;
            bool fresh = state.HasProbe && age >= 0f && age < _probeRefreshSeconds &&
                         (position - state.ProbePosition).sqrMagnitude <= _probeRefreshDistance * _probeRefreshDistance;
            if (!fresh)
            {
                LightProbes.GetInterpolatedProbe(position, null, out SphericalHarmonicsL2 probe);
                state.ProbeLuminance = ProbeLuminance(in probe);
                state.ProbePosition = position;
                state.ProbeTime = plan.Time;
                state.HasProbe = true;
            }

            return state.ProbeLuminance * _probeScale;
        }

        private static bool ProbesAvailable()
        {
            LightProbes probes = LightmapSettings.lightProbes;
            return probes != null && probes.count > 0;
        }

        /// <summary>The brightness of a probe's L0 term (its average light, the ambient level it gives): the grey value of the three colour channels.</summary>
        public static float ProbeLuminance(in SphericalHarmonicsL2 probe) =>
            Mathf.Max(0f, 0.299f * probe[0, 0] + 0.587f * probe[1, 0] + 0.114f * probe[2, 0]);
    }
}
