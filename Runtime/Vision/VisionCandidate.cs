using Unity.Mathematics;

namespace Fixer33.Perception.Vision
{
    /// <summary>Which of a viewer's cones a point is in.</summary>
    public enum VisionCone : byte
    {
        /// <summary>Outside both cones (or too far, or filtered): never reported as a candidate.</summary>
        None = 0,

        /// <summary>Inside the main cone (full clarity).</summary>
        Main = 1,

        /// <summary>Outside the main cone but inside the peripheral cone (clarity x <see cref="VisionConeProfile.PeripheralFactor"/>).</summary>
        Peripheral = 2,
    }

    /// <summary>
    /// One target point that passed the cone test for one viewer (design 7.0): the input of the line-of-sight step. Indices refer to the
    /// latest batch of <see cref="VisionWorld"/> (<see cref="VisionWorld.GetViewer"/>, <see cref="VisionWorld.GetTarget"/>).
    /// </summary>
    public struct VisionCandidate
    {
        /// <summary>Index of the viewer in the batch.</summary>
        public int Viewer;

        /// <summary>Index of the target in the batch.</summary>
        public int Target;

        /// <summary>Index of the point in <see cref="VisionTarget.Points"/> (0 for a target without its own points list).</summary>
        public int Point;

        /// <summary>World position of the point when the batch was taken.</summary>
        public float3 Position;

        /// <summary>Metres from the eye.</summary>
        public float Distance;

        /// <summary>Degrees between the eye's forward and the direction to the point (0 = straight ahead).</summary>
        public float Angle;

        public VisionCone Cone;
    }
}
