using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// The shape of what a viewer sees (design 7.0): a main cone and a wider, usually shorter peripheral cone (half-angle and radius each),
    /// vertical limits measured as pitch relative to the eye, and the layers the line-of-sight step will use. Shared by many viewers.
    /// </summary>
    [CreateAssetMenu(fileName = "VisionConeProfile", menuName = "Fixer33/Perception/Vision Cone Profile")]
    public sealed class VisionConeProfile : ScriptableObject
    {
        public const float DefaultPeripheralFactor = 0.4f;
        public const float DefaultFullClarityDistance = 2f;

        [Header("Main cone")]
        [Tooltip("Degrees from the eye's forward to the edge of the main cone (60 = a 120 degree cone).")]
        [SerializeField, Range(0f, 180f)] private float _mainHalfAngle = 60f;

        [Tooltip("Metres the main cone reaches.")]
        [SerializeField, Min(0f)] private float _mainRadius = 25f;

        [Header("Peripheral cone")]
        [Tooltip("Degrees from the eye's forward to the edge of the peripheral cone. Should be wider than the main cone.")]
        [SerializeField, Range(0f, 180f)] private float _peripheralHalfAngle = 100f;

        [Tooltip("Metres the peripheral cone reaches (usually shorter than the main radius).")]
        [SerializeField, Min(0f)] private float _peripheralRadius = 8f;

        [Tooltip("Clarity multiplier inside the peripheral cone (the main cone counts 1).")]
        [SerializeField, Range(0f, 1f)] private float _peripheralFactor = DefaultPeripheralFactor;

        [Header("Clarity")]
        [Tooltip("Metres up to which distance costs no clarity; from there clarity falls linearly to 0 at the radius of the cone the point is in.")]
        [SerializeField, Min(0f)] private float _fullClarityDistance = DefaultFullClarityDistance;

        [Header("Light")]
        [Tooltip("Night vision: multiplies the illuminance on a target before the world's light curve (2 = sees in half the light, 1 = normal). " +
                 "Has no effect while the world's Ambient Level reaches its Full Light Level (light is then not sampled at all).")]
        [SerializeField, Min(0f)] private float _lightSensitivity = 1f;

        [Header("Vertical limits (pitch relative to the eye, both cones)")]
        [Tooltip("Degrees above the eye's horizon a point may be and still be seen (90 = no limit).")]
        [SerializeField, Range(0f, 90f)] private float _upAngle = 50f;

        [Tooltip("Degrees below the eye's horizon a point may be and still be seen (90 = no limit).")]
        [SerializeField, Range(0f, 90f)] private float _downAngle = 70f;

        [Header("Line of sight")]
        [Tooltip("Layers of the things that can be seen (target colliders).")]
        [SerializeField] private LayerMask _targetLayers = ~0;

        [Tooltip("Layers that block the view (walls, doors, props).")]
        [SerializeField] private LayerMask _blockingLayers = 1;

        public float MainHalfAngle { get => _mainHalfAngle; set => _mainHalfAngle = Mathf.Clamp(value, 0f, 180f); }
        public float MainRadius { get => _mainRadius; set => _mainRadius = Mathf.Max(0f, value); }
        public float PeripheralHalfAngle { get => _peripheralHalfAngle; set => _peripheralHalfAngle = Mathf.Clamp(value, 0f, 180f); }
        public float PeripheralRadius { get => _peripheralRadius; set => _peripheralRadius = Mathf.Max(0f, value); }
        public float PeripheralFactor { get => _peripheralFactor; set => _peripheralFactor = Mathf.Clamp01(value); }
        public float FullClarityDistance { get => _fullClarityDistance; set => _fullClarityDistance = Mathf.Max(0f, value); }
        public float LightSensitivity { get => _lightSensitivity; set => _lightSensitivity = Mathf.Max(0f, value); }
        public float UpAngle { get => _upAngle; set => _upAngle = Mathf.Clamp(value, 0f, 90f); }
        public float DownAngle { get => _downAngle; set => _downAngle = Mathf.Clamp(value, 0f, 90f); }
        public LayerMask TargetLayers { get => _targetLayers; set => _targetLayers = value; }
        public LayerMask BlockingLayers { get => _blockingLayers; set => _blockingLayers = value; }

        /// <summary>The farther of the two radii: nothing beyond it can be seen.</summary>
        public float MaxRadius => Mathf.Max(_mainRadius, _peripheralRadius);

        /// <summary>
        /// Which cone a point is in for an eye at <paramref name="eyePosition"/> looking along <paramref name="eyeRotation"/> (no factions,
        /// no line of sight): the same test the world's job runs. <paramref name="distance"/> is metres, <paramref name="angle"/> degrees from forward.
        /// </summary>
        public VisionCone Classify(Vector3 eyePosition, Quaternion eyeRotation, Vector3 point, out float distance, out float angle)
        {
            ViewerData viewer = ViewerData.Make(this, eyePosition, eyeRotation, 0UL, -1);
            return VisionConeMath.Classify(in viewer, point, out distance, out angle);
        }

        private void OnValidate()
        {
            _peripheralHalfAngle = Mathf.Max(_peripheralHalfAngle, _mainHalfAngle);
        }

        /// <summary>A profile made in code (tests, tools, procedural viewers). The caller owns the object.</summary>
        public static VisionConeProfile Create(float mainHalfAngle = 60f, float mainRadius = 25f, float peripheralHalfAngle = 100f,
            float peripheralRadius = 8f, float upAngle = 50f, float downAngle = 70f, float peripheralFactor = DefaultPeripheralFactor,
            float fullClarityDistance = DefaultFullClarityDistance, float lightSensitivity = 1f)
        {
            var profile = CreateInstance<VisionConeProfile>();
            profile.name = "VisionConeProfile (code)";
            profile.MainHalfAngle = mainHalfAngle;
            profile.MainRadius = mainRadius;
            profile.PeripheralHalfAngle = peripheralHalfAngle;
            profile.PeripheralRadius = peripheralRadius;
            profile.UpAngle = upAngle;
            profile.DownAngle = downAngle;
            profile.PeripheralFactor = peripheralFactor;
            profile.FullClarityDistance = fullClarityDistance;
            profile.LightSensitivity = lightSensitivity;
            return profile;
        }
    }
}
