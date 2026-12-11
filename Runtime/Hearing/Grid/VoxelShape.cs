using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>The colliders whose voxel coverage is plain maths (the rest need physics queries and stay on the main thread).</summary>
    internal enum VoxelShapeKind
    {
        AxisAlignedBox,
        OrientedBox,
        Sphere,
        Capsule,
    }

    /// <summary>
    /// A box, sphere or capsule collider copied into plain data (world space, blittable): what the voxelizer needs to measure how much of
    /// a voxel it fills, with no collider access. <see cref="GeometryVoxelizer"/> (bake, main thread) and <see cref="RegionVoxelJob"/>
    /// (runtime obstacles, worker) both measure through <see cref="Coverage"/>, so a runtime measurement gives the bytes of a bake.
    /// </summary>
    internal struct VoxelShape
    {
        public VoxelShapeKind Kind;

        /// <summary>Loss in dB to cross one fully filled voxel (+infinity for a soundproof material).</summary>
        public float PerVoxel;

        /// <summary><c>collider.bounds</c>: the voxel range the shape can touch, and the exact box of an axis-aligned box.</summary>
        public Vector3 BoundsMin;

        public Vector3 BoundsMax;
        public Vector3 Center;
        public Quaternion Inverse;
        public Vector3 Half;
        public float Radius;
        public Vector3 A;
        public Vector3 B;

        /// <summary>
        /// Copies a box, sphere or capsule collider. False for every other collider (convex or concave mesh, terrain...): those are measured
        /// with physics queries on the main thread. <paramref name="bounds"/> must be <c>collider.bounds</c> (after the transforms were synced).
        /// </summary>
        public static bool TryFrom(Collider collider, in Bounds bounds, out VoxelShape shape)
        {
            shape = default;
            Transform t = collider.transform;
            switch (collider)
            {
                case BoxCollider box:
                    if (IsAxisAligned(t.rotation))
                    {
                        shape.Kind = VoxelShapeKind.AxisAlignedBox;
                    }
                    else
                    {
                        Vector3 scale = Abs(t.lossyScale);
                        shape.Kind = VoxelShapeKind.OrientedBox;
                        shape.Center = t.TransformPoint(box.center);
                        shape.Inverse = Quaternion.Inverse(t.rotation);
                        shape.Half = Vector3.Scale(box.size, scale) * 0.5f;
                    }

                    break;
                case SphereCollider sphere:
                {
                    Vector3 scale = Abs(t.lossyScale);
                    shape.Kind = VoxelShapeKind.Sphere;
                    shape.Center = t.TransformPoint(sphere.center);
                    shape.Radius = sphere.radius * Mathf.Max(scale.x, Mathf.Max(scale.y, scale.z));
                    break;
                }
                case CapsuleCollider capsule:
                {
                    Vector3 scale = Abs(t.lossyScale);
                    int axis = capsule.direction;
                    float axisScale = scale[axis];
                    float otherScale = axis == 0 ? Mathf.Max(scale.y, scale.z) : axis == 1 ? Mathf.Max(scale.x, scale.z) : Mathf.Max(scale.x, scale.y);
                    float radius = capsule.radius * otherScale;
                    float half = Mathf.Max(0f, capsule.height * axisScale * 0.5f - radius);
                    Vector3 dir = Vector3.zero;
                    dir[axis] = 1f;
                    Vector3 center = t.TransformPoint(capsule.center);
                    Vector3 worldDir = t.rotation * dir;
                    shape.Kind = VoxelShapeKind.Capsule;
                    shape.Radius = radius;
                    shape.A = center - worldDir * half;
                    shape.B = center + worldDir * half;
                    break;
                }
                default:
                    return false;
            }

            shape.BoundsMin = bounds.min;
            shape.BoundsMax = bounds.max;
            return true;
        }

        /// <summary>Filled share (0-1) of the voxel starting at <paramref name="voxelMin"/>.</summary>
        public float Coverage(Vector3 voxelMin, float voxelSize, float voxelVolume, int subSamples)
        {
            if (Kind == VoxelShapeKind.AxisAlignedBox)
            {
                Vector3 a = Vector3.Max(BoundsMin, voxelMin);
                Vector3 b = Vector3.Min(BoundsMax, voxelMin + Vector3.one * voxelSize);
                Vector3 d = Vector3.Max(b - a, Vector3.zero);
                return Mathf.Clamp01(d.x * d.y * d.z / voxelVolume);
            }

            float step = voxelSize / subSamples;
            int inside = 0;
            for (int z = 0; z < subSamples; z++)
            for (int y = 0; y < subSamples; y++)
            for (int x = 0; x < subSamples; x++)
            {
                Vector3 p = voxelMin + new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * step;
                if (Contains(p))
                    inside++;
            }

            return inside / (float)(subSamples * subSamples * subSamples);
        }

        public bool Contains(Vector3 p)
        {
            switch (Kind)
            {
                case VoxelShapeKind.OrientedBox:
                {
                    Vector3 local = Inverse * (p - Center);
                    return Mathf.Abs(local.x) <= Half.x && Mathf.Abs(local.y) <= Half.y && Mathf.Abs(local.z) <= Half.z;
                }
                case VoxelShapeKind.Sphere:
                    return (p - Center).sqrMagnitude <= Radius * Radius;
                case VoxelShapeKind.Capsule:
                {
                    Vector3 ab = B - A;
                    float t = ab.sqrMagnitude > 0f ? Mathf.Clamp01(Vector3.Dot(p - A, ab) / ab.sqrMagnitude) : 0f;
                    return (p - (A + ab * t)).sqrMagnitude <= Radius * Radius;
                }
                default:
                    return false;
            }
        }

        private static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));

        private static bool IsAxisAligned(Quaternion rotation)
        {
            Vector3 e = rotation.eulerAngles;
            return IsRightAngle(e.x) && IsRightAngle(e.y) && IsRightAngle(e.z);
        }

        private static bool IsRightAngle(float degrees)
        {
            float r = Mathf.Repeat(degrees, 90f);
            return r < 0.01f || r > 89.99f;
        }
    }
}
