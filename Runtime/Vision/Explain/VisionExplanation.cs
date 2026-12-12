using System.Text;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// Why a viewer does or does not see a target (design 7.0, debugging). The first line that applies, in this order of the enum. Also the
    /// verdict of one point of the target (<see cref="VisionPointExplanation.Verdict"/>), where only the point-level values occur.
    /// </summary>
    public enum VisionVerdict
    {
        /// <summary>The viewer sees it: clarity above 0.</summary>
        Seen,

        /// <summary>Too far: beyond the radius of every cone the direction fits (or beyond the larger radius).</summary>
        OutOfRange,

        /// <summary>Within range but outside the angle of both cones (behind or beside the viewer).</summary>
        OutOfCone,

        /// <summary>Inside the horizontal cone but above or below the vertical limits.</summary>
        AboveOrBelowCone,

        /// <summary>The viewer ignores the target's faction.</summary>
        IgnoredFaction,

        /// <summary>The target is the viewer's own (it never sees itself).</summary>
        Self,

        /// <summary>The target's visibility is 0 (a hiding place, a cloak): it is not scanned at all.</summary>
        Invisible,

        /// <summary>In a cone, but every line of sight to its points is blocked.</summary>
        Blocked,

        /// <summary>A newer scan is waiting for a see-through follow-up ray; the numbers are from the previous scan.</summary>
        Pending,

        /// <summary>In a cone now, but no scan has tested it yet (the viewer has not scanned since, or no world is running).</summary>
        NotScanned,
    }

    /// <summary>One test point of a target as <see cref="VisionWorld.Explain"/> found it.</summary>
    public struct VisionPointExplanation
    {
        /// <summary>Index in the target's points (0 for the default point).</summary>
        public int Index;

        public Vector3 Position;
        public float Weight;

        /// <summary><see cref="VisionVerdict.Seen"/>, <see cref="VisionVerdict.Blocked"/>, <see cref="VisionVerdict.NotScanned"/> or why it is not in a cone (or the target's own verdict when that decided it).</summary>
        public VisionVerdict Verdict;

        /// <summary>The cone the point is in now (fresh test).</summary>
        public VisionCone Cone;

        /// <summary>Metres from the eye (fresh test).</summary>
        public float Distance;

        /// <summary>Degrees between the eye's forward and the point (fresh test).</summary>
        public float Angle;

        /// <summary>Degrees above (+) or below (-) the eye's horizon (what the vertical limits judge).</summary>
        public float Pitch;

        /// <summary>The latest scan tested this point (it was in a cone then).</summary>
        public bool Tested;

        /// <summary>The latest scan found a line of sight (possibly through see-through blockers).</summary>
        public bool Visible;

        /// <summary>1 = clear, below 1 = through see-through blockers, 0 = not visible.</summary>
        public float Transmission;

        public Collider Blocker;
        public string BlockerName;

        /// <summary>Where the ray starts (the eye) and ends (the point when seen, the blocker's hit point when blocked). Zero when no ray was traced.</summary>
        public Vector3 RayStart;

        public Vector3 RayEnd;

        /// <summary>Where the ray was continued past see-through blockers (empty for a straight ray).</summary>
        public Vector3[] HopPoints;

        /// <summary>A ray was traced (the point is in a cone).</summary>
        public bool HasRay;
    }

    /// <summary>The answer of <see cref="VisionWorld.Explain"/>: the verdict, the clarity factors and what every point of the target did.</summary>
    public sealed class VisionExplanation
    {
        public VisionViewer Viewer;
        public VisionTarget Target;

        /// <summary>World time of the explanation (the line-of-sight result is from <see cref="ScanTime"/>).</summary>
        public float Time;

        /// <summary>World time of the scan the line-of-sight result is from (0 when none).</summary>
        public float ScanTime;

        public VisionVerdict Verdict;

        /// <summary>What the viewer's clarity model says for the latest line-of-sight result (all zero / one when there is none).</summary>
        public ClarityFactors Factors;

        public float Clarity => Factors.Total;
        public uint VisibleMask;
        public VisionPointExplanation[] Points;

        /// <summary>A readable multi-line description (verdict, factors, one line per point).</summary>
        public string Summary()
        {
            var text = new StringBuilder(256);
            text.Append(Viewer != null ? Viewer.name : "(no viewer)").Append(" -> ").Append(Target != null ? Target.name : "(no target)")
                .Append(": ").Append(Verdict);
            if (Verdict is VisionVerdict.Seen or VisionVerdict.Blocked or VisionVerdict.Pending)
                text.Append(", clarity ").Append(Factors.Total.ToString("0.000"));
            text.AppendLine();
            text.Append("  parts ").Append(Factors.Parts.ToString("0.00"))
                .Append("  transmission ").Append(Factors.Transmission.ToString("0.00"))
                .Append("  distance ").Append(Factors.Distance.ToString("0.00"))
                .Append("  cone ").Append(Factors.Cone.ToString("0.00"))
                .Append("  visibility ").Append(Factors.Visibility.ToString("0.00"))
                .Append("  light ").Append(Factors.Light.ToString("0.00"))
                .Append("  stealth ").Append(Factors.StealthZone.ToString("0.00"))
                .AppendLine();
            if (Points == null)
                return text.ToString();

            foreach (VisionPointExplanation p in Points)
            {
                text.Append("  [").Append(p.Index).Append("] w ").Append(p.Weight.ToString("0.0#")).Append(' ').Append(p.Verdict);
                if (p.Cone != VisionCone.None)
                    text.Append(" (").Append(p.Cone).Append(", ").Append(p.Distance.ToString("0.0")).Append(" m, ").Append(p.Angle.ToString("0")).Append(" deg)");
                else
                    text.Append(" (").Append(p.Distance.ToString("0.0")).Append(" m, ").Append(p.Angle.ToString("0")).Append(" deg, pitch ").Append(p.Pitch.ToString("0")).Append(')');
                if (p.Visible && p.Transmission < 0.999f)
                    text.Append(" through see-through x").Append(p.Transmission.ToString("0.00"));
                if (p.HopPoints != null && p.HopPoints.Length > 0)
                    text.Append(", ").Append(p.HopPoints.Length).Append(" hop(s)");
                if (!string.IsNullOrEmpty(p.BlockerName))
                    text.Append(", blocked by ").Append(p.BlockerName);
                text.AppendLine();
            }

            return text.ToString();
        }

        public override string ToString() => Summary();
    }
}
