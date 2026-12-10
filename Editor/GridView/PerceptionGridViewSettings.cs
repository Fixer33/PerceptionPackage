using UnityEditor;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>What the Scene view grid view shows. Per user, saved in UserSettings.</summary>
    [FilePath("UserSettings/Perception Grid View.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class PerceptionGridViewSettings : ScriptableSingleton<PerceptionGridViewSettings>
    {
        [Tooltip("Geometry voxels as the bake sees them, coloured by material (rasterized live inside the clip box).")]
        public bool ShowVoxels = true;

        [Tooltip("Baked sound-cell faces that take loss, coloured green (open) to red (blocked).")]
        public bool ShowFaces = true;

        [Tooltip("Play mode: the cells reached by the last noise, coloured by how loud it is there.")]
        public bool ShowField = true;

        public bool ShowBlockingFaces = true;
        public float MinFaceDb = 0.5f;
        public float MaxFaceDb = 130f;

        [Range(0.05f, 1f)] public float FaceAlpha = 0.45f;

        public Vector3 ClipCenter;
        public Vector3 ClipSize = new(12f, 4f, 12f);
        public bool EditClip;

        [Tooltip("Above this many voxels in the clip box the voxel layer is not built (shrink the box).")]
        public int MaxVoxels = 2_000_000;

        public Bounds Clip => new(ClipCenter, Vector3.Max(ClipSize, Vector3.one * 0.1f));

        public void SaveNow() => Save(true);
    }
}
