using System;
using UnityEngine;

namespace Fixer33.Perception.Awareness
{
    /// <summary>
    /// The simple model: every input raises the meter by <c>gain x quality</c> per second, and after <see cref="ForgetDelay"/> seconds without input
    /// it falls by <see cref="ForgetRate"/> per second. Per second, integrated over time: <c>gain/s = visionGain x clarity + hearingGain x
    /// clamp01(dbAboveThreshold / dbScale) x salience</c>, plus the light, beam and object inputs. A gain of 0 switches an input off.
    /// </summary>
    [Serializable]
    public sealed class AccumulateAndForget : AwarenessModelBase
    {
        [Header("Gain per second at quality 1")]
        [Tooltip("A character in view: value per second at clarity 1 (0.5 = two seconds to fill at full clarity).")]
        [SerializeField, Min(0f)] private float _visionGain = 0.5f;

        [Tooltip("A noise: value per second at full quality (dB above threshold >= the dB scale, salience 1).")]
        [SerializeField, Min(0f)] private float _hearingGain = 0.5f;

        [Tooltip("A lamp or flashlight in view: value per second at strength 1. 0 = ignored.")]
        [SerializeField, Min(0f)] private float _lightGain = 0.25f;

        [Tooltip("A spot light's beam on the eye: value per second at strength 1. 0 = ignored.")]
        [SerializeField, Min(0f)] private float _beamGain = 0.5f;

        [Tooltip("An object noticed (a body, an open door), once per viewer and object state: added to the meter at once. 0 = ignored.")]
        [SerializeField, Range(0f, 1f)] private float _objectNoticedGain = 0.5f;

        [Header("Forgetting")]
        [Tooltip("Seconds the value is kept after the last input.")]
        [SerializeField, Min(0f)] private float _forgetDelay = 2f;

        [Tooltip("Value lost per second after the delay (0.1 = ten seconds from full to nothing). 0 = never forgets.")]
        [SerializeField, Min(0f)] private float _forgetRate = 0.1f;

        public AccumulateAndForget() : base(new[] { 0.5f, 1f }, 0.1f, new[] { "Noticed", "Aware" })
        {
        }

        public float VisionGain { get => _visionGain; set => _visionGain = Mathf.Max(0f, value); }
        public float HearingGain { get => _hearingGain; set => _hearingGain = Mathf.Max(0f, value); }
        public float LightGain { get => _lightGain; set => _lightGain = Mathf.Max(0f, value); }
        public float BeamGain { get => _beamGain; set => _beamGain = Mathf.Max(0f, value); }
        public float ObjectNoticedGain { get => _objectNoticedGain; set => _objectNoticedGain = Mathf.Clamp01(value); }
        public float ForgetDelay { get => _forgetDelay; set => _forgetDelay = Mathf.Max(0f, value); }
        public float ForgetRate { get => _forgetRate; set => _forgetRate = Mathf.Max(0f, value); }

        protected override float HoldSeconds => _forgetDelay;
        protected override float DrainPerSecond => _forgetRate;

        protected override bool Accepts(AwarenessInput input) => input switch
        {
            AwarenessInput.Vision => _visionGain > 0f,
            AwarenessInput.Hearing => _hearingGain > 0f,
            AwarenessInput.Light => _lightGain > 0f,
            AwarenessInput.Beam => _beamGain > 0f,
            AwarenessInput.Object => _objectNoticedGain > 0f,
            _ => false,
        };

        protected override float OneShotGain(AwarenessInput input) => _objectNoticedGain;

        protected override void Advance(ref AwarenessEntry entry, in AwarenessStep step)
        {
            Decay(ref entry, step.PassiveBefore);
            float rise = _visionGain * step.Vision.Quality * step.Vision.Seconds
                         + _hearingGain * step.Hearing.Quality * step.Hearing.Seconds
                         + _lightGain * step.Light.Quality * step.Light.Seconds
                         + _beamGain * step.Beam.Quality * step.Beam.Seconds;
            Raise(ref entry, rise);
            Decay(ref entry, step.PassiveAfter);
        }
    }
}
