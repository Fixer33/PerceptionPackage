using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception
{
    /// <summary>
    /// Gives the colliders of this GameObject a perception material. Static materials are baked into the hearing grid; dynamic ones
    /// (doors, windows, garage doors, movable walls) are skipped by the bake and re-measured at runtime in their current pose whenever
    /// they move and settle, like NavMeshObstacle carving (design 6.7). An enabled dynamic material registers itself with the hearing world.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("Fixer33/Perception/Perception Material")]
    public sealed class PerceptionMaterial : MonoBehaviour
    {
        private static readonly Dictionary<Collider, PerceptionMaterial> ByCollider = new();
        private static readonly List<PerceptionMaterial> DynamicEnabled = new();

        [SerializeField] private PerceptionMaterialData _data;

        [Tooltip("Moves or opens at runtime (doors, windows). Not baked into the grid: re-measured at runtime in its current pose.")]
        [SerializeField] private bool _dynamic;

        [Tooltip("Dynamic only: moved farther than this (m) from the pose last measured counts as a change.")]
        [SerializeField, Min(0f)] private float _moveThreshold = 0.05f;

        [Tooltip("Dynamic only: rotated more than this (degrees) from the pose last measured counts as a change.")]
        [SerializeField, Min(0f)] private float _rotateThreshold = 2f;

        [Tooltip("Dynamic only: a change is re-measured once the object has been still for this long (s).")]
        [SerializeField, Min(0f)] private float _stationaryTime = 0.15f;

        [Tooltip("Dynamic only: while it keeps moving, re-measure every this many seconds (a slow garage door). 0 = only once it stops.")]
        [SerializeField, Min(0f)] private float _updateWhileMoving;

        [Tooltip("Dynamic only: extra reach (m per axis, in both directions) beyond the object's own size that it can move to. The static voxels " +
                 "around the object are cached at load so moves never take the slow first path: by default the object's bounds grown by its " +
                 "largest extent (covers a door swinging about any hinge). Set this for objects that slide farther (a garage door rising " +
                 "3 m: Y = 3). Moves beyond it still work, they just pay the first-time rasterization once.")]
        [SerializeField] private Vector3 _sweepMargin;

        private bool _registered;

        public PerceptionMaterialData Data
        {
            get => _data;
            set => _data = value;
        }

        public bool Dynamic
        {
            get => _dynamic;
            set
            {
                if (_dynamic == value)
                    return;
                _dynamic = value;
                if (Application.isPlaying && isActiveAndEnabled)
                {
                    if (value)
                        Register();
                    else
                        Unregister();
                }
            }
        }

        public float MoveThreshold { get => _moveThreshold; set => _moveThreshold = Mathf.Max(0f, value); }
        public float RotateThreshold { get => _rotateThreshold; set => _rotateThreshold = Mathf.Max(0f, value); }
        public float StationaryTime { get => _stationaryTime; set => _stationaryTime = Mathf.Max(0f, value); }
        public float UpdateWhileMoving { get => _updateWhileMoving; set => _updateWhileMoving = Mathf.Max(0f, value); }

        /// <summary>Extra reach (m per axis, both directions) the object may move to beyond its own size; widens the pre-cached area.</summary>
        public Vector3 SweepMargin
        {
            get => _sweepMargin;
            set => _sweepMargin = Vector3.Max(value, Vector3.zero);
        }

        /// <summary>Goes up with every <see cref="RefreshColliders"/>; the hearing world re-reads the colliders when it changes.</summary>
        internal int ColliderVersion { get; private set; }

        /// <summary>
        /// Call after adding, removing or enabling / disabling colliders of a dynamic object at runtime: the hearing world re-reads them and
        /// re-measures the object at its next Tick. (Moving colliders needs nothing: every collider's transform is watched.)
        /// </summary>
        public void RefreshColliders()
        {
            ColliderVersion++;
        }

        /// <summary>Enabled dynamic materials (the hearing world measures them). Changes bump <see cref="DynamicVersion"/>.</summary>
        public static IReadOnlyList<PerceptionMaterial> DynamicObstacles => DynamicEnabled;

        /// <summary>Goes up whenever a dynamic material registers or unregisters.</summary>
        public static int DynamicVersion { get; private set; }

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

        /// <summary>The enabled colliders this material applies to (its own and its children's that have no nearer material).</summary>
        public void GetColliders(List<Collider> results)
        {
            results.Clear();
            GetComponentsInChildren(false, results);
            for (int i = results.Count - 1; i >= 0; i--)
            {
                Collider collider = results[i];
                if (!collider.enabled || collider.isTrigger || collider.GetComponentInParent<PerceptionMaterial>() != this)
                    results.RemoveAt(i);
            }
        }

        private void OnEnable()
        {
            if (_dynamic)
                Register();
        }

        private void OnDisable()
        {
            ByCollider.Clear();
            Unregister();
        }

        /// <summary>Adds this dynamic material to <see cref="DynamicObstacles"/> (OnEnable does it; edit-mode tests call it themselves).</summary>
        internal void Register()
        {
            if (_registered)
                return;
            _registered = true;
            DynamicEnabled.Add(this);
            DynamicVersion++;
        }

        /// <summary>Removes it again (OnDisable does it): the world re-measures where it was, as if it opened.</summary>
        internal void Unregister()
        {
            if (!_registered)
                return;
            _registered = false;
            DynamicEnabled.Remove(this);
            DynamicVersion++;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            ByCollider.Clear();
            DynamicEnabled.Clear();
            DynamicVersion++;
        }
    }
}
