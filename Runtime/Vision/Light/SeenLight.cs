using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// A light as one viewer sees it (design 8, "Seeing light as built"): a lamp or flashlight in view (<see cref="InView"/>) and / or a spot
    /// light whose beam hits the viewer's eye (<see cref="IsBeam"/>). A copy, like <see cref="VisibleTarget"/>: stateless, awareness stays separate.
    /// </summary>
    public struct SeenLight
    {
        public PerceptionLight Light;

        /// <summary>Where the light was when it was scanned.</summary>
        public Vector3 Position;

        /// <summary>Metres from the eye to the light.</summary>
        public float Distance;

        /// <summary>Degrees between the eye's forward and the direction to the light.</summary>
        public float Angle;

        /// <summary>The viewer's cone the light is in (main or peripheral); <see cref="VisionCone.None"/> when only its beam is on the viewer (the lamp is behind it).</summary>
        public VisionCone Cone;

        /// <summary>
        /// The illuminance this light gives at the viewer's eye (<see cref="PerceptionLight.IlluminanceAt"/>: range falloff and spot cone, dimmed by
        /// see-through blockers on the way). 0 for a light that does not reach the eye (a lamp seen from far outside its range, a spot looking away).
        /// </summary>
        public float IntensityAtViewer;

        /// <summary>
        /// 0..1, like clarity: the lamp's brightness x distance x cone (and, for a spot, how much it faces the viewer) and, when the beam is on the eye,
        /// the light that reaches it (whichever is larger), times how dark the world is (<see cref="VisionWorld.SeenLightDarkness"/>): striking at night,
        /// nothing at noon.
        /// </summary>
        public float Strength;

        /// <summary>1 = clear view of the light, below 1 through see-through blockers (glass).</summary>
        public float Transmission;

        /// <summary>The light itself is in the viewer's cone with a line of sight to it (<see cref="VisionViewer.LightSeen"/>).</summary>
        public bool InView;

        /// <summary>A spot light's beam is on the viewer's eye with a line of sight to the light: "lit by a beam" (<see cref="VisionViewer.LitByBeam"/>), even when the lamp is behind the viewer.</summary>
        public bool IsBeam;

        /// <summary>World time of the scan.</summary>
        public float Time;

        /// <summary>What the light belongs to (<see cref="PerceptionLight.Owner"/>).</summary>
        public Object Owner => Light != null ? Light.Owner : null;

        /// <summary>Who holds or switched the light (<see cref="PerceptionLight.Instigator"/>).</summary>
        public Object Instigator => Light != null ? Light.Instigator : null;

        /// <summary>
        /// The result as a shared <see cref="Stimulus"/>: <c>Sense</c> Vision, <c>Source</c> the light, <c>Instigator</c> the light's instigator, <c>Faction</c> the
        /// carrier's, <c>Strength</c> the strength, <c>Position</c> the light's. It is a vision stimulus without a <see cref="NoiseCategory"/>.
        /// </summary>
        public Stimulus ToStimulus() => new()
        {
            Sense = StimulusSense.Vision,
            Kind = IsBeam ? StimulusKind.LitByBeam : StimulusKind.LightSeen,
            Source = Light,
            Instigator = Instigator,
            Faction = Light != null && Light.Carrier != null ? Light.Carrier.Faction : null,
            Position = Position,
            Strength = Strength,
            Time = Time,
        };
    }

    /// <summary>The committed line-of-sight result of one viewer x light pair. Pooled; <see cref="Generation"/> changes when it is released.</summary>
    internal sealed class VisionSightRecord
    {
        public int Generation;
        public VisionViewer Viewer;
        public PerceptionLight Light;

        /// <summary>Id of the scan the committed result is from (an older one never replaces a newer one).</summary>
        public int CommittedId;

        /// <summary>Scans of this pair that are not complete yet.</summary>
        public int InFlight;

        /// <summary>The viewer's sight scan number this pair was last a candidate in (the pair is dropped when a scan did not touch it).</summary>
        public int TouchedScan;

        /// <summary>The ray reached the light (nothing in between, or see-through blockers only).</summary>
        public bool RayVisible;

        public float Transmission;
        public Collider Blocker;
        public Vector3 Position;
        public float Distance;
        public float Angle;
        public VisionCone Cone;

        /// <summary>The viewer's eye was in the spot beam when scanned.</summary>
        public bool Beam;

        public float Illuminance;

        /// <summary>The spot's cone factor at the eye when scanned (0 = looking away, 1 = straight at the eye); 1 for a point light.</summary>
        public float Facing;

        public float Time;

        /// <summary>Announced as seen (<see cref="VisionViewer.LightSeen"/> fired, <see cref="VisionViewer.LightLost"/> owed).</summary>
        public bool WasSeen;

        /// <summary>Announced as lit by a beam (<see cref="VisionViewer.LitByBeam"/> fired, <see cref="VisionViewer.BeamEnded"/> owed).</summary>
        public bool WasBeam;

        /// <summary>The scan waiting in the world's queue (refreshed in place by the next scan instead of queueing another).</summary>
        public VisionSightWork Queued;
    }

    /// <summary>A scan of one viewer x light pair whose ray is queued or in flight. Pooled.</summary>
    internal sealed class VisionSightWork
    {
        public int Id;
        public VisionViewer Viewer;
        public PerceptionLight Light;
        public VisionTarget Carrier;
        public VisionSightRecord Record;
        public int RecordGeneration;

        /// <summary>The ray's start (the eye, or past a see-through blocker) and end (just before the light).</summary>
        public Vector3 Origin;

        public Vector3 End;
        public int Mask;
        public float Transmission;
        public int Hops;
        public int SelfPasses;

        // What the cone test found, kept for the result.
        public Vector3 Position;
        public float Distance;
        public float Angle;
        public VisionCone Cone;
        public bool Beam;
        public float Illuminance;
        public float Facing;
        public float Time;
        public bool Queued;
    }

    /// <summary>Pools of the managed objects of seeing light: nothing is allocated per frame once they have grown to the scene's size.</summary>
    internal static class VisionSightPool
    {
        private static readonly Stack<VisionSightRecord> Records = new();
        private static readonly Stack<VisionSightWork> Works = new();

        public static VisionSightRecord AcquireRecord(VisionViewer viewer, PerceptionLight light)
        {
            VisionSightRecord record = Records.Count > 0 ? Records.Pop() : new VisionSightRecord();
            record.Viewer = viewer;
            record.Light = light;
            record.CommittedId = 0;
            record.InFlight = 0;
            record.TouchedScan = 0;
            record.RayVisible = false;
            record.Transmission = 0f;
            record.Blocker = null;
            record.Beam = false;
            record.Cone = VisionCone.None;
            record.WasSeen = false;
            record.WasBeam = false;
            record.Queued = null;
            return record;
        }

        public static void ReleaseRecord(VisionSightRecord record)
        {
            record.Generation++;
            record.Viewer = null;
            record.Light = null;
            record.Blocker = null;
            record.Queued = null;
            Records.Push(record);
        }

        public static VisionSightWork AcquireWork() => Works.Count > 0 ? Works.Pop() : new VisionSightWork();

        public static void ReleaseWork(VisionSightWork work)
        {
            work.Viewer = null;
            work.Light = null;
            work.Carrier = null;
            work.Record = null;
            work.Queued = false;
            Works.Push(work);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Records.Clear();
            Works.Clear();
        }
    }
}
