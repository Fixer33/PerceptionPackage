using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>The shape of a <see cref="StealthZone"/> (stored as data, tested analytically; no physics trigger is used).</summary>
    public enum StealthZoneShape
    {
        /// <summary>A box in the zone's local space (<see cref="StealthZone.Center"/>, <see cref="StealthZone.Size"/>), rotated and scaled with the transform.</summary>
        Box,

        /// <summary>A sphere (<see cref="StealthZone.Center"/>, <see cref="StealthZone.Radius"/>), scaled by the largest axis of the transform's scale.</summary>
        Sphere,
    }

    /// <summary>
    /// A volume that hides what stands in it (tall grass, a bush, a shadow volume): a clarity factor (design 7.0, "Stealth zones as built").
    /// A target point inside the zone is seen at <see cref="Factor"/> of its clarity (0.3 = tall grass); where zones overlap the lowest
    /// factor wins (a higher <see cref="Priority"/> wins first). The target's factor is the weight-averaged factor of its visible points,
    /// so standing with only the head out of the grass is partly hidden. Enabled zones are listed in <see cref="All"/>; the shape is data
    /// (a box or a sphere, optionally copied from a <c>BoxCollider</c> / <c>SphereCollider</c> on the same object), tested analytically in
    /// world space with rotation and scale: no collider or trigger has to be enabled. Zones are meant to be static or moved rarely: the
    /// world bounds are cached and refreshed when the transform changes.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Stealth Zone")]
    public sealed class StealthZone : MonoBehaviour
    {
        /// <summary>The most zones one target point remembers (the first by priority, then the lowest factor).</summary>
        internal const int MaxZonesPerPoint = 4;

        private static readonly List<StealthZone> Enabled = new();

        [SerializeField] private StealthZoneShape _shape = StealthZoneShape.Box;

        [Tooltip("Centre of the volume in this object's local space.")]
        [SerializeField] private Vector3 _center;

        [Tooltip("Box: full size in local space (scaled with the transform).")]
        [SerializeField] private Vector3 _size = new(2f, 1f, 2f);

        [Tooltip("Sphere: radius in local space (scaled by the transform's largest scale axis).")]
        [SerializeField, Min(0f)] private float _radius = 1f;

        [Tooltip("The share of clarity a point inside this zone keeps: 1 = no effect, 0.3 = tall grass, 0 = invisible. Overlapping zones: the lowest wins.")]
        [SerializeField, Range(0f, 1f)] private float _factor = 0.3f;

        [Tooltip("Where zones overlap, only the highest priority counts (the lowest factor among those). A cleared path through grass = a higher priority zone with factor 1.")]
        [SerializeField] private int _priority;

        [Tooltip("Targets of these factions are hidden by this zone. Empty (or only empty slots) = every target.")]
        [SerializeField] private List<Faction> _affectsFactions = new();

        [Tooltip("Closer than this to the viewer's eye (metres) the zone has no effect: right next to someone, the bush does not hide you.")]
        [SerializeField, Min(0f)] private float _minDistance = 1.5f;

        [Tooltip("Copy the shape from a BoxCollider or SphereCollider on this object (at Awake and when edited). The collider itself is never used.")]
        [SerializeField] private bool _copyFromCollider;

        private bool _registered;

        // World-space cache, refreshed when the transform (or the shape) changed.
        private bool _cacheValid;
        private bool _degenerate;
        private int _shapeStamp;
        private int _cachedShapeStamp = -1;
        private Vector3 _cachedPosition;
        private Quaternion _cachedRotation;
        private Vector3 _cachedScale;
        private Matrix4x4 _worldToLocal;
        private Vector3 _worldCenter;
        private float _worldRadiusSqr;
        private Bounds _bounds;

        /// <summary>Enabled zones (the vision world reads them). Entries may be null briefly after an object is destroyed in edit mode.</summary>
        public static IReadOnlyList<StealthZone> All => Enabled;

        internal static List<StealthZone> Registry => Enabled;

        /// <summary>Goes up when a zone registers, unregisters, moves or changes: every cached per-point zone list older than this is made again.</summary>
        internal static int StateVersion { get; private set; }

        public StealthZoneShape Shape
        {
            get => _shape;
            set
            {
                if (_shape == value)
                    return;
                _shape = value;
                ShapeChanged();
            }
        }

        /// <summary>Centre in local space.</summary>
        public Vector3 Center
        {
            get => _center;
            set
            {
                _center = value;
                ShapeChanged();
            }
        }

        /// <summary>Box size in local space.</summary>
        public Vector3 Size
        {
            get => _size;
            set
            {
                _size = Vector3.Max(value, Vector3.zero);
                ShapeChanged();
            }
        }

        /// <summary>Sphere radius in local space.</summary>
        public float Radius
        {
            get => _radius;
            set
            {
                _radius = Mathf.Max(0f, value);
                ShapeChanged();
            }
        }

        /// <summary>The share of clarity a point inside keeps (0..1).</summary>
        public float Factor
        {
            get => _factor;
            set
            {
                value = Mathf.Clamp01(value);
                if (_factor == value)
                    return;
                _factor = value;
                StateVersion++;
            }
        }

        /// <summary>Where zones overlap the highest priority counts first (default 0).</summary>
        public int Priority
        {
            get => _priority;
            set
            {
                if (_priority == value)
                    return;
                _priority = value;
                StateVersion++;
            }
        }

        /// <summary>Closer than this to the viewer's eye the zone has no effect (default 1.5 m, 0 = always).</summary>
        public float MinDistance
        {
            get => _minDistance;
            set => _minDistance = Mathf.Max(0f, value);
        }

        /// <summary>Factions of the targets this zone hides; empty = all.</summary>
        public IReadOnlyList<Faction> AffectsFactions => _affectsFactions;

        /// <summary>Copy the shape from a Box- or SphereCollider on this object at Awake and in the editor (<see cref="CopyFromCollider"/>).</summary>
        public bool CopyFromColliderShape { get => _copyFromCollider; set => _copyFromCollider = value; }

        /// <summary>The zone only hides targets of this faction (adds it to <see cref="AffectsFactions"/>).</summary>
        public void AddAffectedFaction(Faction faction)
        {
            if (faction == null || _affectsFactions.Contains(faction))
                return;
            _affectsFactions.Add(faction);
            StateVersion++;
        }

        /// <summary>Removes a faction from <see cref="AffectsFactions"/> (the zone hides every faction again once the list is empty).</summary>
        public void RemoveAffectedFaction(Faction faction)
        {
            if (_affectsFactions.Remove(faction))
                StateVersion++;
        }

        public void ClearAffectedFactions()
        {
            if (_affectsFactions.Count == 0)
                return;
            _affectsFactions.Clear();
            StateVersion++;
        }

        /// <summary>
        /// True when the zone hides targets of <paramref name="faction"/>: always when <see cref="AffectsFactions"/> lists no faction (empty, or
        /// only empty slots). Compared by reference, not by id mask: called only when a point's zone list is made again, and it has no
        /// 64-faction limit and no stale bits when a destroyed faction's id is reused.
        /// </summary>
        public bool Affects(Faction faction)
        {
            bool anyListed = false;
            for (int i = 0; i < _affectsFactions.Count; i++)
            {
                Faction listed = _affectsFactions[i];
                if (listed == null)
                    continue;
                if (faction != null && listed == faction)
                    return true;
                anyListed = true;
            }

            return !anyListed;
        }

        /// <summary>The world-space bounding box of the volume (refreshed when the transform changed).</summary>
        public Bounds WorldBounds
        {
            get
            {
                RefreshIfChanged();
                return _bounds;
            }
        }

        /// <summary>
        /// True when <paramref name="point"/> (world space) is inside the volume, tested analytically with the transform's rotation and scale.
        /// Refreshes the cached bounds first when the transform changed.
        /// </summary>
        public bool Contains(Vector3 point)
        {
            RefreshIfChanged();
            return ContainsCached(point);
        }

        /// <summary><see cref="Contains"/> with the cache as it is (the world refreshes all zones once per tick).</summary>
        internal bool ContainsCached(Vector3 point)
        {
            if (!_cacheValid || _degenerate || !_bounds.Contains(point))
                return false;

            if (_shape == StealthZoneShape.Sphere)
                return (point - _worldCenter).sqrMagnitude <= _worldRadiusSqr;

            Vector3 local = _worldToLocal.MultiplyPoint3x4(point) - _center;
            Vector3 half = _size * 0.5f;
            return Mathf.Abs(local.x) <= half.x && Mathf.Abs(local.y) <= half.y && Mathf.Abs(local.z) <= half.z;
        }

        /// <summary>Copies the shape from the Box- or SphereCollider on this object; false when there is none. The collider's enabled state is never read.</summary>
        public bool CopyFromCollider()
        {
            if (TryGetComponent(out BoxCollider box))
            {
                _shape = StealthZoneShape.Box;
                _center = box.center;
                _size = Abs(box.size);
            }
            else if (TryGetComponent(out SphereCollider sphere))
            {
                _shape = StealthZoneShape.Sphere;
                _center = sphere.center;
                _radius = Mathf.Abs(sphere.radius);
            }
            else
            {
                return false;
            }

            ShapeChanged();
            return true;
        }

        private static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));

        private void ShapeChanged()
        {
            _shapeStamp++;
            StateVersion++;
        }

        /// <summary>Rebuilds the cached world data when the transform or the shape changed; bumps <see cref="StateVersion"/> then. True when it did.</summary>
        internal bool RefreshIfChanged()
        {
            Transform t = transform;
            Vector3 position = t.position;
            Quaternion rotation = t.rotation;
            Vector3 scale = t.lossyScale;
            if (_cacheValid && _cachedShapeStamp == _shapeStamp && position == _cachedPosition && rotation == _cachedRotation && scale == _cachedScale)
                return false;

            _cacheValid = true;
            _cachedShapeStamp = _shapeStamp;
            _cachedPosition = position;
            _cachedRotation = rotation;
            _cachedScale = scale;
            _degenerate = Mathf.Abs(scale.x) < 1e-6f || Mathf.Abs(scale.y) < 1e-6f || Mathf.Abs(scale.z) < 1e-6f;
            Matrix4x4 localToWorld = t.localToWorldMatrix;
            _worldToLocal = t.worldToLocalMatrix;
            _worldCenter = localToWorld.MultiplyPoint3x4(_center);
            if (_shape == StealthZoneShape.Sphere)
            {
                float maxScale = Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                float radius = _radius * maxScale;
                _worldRadiusSqr = radius * radius;
                _bounds = new Bounds(_worldCenter, Vector3.one * (radius * 2f));
            }
            else
            {
                Vector3 half = _size * 0.5f;
                _bounds = new Bounds(localToWorld.MultiplyPoint3x4(_center + new Vector3(-half.x, -half.y, -half.z)), Vector3.zero);
                for (int i = 1; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? -half.x : half.x, (i & 2) == 0 ? -half.y : half.y, (i & 4) == 0 ? -half.z : half.z);
                    _bounds.Encapsulate(localToWorld.MultiplyPoint3x4(_center + corner));
                }
            }

            StateVersion++;
            return true;
        }

        /// <summary>Refreshes the cached bounds of every enabled zone (a few transform reads each); the world does it once per tick.</summary>
        internal static void RefreshAll()
        {
            for (int i = 0; i < Enabled.Count; i++)
            {
                StealthZone zone = Enabled[i];
                if (zone != null)
                    zone.RefreshIfChanged();
            }
        }

        /// <summary>The transform's local-to-world matrix (debug drawing).</summary>
        internal Matrix4x4 LocalToWorld => transform.localToWorldMatrix;

        private void Awake()
        {
            if (_copyFromCollider)
                CopyFromCollider();
        }

        private void OnEnable() => Register();

        private void OnDisable() => Unregister();

        private void OnValidate()
        {
            if (_copyFromCollider)
                CopyFromCollider();
            _size = Vector3.Max(_size, Vector3.zero);
            _shapeStamp++;
            StateVersion++;
        }

        /// <summary>Adds this zone to <see cref="All"/> (OnEnable does it; edit-mode tests call it themselves).</summary>
        internal void Register()
        {
            if (Enabled.Contains(this))
                return;
            Enabled.Add(this);
            _registered = true;
            _cacheValid = false;
            StateVersion++;
        }

        internal void Unregister()
        {
            _registered = false;
            if (Enabled.Remove(this))
                StateVersion++;
        }

        internal bool IsRegistered => _registered;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Enabled.Clear();
            StateVersion = 0;
        }
    }
}
