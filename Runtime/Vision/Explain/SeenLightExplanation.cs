using System.Text;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>Why a viewer does or does not see a light (design 8, "Seeing light as built"). The first line that applies, in this order of the enum.</summary>
    public enum SeenLightVerdict
    {
        /// <summary>The viewer sees the lamp or is lit by its beam (<see cref="SeenLightExplanation.InView"/> / <see cref="SeenLightExplanation.LitByBeam"/>).</summary>
        Seen,

        /// <summary>The light is switched off in the game (<see cref="PerceptionLight.IsOn"/> false; <c>Light.enabled</c> is never read).</summary>
        Off,

        /// <summary>The light is not something to see: <see cref="PerceptionLight.Visible"/> is off, or it is a directional light (the sun).</summary>
        NotVisible,

        /// <summary>The viewer does not look for lights (<see cref="VisionViewer.IgnoreLights"/>).</summary>
        IgnoredLights,

        /// <summary>The light is carried by the viewer's own target (it never sees its own flashlight).</summary>
        Own,

        /// <summary>The light's carrier belongs to a faction the viewer ignores.</summary>
        IgnoredFaction,

        /// <summary>Too far: beyond the radius of every cone its direction fits (and no beam on the eye).</summary>
        OutOfRange,

        /// <summary>Within range but outside the angle of both cones, and no beam on the eye.</summary>
        OutOfCone,

        /// <summary>Inside the horizontal cone but above or below the vertical limits, and no beam on the eye.</summary>
        AboveOrBelowCone,

        /// <summary>In a cone or on the eye, but the line of sight to the light is blocked.</summary>
        Blocked,

        /// <summary>A newer scan is waiting for a follow-up ray past a see-through blocker; the numbers are from the previous scan.</summary>
        Pending,

        /// <summary>In a cone or on the eye now, but no scan has measured it yet.</summary>
        NotScanned,

        /// <summary>A clear line, but the strength is below <see cref="VisionWorld.SeenLightMinStrength"/> (broad daylight, a faraway or weak lamp).</summary>
        TooDim,
    }

    /// <summary>What <see cref="VisionWorld.ExplainLight"/> found: the verdict and the factors of the strength.</summary>
    public sealed class SeenLightExplanation
    {
        public VisionViewer Viewer;
        public PerceptionLight Light;
        public SeenLightVerdict Verdict;

        /// <summary>World time of the explanation.</summary>
        public float Time;

        public bool IsOn;
        public bool LightVisible;

        /// <summary>The cone the light is in now (fresh test): <see cref="VisionCone.None"/> when it is in neither.</summary>
        public VisionCone Cone;

        /// <summary>Metres from the eye (fresh test).</summary>
        public float Distance;

        /// <summary>Degrees between the eye's forward and the light (fresh test).</summary>
        public float Angle;

        /// <summary>Degrees above (+) or below (-) the eye's horizon (what the vertical limits judge).</summary>
        public float Pitch;

        /// <summary>A spot light's beam is on the eye now (the eye is inside its cone and range; fresh test).</summary>
        public bool Beam;

        /// <summary>What the light gives at the eye now with nothing in the way (<see cref="PerceptionLight.IlluminanceAt"/>).</summary>
        public float IntensityAtViewer;

        /// <summary>The spot's cone factor at the eye (0 = looking away, 1 = straight at it); 1 for a point light.</summary>
        public float SpotFacing;

        /// <summary>The viewer's latest completed scan measured this pair.</summary>
        public bool Scanned;

        /// <summary>That scan found a line of sight to the light (possibly through see-through blockers).</summary>
        public bool RayVisible;

        /// <summary>1 = clear, below 1 through see-through blockers (the scan's value when there is one, else the traced one).</summary>
        public float Transmission;

        public Collider Blocker;
        public string BlockerName;

        /// <summary>The ray traced now: from the eye to the light (or the blocker's hit point), and where it was continued past see-through blockers.</summary>
        public bool HasRay;

        public Vector3 RayStart;
        public Vector3 RayEnd;
        public Vector3[] HopPoints;

        /// <summary>The factors of the strength (see <see cref="SeenLight.Strength"/>): Strength = max(Lamp, Beam).</summary>
        public float Darkness;

        public float LampIntensity;
        public float DistanceFactor;
        public float ConeFactor;
        public float FacingFactor;
        public float Lamp;
        public float BeamStrength;
        public float Strength;
        public float MinStrength;

        /// <summary>The lamp counts as in view / the beam as on the eye (strong enough, with a line of sight): what the viewer reports.</summary>
        public bool InView;

        public bool LitByBeam;

        /// <summary>A human-readable report of everything above (allocates).</summary>
        public string Summary()
        {
            var text = new StringBuilder(256);
            text.Append(Viewer != null ? Viewer.name : "(no viewer)").Append(" -> ").Append(Light != null ? Light.name : "(no light)").Append(": ").Append(Verdict);
            if (Light == null || Viewer == null)
                return text.ToString();

            text.Append("\n  light: ").Append(IsOn ? "on" : "off").Append(LightVisible ? ", visible" : ", not visible").Append(", ").Append(Light.Type);
            text.Append("\n  eye: ").Append(Cone != VisionCone.None ? Cone.ToString() : "no cone").Append(", ").Append(Distance.ToString("0.0")).Append(" m, ")
                .Append(Angle.ToString("0")).Append(" deg, pitch ").Append(Pitch.ToString("0"));
            if (Light.Type == PerceptionLightType.Spot)
                text.Append("\n  beam: ").Append(Beam ? "on the eye" : "not on the eye").Append(", facing ").Append(SpotFacing.ToString("0.00"));
            text.Append("\n  light at the eye: ").Append(IntensityAtViewer.ToString("0.00"));
            if (Scanned)
                text.Append("\n  scan: ").Append(RayVisible ? "line of sight" : "blocked").Append(", transmission ").Append(Transmission.ToString("0.00"));
            if (!string.IsNullOrEmpty(BlockerName))
                text.Append(", blocked by ").Append(BlockerName);
            if (HopPoints != null && HopPoints.Length > 0)
                text.Append(", ").Append(HopPoints.Length).Append(" hop(s)");
            text.Append("\n  strength ").Append(Strength.ToString("0.000")).Append(" (min ").Append(MinStrength.ToString("0.00")).Append("): lamp ").Append(Lamp.ToString("0.000"))
                .Append(" = brightness ").Append(LampIntensity.ToString("0.00")).Append(" x distance ").Append(DistanceFactor.ToString("0.00")).Append(" x cone ")
                .Append(ConeFactor.ToString("0.00")).Append(" x facing ").Append(FacingFactor.ToString("0.00")).Append(" x transmission ").Append(Transmission.ToString("0.00"))
                .Append(" x darkness ").Append(Darkness.ToString("0.00")).Append("; beam ").Append(BeamStrength.ToString("0.000"));
            text.Append("\n  reports: ").Append(InView ? "in view" : "not in view").Append(", ").Append(LitByBeam ? "lit by the beam" : "not lit by the beam");
            return text.ToString();
        }
    }
}
