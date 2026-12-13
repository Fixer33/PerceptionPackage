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
    /// What a stimulus is, for awareness models that treat variants of one sense differently (a character in view is not a lamp in view, a
    /// noticed object is a one-time event). <see cref="Unspecified"/> (the default, and what game code that does not care leaves) is read from
    /// the <see cref="StimulusSense"/>: Vision as <see cref="Seen"/>, Hearing as <see cref="Heard"/>.
    /// </summary>
    public enum StimulusKind : byte
    {
        Unspecified,

        /// <summary>A character in view (<c>VisibleTarget.ToStimulus</c>): strength is the clarity, sent after every scan while it stays visible.</summary>
        Seen,

        /// <summary>An object (a body, an open door, an item) was noticed: sent once per viewer and object state, strength is the clarity.</summary>
        ObjectNoticed,

        /// <summary>A lamp or flashlight in view (<c>SeenLight.ToStimulus</c>, the light itself is the source).</summary>
        LightSeen,

        /// <summary>A spot light's beam is on the viewer's eye ("lit by a beam"): sent while it lasts, also when the lamp is behind the viewer.</summary>
        LitByBeam,

        /// <summary>A noise (<c>HeardNoise.ToStimulus</c>): strength is the dB above the listener's threshold, sent on every sample while it is heard.</summary>
        Heard,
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

        /// <summary>The variant of the sense (see <see cref="StimulusKind"/>). Unspecified is read from <see cref="Sense"/>.</summary>
        public StimulusKind Kind;
    }

    /// <summary>Receives stimuli from a perceiver (a listener, a viewer). An awareness model implements it.</summary>
    public interface IStimulusSink
    {
        void Receive(in Stimulus stimulus);
    }
}
