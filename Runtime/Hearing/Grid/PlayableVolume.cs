using UnityEngine;

namespace Fixer33.Perception
{
    /// <summary>
    /// A box around space where sound matters (a building, a street). Only grid cells inside at least one enabled volume are baked.
    /// The box is axis-aligned in world space: position and scale count, rotation is ignored.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Playable Volume")]
    public sealed class PlayableVolume : MonoBehaviour
    {
        [SerializeField] private Vector3 _size = new(20f, 8f, 20f);

        public Vector3 Size
        {
            get => _size;
            set => _size = value;
        }

        /// <summary>World-space box: centre at the transform position, size multiplied by the lossy scale.</summary>
        public Bounds WorldBounds => new(transform.position, Vector3.Scale(_size, Abs(transform.lossyScale)));

        private static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));

        private void OnDrawGizmos()
        {
            Gizmos.color = new Color(0.2f, 0.8f, 1f, 0.35f);
            Bounds bounds = WorldBounds;
            Gizmos.DrawWireCube(bounds.center, bounds.size);
        }
    }
}
