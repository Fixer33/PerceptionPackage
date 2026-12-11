using UnityEngine;

namespace Fixer33.Perception
{
    /// <summary>
    /// Optional label of a noise (footstep, impact, voice, shout...). Identity only: the package never acts on it, listeners may list
    /// categories they always hear. Turned into an int id at runtime for jobs.
    /// </summary>
    [CreateAssetMenu(fileName = "Noise Category", menuName = "Fixer33/Perception/Noise Category")]
    public sealed class NoiseCategory : ScriptableObject
    {
        private static readonly IdRegistry Registry = new();
        [System.NonSerialized] private int _id;

        /// <summary>Runtime id 1..n, assigned on first use. Not stable between sessions: never save it.</summary>
        public int Id => Registry.GetId(this, ref _id);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Registry.Clear();
    }
}
