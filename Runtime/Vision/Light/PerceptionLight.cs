using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>What kind of light a <see cref="PerceptionLight"/> is (design 8).</summary>
    public enum PerceptionLightType
    {
        /// <summary>Lights every direction up to <see cref="PerceptionLight.Range"/>.</summary>
        Point,

        /// <summary>A cone along the light's forward axis (<see cref="PerceptionLight.SpotAngle"/>, soft edge), up to <see cref="PerceptionLight.Range"/>.</summary>
        Spot,

        /// <summary>The sun: the same everywhere, travelling along the light's forward axis; only shadows (a roof) can darken it.</summary>
        Directional,
    }

    /// <summary>
    /// A light as vision sees it (design 8): type, range, spot angle, intensity, optional colour and a <b>logical</b> on / off state
    /// (<see cref="IsOn"/>) that game code sets. It never reads <c>Light.enabled</c>: a light culler may switch rendering lights off while the
    /// lamp is still on in the game. Enabled lights are listed in <see cref="All"/>; the <see cref="AnalyticLightSampler"/> reads them.
    /// <para>
    /// Units: <see cref="Intensity"/> is the illuminance right at a point or spot light (the sun gives it everywhere); a point or spot light
    /// falls off smoothly to 0 at <see cref="Range"/> (<see cref="IlluminanceAt"/>). The result is compared with
    /// <see cref="VisionWorld.FullLightLevel"/> (default 0.5), so a lamp of intensity 1 lights fully up to about 70 % of its range.
    /// Disabling this component removes the light; to switch a lamp on and off in the game use <see cref="IsOn"/>.
    /// </para>
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Perception Light")]
    public sealed class PerceptionLight : MonoBehaviour
    {
        private static readonly List<PerceptionLight> Enabled = new();

        [SerializeField] private PerceptionLightType _type = PerceptionLightType.Point;

        [Tooltip("Metres the light reaches (point and spot): it falls off smoothly to 0 here. Ignored for directional lights.")]
        [SerializeField, Min(0f)] private float _range = 10f;

        [Tooltip("Spot only: the full angle of the cone in degrees (like Light.spotAngle).")]
        [SerializeField, Range(1f, 179f)] private float _spotAngle = 60f;

        [Tooltip("Spot only: how soft the edge of the cone is. 0 = hard edge, 1 = the light fades from the axis to the edge.")]
        [SerializeField, Range(0f, 1f)] private float _spotSoftness = 0.3f;

        [Tooltip("Illuminance right at the light (the sun: everywhere). Compared with the world's Full Light Level, default 0.5.")]
        [SerializeField, Min(0f)] private float _intensity = 1f;

        [Tooltip("Multiply the intensity by the brightness of the colour (a dim red lamp counts less than a white one). Off = the colour is ignored.")]
        [SerializeField] private bool _useColour;

        [SerializeField] private Color _color = Color.white;

        [Tooltip("Cast a shadow ray from each lit point to this light (walls and roofs darken it, glass dims it). Off = shine through everything.")]
        [SerializeField] private bool _castShadows = true;

        [Tooltip("The game's state of the lamp. This, not Light.enabled, decides whether it lights anything (a light culler may disable the rendering Light).")]
        [SerializeField] private bool _isOn = true;

        [Tooltip("Copy type, range, spot angle, intensity and colour from a UnityEngine.Light on this object (at Awake and when edited). Never copies its enabled state.")]
        [SerializeField] private bool _copyFromUnityLight;

        [Tooltip("Seen as a lamp (design 8, 'Seeing light as built'): a viewer whose cone holds this light, with a line of sight to it, sees the light itself while it is on, " +
                 "and a spot light whose beam hits the viewer's eye lights it. Point and spot lights only (the sun is never seen). Off = neither.")]
        [SerializeField] private bool _visible = true;

        [Tooltip("What the light belongs to (a room, a window, a prop). Optional; passed through to what viewers report (SeenLight.Owner).")]
        [SerializeField] private Object _owner;

        [Tooltip("Who holds or switched the light (the flashlight carrier). Optional; passed through to what viewers report and to the stimulus Instigator.")]
        [SerializeField] private Object _instigator;

        private bool _registered;
        private VisionTarget _carrier;
        private bool _carrierResolved;

        /// <summary>Enabled lights (the sampler reads them). Entries may be null briefly after an object is destroyed in edit mode.</summary>
        public static IReadOnlyList<PerceptionLight> All => Enabled;

        /// <summary>Goes up when a light registers, unregisters or changes its logical state: samples older than this are re-measured at once.</summary>
        internal static int StateVersion { get; private set; }

        public PerceptionLightType Type
        {
            get => _type;
            set
            {
                if (_type == value)
                    return;
                _type = value;
                StateVersion++;
            }
        }

        public float Range { get => _range; set => _range = Mathf.Max(0f, value); }

        /// <summary>Full angle of the spot cone in degrees.</summary>
        public float SpotAngle { get => _spotAngle; set => _spotAngle = Mathf.Clamp(value, 1f, 179f); }

        /// <summary>0 = hard cone edge, 1 = fades from the axis to the edge.</summary>
        public float SpotSoftness { get => _spotSoftness; set => _spotSoftness = Mathf.Clamp01(value); }

        public float Intensity { get => _intensity; set => _intensity = Mathf.Max(0f, value); }

        public bool UseColour { get => _useColour; set => _useColour = value; }

        public Color Color { get => _color; set => _color = value; }

        public bool CastsShadows { get => _castShadows; set => _castShadows = value; }

        /// <summary>
        /// The logical state: false = the lamp is off in the game, whatever <c>Light.enabled</c> says. Changing it makes every target's light
        /// re-measured at its next scan.
        /// </summary>
        public bool IsOn
        {
            get => _isOn;
            set
            {
                if (_isOn == value)
                    return;
                _isOn = value;
                StateVersion++;
            }
        }

        /// <summary>Copy the settings from a <c>UnityEngine.Light</c> on this object at Awake and in the editor (<see cref="CopyFromUnityLight"/>).</summary>
        public bool CopyFromLight { get => _copyFromUnityLight; set => _copyFromUnityLight = value; }

        /// <summary>
        /// Seen as a lamp (default true): while <see cref="IsOn"/>, a viewer whose cone holds the light with a line of sight to it sees the light itself
        /// (<see cref="VisionViewer.LightSeen"/>), and a spot light whose beam hits the viewer's eye is <see cref="VisionViewer.LitByBeam"/>. Point and spot
        /// lights only: the sun is never seen. Off = this light is neither of those (it still lights targets).
        /// </summary>
        public bool Visible { get => _visible; set => _visible = value; }

        /// <summary>What the light belongs to (optional, identity only): passed through to <see cref="SeenLight.Owner"/>.</summary>
        public Object Owner
        {
            get => _owner;
            set
            {
                _owner = value;
                _carrierResolved = false;
            }
        }

        /// <summary>
        /// Who holds or switched the light (optional): the flashlight carrier. Passed through to <see cref="SeenLight.Instigator"/> and the
        /// <see cref="Stimulus.Instigator"/> a viewer's sink gets.
        /// </summary>
        public Object Instigator
        {
            get => _instigator;
            set
            {
                _instigator = value;
                _carrierResolved = false;
            }
        }

        /// <summary>
        /// The <see cref="VisionTarget"/> whose body carries this light (a flashlight in a character's hand): found on this object's parents, else the
        /// <see cref="Instigator"/>'s, else the <see cref="Owner"/>'s; null for a lamp on a ceiling. Its colliders never hide the light from a viewer
        /// (the lamp is inside the holder), a viewer never sees the light of its own target, and a viewer that ignores its faction ignores the light.
        /// Found once; <see cref="RefreshCarrier"/> after re-parenting.
        /// </summary>
        public VisionTarget Carrier
        {
            get
            {
                if (!_carrierResolved)
                {
                    _carrier = GetComponentInParent<VisionTarget>() ?? TargetOf(_instigator) ?? TargetOf(_owner);
                    _carrierResolved = true;
                }

                return _carrier;
            }
        }

        /// <summary>Finds <see cref="Carrier"/> again (the light was re-parented, a carrier was added or removed).</summary>
        public void RefreshCarrier() => _carrierResolved = false;

        private static VisionTarget TargetOf(Object source)
        {
            switch (source)
            {
                case VisionTarget target:
                    return target;
                case Component component:
                    return component != null ? component.GetComponentInParent<VisionTarget>() : null;
                case GameObject gameObject:
                    return gameObject != null ? gameObject.GetComponentInParent<VisionTarget>() : null;
                default:
                    return null;
            }
        }

        /// <summary>Where the light is.</summary>
        public Vector3 Position => transform.position;

        /// <summary>The way the light travels (forward axis): a spot's axis, the sun's direction.</summary>
        public Vector3 Direction => transform.forward;

        /// <summary>The factor the colour contributes: its brightness when <see cref="UseColour"/>, else 1.</summary>
        public float ColourFactor => _useColour ? Mathf.Max(0f, _color.grayscale) : 1f;

        /// <summary>
        /// Illuminance this light would give at <paramref name="point"/> with nothing in the way (no shadow ray, whatever <see cref="IsOn"/>
        /// says): <see cref="Intensity"/> times the colour, times a smooth range falloff <c>(1 - (d/range)^2)^2</c> and, for a spot, a smooth
        /// cone (full inside the inner angle, 0 outside <see cref="SpotAngle"/>). Directional: intensity everywhere. 0 out of range or
        /// outside the cone.
        /// </summary>
        public float IlluminanceAt(Vector3 point)
        {
            float level = _intensity * ColourFactor;
            if (_type == PerceptionLightType.Directional)
                return level;

            Vector3 offset = point - transform.position;
            float distance = offset.magnitude;
            if (_range <= 1e-4f || distance >= _range)
                return 0f;

            float x = distance / _range;
            float falloff = 1f - x * x;
            falloff *= falloff;

            return level * falloff * ConeFactorAt(point);
        }

        /// <summary>
        /// 1 for point and directional lights; for a spot the smooth cone at <paramref name="point"/>: 1 inside the inner angle, 0 outside
        /// <see cref="SpotAngle"/> (range is not looked at). A point at the light itself counts as inside.
        /// </summary>
        public float ConeFactorAt(Vector3 point)
        {
            if (_type != PerceptionLightType.Spot)
                return 1f;

            Vector3 offset = point - transform.position;
            float distance = offset.magnitude;
            if (distance <= 1e-4f)
                return 1f;

            float cos = Vector3.Dot(transform.forward, offset / distance);
            float outer = _spotAngle * 0.5f * Mathf.Deg2Rad;
            float inner = outer * (1f - _spotSoftness);
            float cosOuter = Mathf.Cos(outer);
            float cosInner = Mathf.Cos(inner);
            if (cos <= cosOuter)
                return 0f;
            if (cosInner - cosOuter < 1e-5f || cos >= cosInner)
                return 1f;
            return Smooth((cos - cosOuter) / (cosInner - cosOuter));
        }

        private static float Smooth(float t)
        {
            t = Mathf.Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        /// <summary>
        /// Copies type, range, spot angle (and the softness from the inner angle), intensity and colour from the <c>UnityEngine.Light</c> on
        /// this object. Not its <c>enabled</c> state, and not shadows. False when there is no Light.
        /// </summary>
        public bool CopyFromUnityLight()
        {
            if (!TryGetComponent(out Light light))
                return false;

            PerceptionLightType type = light.type switch
            {
                LightType.Directional => PerceptionLightType.Directional,
                LightType.Spot => PerceptionLightType.Spot,
                _ => PerceptionLightType.Point,
            };
            Type = type;
            _range = Mathf.Max(0f, light.range);
            _intensity = Mathf.Max(0f, light.intensity);
            _color = light.color;
            if (type == PerceptionLightType.Spot)
            {
                _spotAngle = Mathf.Clamp(light.spotAngle, 1f, 179f);
                float inner = Mathf.Clamp(light.innerSpotAngle, 0f, _spotAngle);
                _spotSoftness = Mathf.Clamp01(1f - inner / _spotAngle);
            }

            return true;
        }

        private void Awake()
        {
            if (_copyFromUnityLight)
                CopyFromUnityLight();
        }

        private void OnEnable() => Register();

        private void OnDisable() => Unregister();

        private void OnValidate()
        {
            if (_copyFromUnityLight)
                CopyFromUnityLight();
            _carrierResolved = false;
            StateVersion++;
        }

        /// <summary>Adds this light to <see cref="All"/> (OnEnable does it; edit-mode tests call it themselves).</summary>
        internal void Register()
        {
            if (Enabled.Contains(this))
                return;
            Enabled.Add(this);
            _registered = true;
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
