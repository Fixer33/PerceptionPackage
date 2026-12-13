using UnityEngine;

namespace Fixer33.Perception.Awareness
{
    /// <summary>
    /// The one number awareness and memory take from a stimulus: 0..1, never raw dB. Vision inputs (character, light, beam, object) are already
    /// clarity-like (<c>Strength</c>); hearing is <c>clamp01(dbAboveThreshold / dbScale) x clamp01(salience)</c>, so a faint, unremarkable noise counts
    /// little and a loud, sudden one counts fully.
    /// </summary>
    public static class StimulusQuality
    {
        /// <summary>The default dB above the listener's threshold that count as a full-strength noise.</summary>
        public const float DefaultHearingDbScale = 30f;

        public static float Of(AwarenessInput input, in Stimulus stimulus, float hearingDbScale)
        {
            if (input == AwarenessInput.Hearing)
                return Mathf.Clamp01(stimulus.Strength / Mathf.Max(1f, hearingDbScale)) * Mathf.Clamp01(stimulus.Salience);
            return Mathf.Clamp01(stimulus.Strength);
        }

        /// <summary>The quality of any stimulus (kind or sense decide the input); 0 for one awareness does not use.</summary>
        public static float Of(in Stimulus stimulus, float hearingDbScale) =>
            Of(AwarenessModelBase.InputOf(in stimulus), in stimulus, hearingDbScale);
    }
}
