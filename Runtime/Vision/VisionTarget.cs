using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>One test point of a <see cref="VisionTarget"/>: a transform (usually a rig bone) and how much of the target it stands for.</summary>
    [System.Serializable]
    public sealed class VisionPoint
    {
        [SerializeField] private Transform _transform;

        [Tooltip("Head and torso weigh more than hands and feet. Clarity counts the weights of the points that are seen.")]
        [SerializeField, Min(0f)] private float _weight = 1f;

        public VisionPoint()
        {
        }

        public VisionPoint(Transform transform, float weight = 1f)
        {
            _transform = transform;
            _weight = Mathf.Max(0f, weight);
        }

        public Transform Transform => _transform;
        public float Weight => _weight;
    }

    /// <summary>
    /// Something that can be seen (design 7.0): a faction, weighted test points and a <see cref="Visibility"/> multiplier. Enabled targets
    /// are listed in <see cref="All"/>; no physics overlap is used to find them. Without points the target's own transform is the one point.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Vision Target")]
    public sealed class VisionTarget : MonoBehaviour
    {
        private static readonly List<VisionTarget> Enabled = new();

        [Tooltip("Whose side this is. A viewer may ignore factions (cheap culling; what a faction means is the game's job).")]
        [SerializeField] private Faction _faction;

        [Tooltip("Where the target is tested (rig bones). Empty = this transform, weight 1.")]
        [SerializeField] private List<VisionPoint> _points = new();

        [Tooltip("Multiplier of how visible this target is: 1 normal, 0 invisible (a hiding place, a cloak). 0 takes the target out of vision scans.")]
        [SerializeField, Range(0f, 1f)] private float _visibility = 1f;

        private bool _registered;

        public static IReadOnlyList<VisionTarget> All => Enabled;

        /// <summary>Goes up only when a target registers or unregisters (what the vision world's collider-owner cache depends on).</summary>
        internal static int RegistryVersion { get; private set; }

        public Faction Faction
        {
            get => _faction;
            set
            {
                if (_faction == value)
                    return;
                _faction = value;
            }
        }

        /// <summary>0..1 multiplier of clarity (design 7.0). 0 = cannot be seen at all.</summary>
        public float Visibility
        {
            get => _visibility;
            set
            {
                value = Mathf.Clamp01(value);
                if (_visibility == value)
                    return;
                _visibility = value;
            }
        }

        /// <summary>The configured points; empty means "this transform".</summary>
        public IReadOnlyList<VisionPoint> Points => _points;

        /// <summary>How many test points the target has (1 when none are configured: the target's own transform).</summary>
        public int PointCount => _points.Count > 0 ? _points.Count : 1;

        /// <summary>Sum of the weights of the points that exist (a configured point without a transform is skipped); 1 for the default point.</summary>
        public float TotalWeight
        {
            get
            {
                if (_points.Count == 0)
                    return 1f;

                float total = 0f;
                for (int i = 0; i < _points.Count; i++)
                {
                    VisionPoint point = _points[i];
                    if (point != null && point.Transform != null)
                        total += point.Weight;
                }

                return total;
            }
        }

        /// <summary>Position and weight of point <paramref name="index"/> (0..<see cref="PointCount"/>-1); false when its transform is gone.</summary>
        public bool TryGetPoint(int index, out Vector3 position, out float weight)
        {
            position = default;
            weight = 0f;
            if (_points.Count == 0)
            {
                if (index != 0)
                    return false;
                position = transform.position;
                weight = 1f;
                return true;
            }

            if (index < 0 || index >= _points.Count)
                return false;

            VisionPoint point = _points[index];
            if (point == null || point.Transform == null)
                return false;

            position = point.Transform.position;
            weight = point.Weight;
            return true;
        }

        /// <summary>The weight of point <paramref name="index"/> (what <see cref="TryGetPoint"/> reports, without reading the position); 0 when it does not exist or its transform is gone.</summary>
        internal float GetPointWeight(int index)
        {
            if (_points.Count == 0)
                return index == 0 ? 1f : 0f;

            if (index < 0 || index >= _points.Count)
                return 0f;

            VisionPoint point = _points[index];
            return point != null && point.Transform != null ? point.Weight : 0f;
        }

        public void AddPoint(Transform pointTransform, float weight = 1f)
        {
            if (pointTransform == null)
                return;
            _points.Add(new VisionPoint(pointTransform, weight));
        }

        public void ClearPoints()
        {
            if (_points.Count == 0)
                return;
            _points.Clear();
        }

        /// <summary>In <see cref="All"/> (enabled).</summary>
        internal bool IsRegistered => _registered;

        /// <summary>The batch the target was last put in and its index there (set by the world; valid when the stamp is the world's current one).</summary>
        internal int SnapshotStamp;

        internal int SnapshotIndex;

        /// <summary>The light measured on this target (design 8), shared by every viewer; made when the target is first lit.</summary>
        internal VisionLightState LightState;

        /// <summary>The debug-draw frame that last drew this target's light rays (several viewers see one target: draw it once).</summary>
        internal int LightDebugStamp;

        internal VisionLightState GetLightState() => LightState ??= new VisionLightState();

        /// <summary>The stealth zones around this target's points (design 7.0), shared by every viewer; made when a viewer first sees the target while zones exist.</summary>
        internal VisionStealthState StealthState;

        internal VisionStealthState GetStealthState() => StealthState ??= new VisionStealthState();

        /// <summary>Warned already that it has more points than line of sight tests (<see cref="VisionTargetLos.MaxPoints"/>).</summary>
        internal bool PointLimitWarned;

        private void OnEnable() => Register();

        private void OnDisable() => Unregister();

        /// <summary>Adds this target to <see cref="All"/> (OnEnable does it; edit-mode tests call it themselves).</summary>
        internal void Register()
        {
            if (Enabled.Contains(this))
                return;
            Enabled.Add(this);
            _registered = true;
            RegistryVersion++;
        }

        internal void Unregister()
        {
            _registered = false;
            if (Enabled.Remove(this))
                RegistryVersion++;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Enabled.Clear();
            RegistryVersion = 0;
        }
    }
}
