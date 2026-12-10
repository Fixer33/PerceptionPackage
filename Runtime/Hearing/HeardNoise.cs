using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>One noise as a listener hears it.</summary>
    public struct HeardNoise
    {
        public int EventId;
        public Object Emitter;
        public Object Instigator;

        /// <summary>Level at the listener's ear, dB.</summary>
        public float LevelDb;

        /// <summary>How far above the listener's threshold it is, dB (always &gt; 0 for a heard noise).</summary>
        public float DbAboveThreshold;

        public float Salience;

        /// <summary>Where the listener thinks it came from: the source when it is in plain line, otherwise the last opening on the path (a doorway, the top of the stairs).</summary>
        public Vector3 PerceivedPosition;

        /// <summary>The real source position. For debugging and for games that want it; AI should normally use <see cref="PerceivedPosition"/>.</summary>
        public Vector3 ExactPosition;

        /// <summary>Length of the sound path, metres.</summary>
        public float PathLength;

        /// <summary>dB lost to walls, floors and doors on the path.</summary>
        public float MaterialLoss;

        /// <summary>What the old straight-line rule would give (source dB - 20 log10 distance), for comparison.</summary>
        public float StraightLineDb;

        public bool SourceInPlainLine;
    }
}
