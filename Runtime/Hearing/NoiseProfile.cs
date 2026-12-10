using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// What a noise is like. Prototype fields: level, radius cap, how long it lasts and how alarming it is. Envelope, continuous mode,
    /// habituation, wave speed and category come after the prototype (see the design doc).
    /// </summary>
    [CreateAssetMenu(fileName = "Noise Profile", menuName = "Fixer33/Perception/Noise Profile")]
    public sealed class NoiseProfile : ScriptableObject
    {
        [Tooltip("Loudness in dB at 1 m. How far it carries follows from this minus the listener's threshold.")]
        [SerializeField] private float _levelDb = 50f;

        [Tooltip("Hard limit of the path length in metres, for performance only.")]
        [SerializeField, Min(1f)] private float _maxRadius = 40f;

        [Tooltip("Seconds the noise stays audible after it is released.")]
        [SerializeField, Min(0.05f)] private float _duration = 0.5f;

        [Tooltip("How sudden or alarming it is (0..1), separate from loudness. Passed through to listeners.")]
        [SerializeField, Range(0f, 1f)] private float _salience = 0.5f;

        public float LevelDb { get => _levelDb; set => _levelDb = value; }
        public float MaxRadius { get => _maxRadius; set => _maxRadius = Mathf.Max(1f, value); }
        public float Duration { get => _duration; set => _duration = Mathf.Max(0.05f, value); }
        public float Salience { get => _salience; set => _salience = Mathf.Clamp01(value); }

        public static NoiseProfile Create(float levelDb, float maxRadius = 40f, float duration = 0.5f, float salience = 0.5f)
        {
            var profile = CreateInstance<NoiseProfile>();
            profile.LevelDb = levelDb;
            profile.MaxRadius = maxRadius;
            profile.Duration = duration;
            profile.Salience = salience;
            return profile;
        }
    }
}
