using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// What <see cref="NoiseEmitter.Released"/> reports on every <see cref="NoiseEmitter.Emit()"/> and
    /// <see cref="NoiseEmitter.StartContinuous"/>, wherever the emitter runs (own-noise HUD bar).
    /// </summary>
    public readonly struct NoiseRelease
    {
        public readonly NoiseEmitter Emitter;
        public readonly NoiseProfile Profile;
        public readonly float LevelDb;
        public readonly Vector3 Position;
        public readonly Faction Faction;
        public readonly NoiseCategory Category;
        public readonly bool IsContinuous;

        /// <summary>The event in the world; null without a world or when nobody can hear it.</summary>
        public readonly NoiseEvent Event;

        public NoiseRelease(NoiseEmitter emitter, NoiseProfile profile, float levelDb, Vector3 position, Faction faction,
            NoiseCategory category, bool isContinuous, NoiseEvent noiseEvent)
        {
            Emitter = emitter;
            Profile = profile;
            LevelDb = levelDb;
            Position = position;
            Faction = faction;
            Category = category;
            IsContinuous = isContinuous;
            Event = noiseEvent;
        }
    }
}
