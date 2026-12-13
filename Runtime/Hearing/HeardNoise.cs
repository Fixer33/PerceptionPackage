using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>One noise as a listener hears it.</summary>
    public struct HeardNoise
    {
        public int EventId;
        public Object Emitter;
        public Object Instigator;
        public Faction Faction;
        public NoiseCategory Category;

        /// <summary>Level at the listener's ear now (source level, distance, materials and envelope gain), dB.</summary>
        public float LevelDb;

        /// <summary>
        /// How far above the listener's effective threshold it is, dB (always &gt; 0 for a heard noise). The effective threshold is the
        /// listener's threshold plus sleep, raised by masking and the ambient floor.
        /// </summary>
        public float DbAboveThreshold;

        /// <summary>The effective threshold this noise had to beat, dB.</summary>
        public float EffectiveThresholdDb;

        /// <summary>How sudden or alarming it is, 0..1, after this listener's habituation.</summary>
        public float Salience;

        /// <summary>Where the listener thinks it came from: the source when it is in plain line, otherwise the last opening on the path (a doorway, the top of the stairs).</summary>
        public Vector3 PerceivedPosition;

        /// <summary>
        /// Radius, metres, the perceived position may be off by: the listener's error scaled by how far above its threshold the noise was when
        /// first heard (0 = exact, or errors off). <see cref="ExactPosition"/> is never changed.
        /// </summary>
        public float PositionError;

        /// <summary>
        /// The source position the sound path was measured from: <see cref="NoiseEvent.FieldPosition"/>. For a pulse that is the real
        /// position; for a moving continuous source it is where the emitter was at the last refill (the same position the level, the wave
        /// arrival and <see cref="PerceivedPosition"/> are based on, so they stay consistent). For debugging and for games that want it;
        /// AI should normally use <see cref="PerceivedPosition"/>. The live position is <see cref="NoiseEvent.Position"/>.
        /// </summary>
        public Vector3 ExactPosition;

        /// <summary>Length of the sound path, metres.</summary>
        public float PathLength;

        /// <summary>dB lost to walls, floors and doors on the path.</summary>
        public float MaterialLoss;

        /// <summary>What the old straight-line rule would give (source dB - 20 log10 distance), for comparison.</summary>
        public float StraightLineDb;

        public bool SourceInPlainLine;

        /// <summary>When the wave front of the event reached this ear (start time + path length / speed).</summary>
        public float ArrivalTime;

        public bool IsContinuous;

        /// <summary>Time of the sample that produced this result.</summary>
        public float SampleTime;

        /// <summary>The result as a shared <see cref="Stimulus"/>: strength is <see cref="DbAboveThreshold"/>, position the perceived one.</summary>
        public Stimulus ToStimulus() => new()
        {
            Sense = StimulusSense.Hearing,
            Kind = StimulusKind.Heard,
            Source = Emitter,
            Instigator = Instigator,
            Faction = Faction,
            Category = Category,
            Position = PerceivedPosition,
            Strength = DbAboveThreshold,
            Salience = Salience,
            Time = SampleTime,
            EventId = EventId,
        };
    }
}
