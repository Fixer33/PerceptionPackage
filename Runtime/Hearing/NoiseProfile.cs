using Unity.Collections;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    public enum NoiseMode
    {
        /// <summary>One release: the whole envelope is the noise.</summary>
        Pulse,

        /// <summary>Plays until stopped (generator, voice, alarm): the envelope is the attack, then gain 1 holds.</summary>
        Continuous,
    }

    /// <summary>What a noise is like (design 6.5): loudness, reach, envelope over time, salience, habituation, wave speed, category.</summary>
    [CreateAssetMenu(fileName = "Noise Profile", menuName = "Fixer33/Perception/Noise Profile")]
    public sealed class NoiseProfile : ScriptableObject
    {
        /// <summary>Samples of the envelope table the sampler reads (the curve resampled over its length).</summary>
        public const int EnvelopeSamples = 32;

        [Tooltip("Loudness in dB at 1 m. How far it carries follows from this minus the listener's threshold.")]
        [SerializeField] private float _levelDb = 50f;

        [Tooltip("Hard limit of the path length in metres, for performance only.")]
        [SerializeField, Min(1f)] private float _maxRadius = 40f;

        [Tooltip("Pulse: released once, the whole envelope is the noise. Continuous: plays until stopped.")]
        [SerializeField] private NoiseMode _mode = NoiseMode.Pulse;

        [Tooltip("Gain 0..1 over seconds. Pulse: the whole curve is the noise (its last key is the length). " +
                 "Continuous: the curve is the attack, then gain 1 holds while it plays.")]
        [SerializeField] private AnimationCurve _envelope = AnimationCurve.Constant(0f, 0.5f, 1f);

        [Tooltip("Continuous only: seconds of fade-out after it is stopped.")]
        [SerializeField, Min(0f)] private float _releaseSeconds = 0.5f;

        [Tooltip("How sudden or alarming it is (0..1), separate from loudness. A generator is 0, an alarm clock 1.")]
        [SerializeField, Range(0f, 1f)] private float _salience = 0.5f;

        [Tooltip("Salience halves every N seconds, per listener, counted from when that listener first heard the event. 0 = never habituates.")]
        [SerializeField, Min(0f)] private float _habituationHalfLife;

        [Tooltip("Speed of the sound wave in m/s. 0 = instant. Lower it for gameplay (a gunshot heard later far away).")]
        [SerializeField, Min(0f)] private float _propagationSpeed = 343f;

        [Tooltip("How much of the walls' and floors' loss this noise pays (0..1). 1 = all of it (voices, steps: airborne sound). Lower for noises that " +
                 "travel through the structure itself (a jump landing, a thrown object, a door slam): they carry through a floor slab better than a voice does.")]
        [SerializeField, Range(0f, 1f)] private float _materialLossScale = 1f;

        [Tooltip("The scale above applies only to faces the sound crosses going down (landings and drops travel down through a slab); every other face pays its full loss. " +
                 "Off = the scale applies to every face.")]
        [SerializeField] private bool _downwardOnly = true;

        [Tooltip("Optional label (identity only).")]
        [SerializeField] private NoiseCategory _category;

        [Tooltip("Free text: what this stands for in the real world (reference values the preset was calibrated to).")]
        [SerializeField, TextArea(2, 5)] private string _notes;

        [System.NonSerialized] private int _version;

        /// <summary>Free text for the real-world reference of this noise (shown in the inspector).</summary>
        public string Notes { get => _notes; set => _notes = value; }

        public float LevelDb { get => _levelDb; set => _levelDb = value; }
        public float MaxRadius { get => _maxRadius; set => _maxRadius = Mathf.Max(1f, value); }
        public NoiseMode Mode { get => _mode; set { _mode = value; _version++; } }
        public float ReleaseSeconds { get => _releaseSeconds; set => _releaseSeconds = Mathf.Max(0f, value); }
        public float Salience { get => _salience; set => _salience = Mathf.Clamp01(value); }
        public float HabituationHalfLife { get => _habituationHalfLife; set => _habituationHalfLife = Mathf.Max(0f, value); }
        public float PropagationSpeed { get => _propagationSpeed; set => _propagationSpeed = Mathf.Max(0f, value); }
        public NoiseCategory Category { get => _category; set => _category = value; }

        /// <summary>Share of each face's loss this noise pays, 0..1 (1 = all, today's behaviour). See <see cref="DownwardOnly"/>.</summary>
        public float MaterialLossScale { get => _materialLossScale; set => _materialLossScale = Mathf.Clamp01(value); }

        /// <summary>The scale applies only to faces crossed going down (-Y moves from the source); other faces pay in full. False = every face is scaled.</summary>
        public bool DownwardOnly { get => _downwardOnly; set => _downwardOnly = value; }

        /// <summary>Goes up whenever the envelope or the mode changes; the world refreshes its table then.</summary>
        public int Version => _version;

        public AnimationCurve Envelope
        {
            get => _envelope;
            set
            {
                _envelope = value;
                _version++;
            }
        }

        /// <summary>
        /// Length of the envelope in seconds (its last key). A pulse is at least 0.05 s long; a continuous noise may have no attack at all (0).
        /// </summary>
        public float EnvelopeSeconds
        {
            get
            {
                float length = _envelope != null && _envelope.length > 0 ? Mathf.Max(0f, _envelope[_envelope.length - 1].time) : 0f;
                return _mode == NoiseMode.Pulse ? Mathf.Max(0.05f, length) : length;
            }
        }

        /// <summary>Seconds a pulse lasts (<see cref="EnvelopeSeconds"/>). Setting it makes a flat envelope of that length.</summary>
        public float Duration
        {
            get => EnvelopeSeconds;
            set => Envelope = AnimationCurve.Constant(0f, Mathf.Max(0.05f, value), 1f);
        }

        private void OnValidate() => _version++;

        /// <summary>A pulse profile with a flat envelope of <paramref name="duration"/> seconds.</summary>
        public static NoiseProfile Create(float levelDb, float maxRadius = 40f, float duration = 0.5f, float salience = 0.5f)
        {
            var profile = CreateInstance<NoiseProfile>();
            profile.LevelDb = levelDb;
            profile.MaxRadius = maxRadius;
            profile.Duration = duration;
            profile.Salience = salience;
            return profile;
        }

        /// <summary>The envelope resampled into <see cref="EnvelopeSamples"/> gains (clamped 0..1) over <see cref="EnvelopeSeconds"/>.</summary>
        internal void WriteEnvelopeTable(NativeArray<float> table)
        {
            float length = EnvelopeSeconds;
            bool flat = length <= 0f || _envelope == null || _envelope.length == 0;
            for (int i = 0; i < EnvelopeSamples; i++)
            {
                float t = length * i / (EnvelopeSamples - 1);
                table[i] = flat ? 1f : Mathf.Clamp01(_envelope.Evaluate(t));
            }
        }
    }
}
