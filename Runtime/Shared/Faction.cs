using UnityEngine;

namespace Fixer33.Perception
{
    /// <summary>
    /// Identity of a side (guards, civilians, players). Carries no data: emitters and vision targets name one, listeners and viewers may
    /// ignore some (cheap culling only; what a faction means is decided by the game). Turned into an int id at runtime for jobs.
    /// </summary>
    [CreateAssetMenu(fileName = "Faction", menuName = "Fixer33/Perception/Faction")]
    public sealed class Faction : ScriptableObject
    {
        private static readonly IdRegistry Registry = new();
        [System.NonSerialized] private int _id;

        /// <summary>Runtime id 1..n, assigned on first use. Not stable between sessions: never save it.</summary>
        public int Id => Registry.GetId(this, ref _id);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Registry.Clear();
    }
}
