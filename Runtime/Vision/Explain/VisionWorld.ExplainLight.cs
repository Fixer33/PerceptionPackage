using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    // Debugging seeing light (design 8): why does this viewer see (or not see) that lamp or flashlight. Allocates; off the hot path.
    public sealed partial class VisionWorld
    {
        /// <summary>
        /// Explains what <paramref name="viewer"/> makes of <paramref name="light"/> now: the cone test and the beam test are run fresh (eye pose, profile,
        /// light as they are), the line of sight is the viewer's latest completed scan of the pair (<see cref="SeenLightExplanation.Scanned"/>) with the ray
        /// traced again for its end and hop points, and the strength is worked out from those with the same factors the viewer's results use.
        /// Allocates: for tools and tests, not for every frame.
        /// </summary>
        public SeenLightExplanation ExplainLight(VisionViewer viewer, PerceptionLight light)
        {
            var x = new SeenLightExplanation
            {
                Viewer = viewer,
                Light = light,
                Time = Now,
                MinStrength = _seenLightMinStrength,
                Darkness = SeenLightDarkness,
                Transmission = 1f,
                FacingFactor = 1f,
                SpotFacing = 1f,
                HopPoints = System.Array.Empty<Vector3>(),
            };
            if (viewer == null || light == null)
            {
                x.Verdict = SeenLightVerdict.NotVisible;
                return x;
            }

            x.IsOn = light.IsOn;
            x.LightVisible = light.Visible;
            VisionConeProfile profile = viewer.Profile;
            Vector3 eye = viewer.EyePosition;
            Quaternion rotation = viewer.EyeRotation;
            Vector3 position = light.Position;
            VisionVerdict classified = profile != null
                ? ClassifyPoint(profile, eye, rotation, position, out x.Cone, out x.Distance, out x.Angle, out x.Pitch)
                : VisionVerdict.OutOfCone;

            bool spot = light.Type == PerceptionLightType.Spot;
            if (spot)
                x.SpotFacing = light.ConeFactorAt(eye);
            x.IntensityAtViewer = light.Type != PerceptionLightType.Directional ? light.IlluminanceAt(eye) : 0f;
            x.Beam = spot && x.IntensityAtViewer > 0f;
            VisionTarget carrier = light.Carrier;

            SeenLightVerdict early = SeenLightVerdict.Seen;
            if (!light.IsOn)
                early = SeenLightVerdict.Off;
            else if (!light.Visible || light.Type == PerceptionLightType.Directional)
                early = SeenLightVerdict.NotVisible;
            else if (viewer.IgnoreLights)
                early = SeenLightVerdict.IgnoredLights;
            else if (carrier != null && carrier == viewer.Self)
                early = SeenLightVerdict.Own;
            else if (carrier != null && viewer.Ignores(carrier.Faction))
                early = SeenLightVerdict.IgnoredFaction;

            bool candidate = classified == VisionVerdict.Seen || x.Beam;
            viewer.TryGetSightRecord(light, out VisionSightRecord record);
            x.Scanned = record != null && record.CommittedId > 0;

            float tracedTransmission = 1f;
            Collider tracedBlocker = null;
            if (profile != null && early == SeenLightVerdict.Seen && candidate)
            {
                var path = new List<Vector3>();
                int mask = profile.BlockingLayers.value | profile.TargetLayers.value;
                bool clear = TracePoint(eye, SeenLightRayEnd(eye, position), mask, carrier, viewer.Self, path, out float transmission, out tracedBlocker, out Vector3 end);
                x.HasRay = true;
                x.RayStart = eye;
                x.RayEnd = end;
                x.HopPoints = path.Count > 2 ? path.GetRange(1, path.Count - 2).ToArray() : System.Array.Empty<Vector3>();
                tracedTransmission = clear ? transmission : 1f;
                if (!x.Scanned)
                {
                    x.RayVisible = clear;
                    x.Transmission = clear ? transmission : 0f;
                    x.Blocker = tracedBlocker;
                }
            }

            if (x.Scanned)
            {
                x.RayVisible = record.RayVisible;
                x.Transmission = record.RayVisible ? record.Transmission : 0f;
                x.Blocker = record.RayVisible ? null : record.Blocker != null ? record.Blocker : tracedBlocker;
            }

            if (x.Blocker != null)
                x.BlockerName = x.Blocker.name;

            SightFactors factors = SeenLightFactors(profile, light, x.Cone, x.Distance, x.SpotFacing, x.Beam, x.IntensityAtViewer,
                x.RayVisible ? x.Transmission : tracedTransmission);
            x.LampIntensity = factors.Intensity;
            x.DistanceFactor = factors.Distance;
            x.ConeFactor = factors.Cone;
            x.FacingFactor = factors.Facing;
            x.Lamp = factors.Lamp;
            x.BeamStrength = factors.Beam;
            x.Strength = factors.Strength;
            if (x.RayVisible)
                x.Transmission = factors.Transmission;

            if (early != SeenLightVerdict.Seen)
            {
                x.Verdict = early;
            }
            else if (!candidate)
            {
                x.Verdict = classified switch
                {
                    VisionVerdict.OutOfRange => SeenLightVerdict.OutOfRange,
                    VisionVerdict.AboveOrBelowCone => SeenLightVerdict.AboveOrBelowCone,
                    _ => SeenLightVerdict.OutOfCone,
                };
            }
            else if (!CanSeeLights)
            {
                // Too bright to see any light: the scan casts no ray for it, the fresh trace tells blocked from too dim.
                x.Verdict = x.RayVisible ? SeenLightVerdict.TooDim : SeenLightVerdict.Blocked;
            }
            else if (record != null && record.InFlight > 0)
            {
                x.Verdict = SeenLightVerdict.Pending;
            }
            else if (!x.Scanned)
            {
                x.Verdict = SeenLightVerdict.NotScanned;
            }
            else if (!x.RayVisible)
            {
                x.Verdict = SeenLightVerdict.Blocked;
            }
            else
            {
                x.InView = x.Cone != VisionCone.None && factors.Lamp >= _seenLightMinStrength;
                x.LitByBeam = x.Beam && factors.Beam >= _seenLightMinStrength;
                x.Verdict = x.InView || x.LitByBeam ? SeenLightVerdict.Seen : SeenLightVerdict.TooDim;
            }

            return x;
        }
    }
}
