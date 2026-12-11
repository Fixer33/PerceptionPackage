using UnityEngine;

namespace Fixer33.Perception
{
    public enum StimulusSense : byte
    {
        Hearing,
        Vision,
        Other,
    }

    /// <summary>
    /// A perception result with a time and a source, the common currency between senses and the optional awareness layer.
    /// Game code can inject any stimulus (a flashlight beam aimed at an AI is a visual one).
    /// </summary>
    public struct Stimulus
    {
        public StimulusSense Sense;

        /// <summary>What produced it (usually the noise emitter or the seen target). May be null.</summary>
        public Object Source;

        /// <summary>Who is to blame when that is not the source. May be null = unknown.</summary>
        public Object Instigator;

        public Faction Faction;
        public NoiseCategory Category;

        /// <summary>Where the perceiver thinks it is (for hearing: the perceived position).</summary>
        public Vector3 Position;

        /// <summary>Hearing: dB above the listener's threshold. Vision: clarity.</summary>
        public float Strength;

        /// <summary>How sudden or alarming, 0..1, after habituation.</summary>
        public float Salience;

        /// <summary>Time of the sample that produced it.</summary>
        public float Time;

        public int EventId;
    }

    /// <summary>Receives stimuli from a perceiver (a listener, a viewer). An awareness model implements it.</summary>
    public interface IStimulusSink
    {
        void Receive(in Stimulus stimulus);
    }
}
