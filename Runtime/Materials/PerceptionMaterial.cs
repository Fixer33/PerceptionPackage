using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception
{
    /// <summary>
    /// Gives the colliders of this GameObject a perception material. Static materials are baked into the hearing grid; dynamic ones
    /// (doors, windows, hatches) are skipped by the bake and will stamp the grid at runtime (not in the prototype yet).
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("Fixer33/Perception/Perception Material")]
    public sealed class PerceptionMaterial : MonoBehaviour
    {
        private static readonly Dictionary<Collider, PerceptionMaterial> ByCollider = new();

        [SerializeField] private PerceptionMaterialData _data;

        [Tooltip("Moves or opens at runtime (doors, windows). Not baked into the grid.")]
        [SerializeField] private bool _dynamic;

        public PerceptionMaterialData Data
        {
            get => _data;
            set => _data = value;
        }

        public bool Dynamic
        {
            get => _dynamic;
            set => _dynamic = value;
        }

        /// <summary>The material of a collider: on its own GameObject, otherwise the nearest parent. Null when none.</summary>
        public static PerceptionMaterial Find(Collider collider)
        {
            if (collider == null)
                return null;

            if (Application.isPlaying && ByCollider.TryGetValue(collider, out var cached))
                return cached;

            var material = collider.GetComponentInParent<PerceptionMaterial>();
            if (Application.isPlaying)
                ByCollider[collider] = material;
            return material;
        }

        private void OnDisable() => ByCollider.Clear();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => ByCollider.Clear();
    }
}
