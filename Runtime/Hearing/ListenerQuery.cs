using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>What <see cref="HearingWorld.Sample(in ListenerQuery, List{HeardNoise}, PerceivedCache)"/> needs to know about an ear.</summary>
    public struct ListenerQuery
    {
        public Vector3 Ear;

        /// <summary>The listener's threshold including the sleep penalty, dB. Masking and the ambient floor can only raise it.</summary>
        public float ThresholdDb;

        /// <summary>A continuous noise masks everything quieter than itself minus this, dB.</summary>
        public float MaskingMarginDb;

        /// <summary>Mask over faction ids (see <see cref="Faction.Id"/>): events of these factions are skipped...</summary>
        public ulong IgnoredFactions;

        /// <summary>...unless their category is in this mask.</summary>
        public ulong AlwaysHearCategories;

        /// <summary>Optional, per listener: the time each event was first heard, for habituation. The world adds entries; the owner prunes them.</summary>
        public Dictionary<int, float> FirstHeard;

        /// <summary>Perceived-position error of a noise just above the threshold, metres; 0 = exact (see <see cref="NoiseListener.PositionErrorAtThreshold"/>).</summary>
        public float PositionErrorAtThreshold;

        /// <summary>Margin above the threshold at which the error has faded to nothing, dB.</summary>
        public float PositionErrorFadeDb;

        /// <summary>Seed of the offsets (with the event id).</summary>
        public uint PositionErrorSeed;

        /// <summary>The listener asking (its listener field is used, design 6.8); null = the ear only (a field filled from the same ear cell is used if any).</summary>
        internal NoiseListener Listener;

        public static ListenerQuery Plain(Vector3 ear, float thresholdDb) => new()
        {
            Ear = ear,
            ThresholdDb = thresholdDb,
            MaskingMarginDb = NoiseListener.DefaultMaskingMarginDb,
        };
    }
}
