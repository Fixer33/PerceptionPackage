using System;
using UnityEngine;

namespace Fixer33.Perception.Awareness
{
    /// <summary>
    /// A meter that only goes up (CoopHorror's Surgeon): every input raises it by <c>rate x quality</c> per second and nothing lowers it, unless a
    /// cool-off is set (<see cref="CoolOffPerSecond"/> after <see cref="CoolOffDelay"/>, never below <see cref="MinValue"/>). Rates are slow on
    /// purpose (0.02 = fifty seconds at full clarity). The game can raise the <see cref="MinValue"/> (a minimum aggression) at any time.
    /// </summary>
    [Serializable]
    public sealed class Aggression : AwarenessModelBase
    {
        [Header("Rise per second at quality 1")]
        [Tooltip("A character in view: value per second at clarity 1.")]
        [SerializeField, Min(0f)] private float _visionRate = 0.02f;

        [Tooltip("A noise: value per second at full quality (dB above threshold >= the dB scale, salience 1).")]
        [SerializeField, Min(0f)] private float _hearingRate = 0.02f;

        [Tooltip("A lamp or flashlight in view: value per second at strength 1. 0 = ignored.")]
        [SerializeField, Min(0f)] private float _lightRate;

        [Tooltip("A spot light's beam on the eye: value per second at strength 1. 0 = ignored.")]
        [SerializeField, Min(0f)] private float _beamRate;

        [Tooltip("An object noticed, added at once. 0 = ignored.")]
        [SerializeField, Range(0f, 1f)] private float _objectNoticedGain;

        [Header("Never goes down, unless you say so")]
        [Tooltip("The value never falls below this (and a new entry starts at it).")]
        [SerializeField, Range(0f, 1f)] private float _floor;

        [Tooltip("Seconds after the last input before the cool-off starts.")]
        [SerializeField, Min(0f)] private float _coolOffDelay = 5f;

        [Tooltip("Value lost per second after the delay. 0 = it never decays.")]
        [SerializeField, Min(0f)] private float _coolOffPerSecond;

        public Aggression() : base(new[] { 0.25f, 0.5f, 0.75f, 1f }, 0f, new[] { "Low", "Raised", "High", "Full" })
        {
        }

        public float VisionRate { get => _visionRate; set => _visionRate = Mathf.Max(0f, value); }
        public float HearingRate { get => _hearingRate; set => _hearingRate = Mathf.Max(0f, value); }
        public float LightRate { get => _lightRate; set => _lightRate = Mathf.Max(0f, value); }
        public float BeamRate { get => _beamRate; set => _beamRate = Mathf.Max(0f, value); }
        public float ObjectNoticedGain { get => _objectNoticedGain; set => _objectNoticedGain = Mathf.Clamp01(value); }

        /// <summary>The minimum value of every entry; raising it lifts the entries at their next tick.</summary>
        public float MinValue { get => _floor; set => _floor = Mathf.Clamp01(value); }

        public float CoolOffDelay { get => _coolOffDelay; set => _coolOffDelay = Mathf.Max(0f, value); }
        public float CoolOffPerSecond { get => _coolOffPerSecond; set => _coolOffPerSecond = Mathf.Max(0f, value); }

        protected override float Floor => _floor;
        protected override float HoldSeconds => _coolOffDelay;
        protected override float DrainPerSecond => _coolOffPerSecond;

        protected override bool Accepts(AwarenessInput input) => input switch
        {
            AwarenessInput.Vision => _visionRate > 0f,
            AwarenessInput.Hearing => _hearingRate > 0f,
            AwarenessInput.Light => _lightRate > 0f,
            AwarenessInput.Beam => _beamRate > 0f,
            AwarenessInput.Object => _objectNoticedGain > 0f,
            _ => false,
        };

        protected override float OneShotGain(AwarenessInput input) => _objectNoticedGain;

        protected override void Advance(ref AwarenessEntry entry, in AwarenessStep step)
        {
            Decay(ref entry, step.PassiveBefore);
            float rise = _visionRate * step.Vision.Quality * step.Vision.Seconds
                         + _hearingRate * step.Hearing.Quality * step.Hearing.Seconds
                         + _lightRate * step.Light.Quality * step.Light.Seconds
                         + _beamRate * step.Beam.Quality * step.Beam.Seconds;
            Raise(ref entry, rise);
            Decay(ref entry, step.PassiveAfter);
        }
    }
}
