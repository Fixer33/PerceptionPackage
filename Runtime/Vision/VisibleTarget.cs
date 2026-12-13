using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// A target as one viewer sees it (design 7.0): the clarity and its factors, which points are visible, and where it was (distance, angle
    /// and cone are the best visible point's). Stateless, a copy: awareness and memory stay separate.
    /// </summary>
    public struct VisibleTarget
    {
        public VisionTarget Target;

        /// <summary>Character or Object (the target's kind when it was scanned).</summary>
        public VisionTargetKind Kind;

        /// <summary>Clarity above 0: the viewer sees it.</summary>
        public bool Visible;

        /// <summary>0..1 (<see cref="Factors"/>.Total).</summary>
        public float Clarity;

        public ClarityFactors Factors;

        /// <summary>Bit i set = point i of the target is visible.</summary>
        public uint VisibleMask;

        /// <summary>
        /// The illuminance the target had when it was scanned (lights + baked light, floored by the world's ambient level; the same for every
        /// viewer): -1 when light is not sampled (the world is fully lit or has no sampler).
        /// </summary>
        public float Illuminance;

        /// <summary>Metres from the eye to the best visible point.</summary>
        public float Distance;

        /// <summary>Degrees off the eye's forward to the best visible point.</summary>
        public float Angle;

        /// <summary>The cone the best visible point is in (main or peripheral; <see cref="VisionCone.None"/> when nothing is visible).</summary>
        public VisionCone Cone;

        /// <summary>The target's position when it was seen.</summary>
        public Vector3 Position;

        /// <summary>World time of the scan.</summary>
        public float Time;

        /// <summary>The result as a shared <see cref="Stimulus"/>: strength is the clarity, the position the target's.</summary>
        public Stimulus ToStimulus() => new()
        {
            Sense = StimulusSense.Vision,
            Kind = Kind == VisionTargetKind.Object ? StimulusKind.ObjectNoticed : StimulusKind.Seen,
            Source = Target,
            Faction = Target != null ? Target.Faction : null,
            Position = Position,
            Strength = Clarity,
            Time = Time,
        };

        internal static VisibleTarget Make(in ClarityInput input, in ClarityFactors factors)
        {
            VisionTarget target = input.Target;
            var result = new VisibleTarget
            {
                Target = target,
                Kind = target != null ? target.Kind : VisionTargetKind.Character,
                Factors = factors,
                Clarity = Mathf.Clamp01(factors.Total),
                VisibleMask = input.VisibleMask,
                Illuminance = input.Illuminance,
                Position = target != null ? target.transform.position : default,
                Time = input.Time,
            };
            result.Visible = result.Clarity > 0f;
            if (input.BestPoint >= 0)
            {
                VisionPointResult best = input.GetPoint(input.BestPoint);
                result.Distance = best.Distance;
                result.Angle = best.Angle;
                result.Cone = best.Cone;
            }

            return result;
        }
    }
}
