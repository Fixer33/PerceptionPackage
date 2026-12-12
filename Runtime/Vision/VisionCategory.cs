using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// Optional label of a seen object (body, open door, misplaced item...). Identity only: the package never acts on it; a viewer may list
    /// the categories it notices (<see cref="VisionViewer.NoticeCategories"/>). Turned into an int id at runtime for jobs.
    /// </summary>
    [CreateAssetMenu(fileName = "Vision Category", menuName = "Fixer33/Perception/Vision Category")]
    public sealed class VisionCategory : ScriptableObject
    {
        private static readonly IdRegistry Registry = new();
        [System.NonSerialized] private int _id;

        /// <summary>Runtime id 1..n, assigned on first use. Not stable between sessions: never save it.</summary>
        public int Id => Registry.GetId(this, ref _id);

        /// <summary>The mask bit of this category for the scan job (an id above the 64 that fit a mask matches every filter: the job only culls, <see cref="VisionViewer.IgnoresObject"/> decides).</summary>
        internal ulong MaskBit
        {
            get
            {
                int id = Id;
                IdMask.WarnIfOver(id, this);
                return id > IdMask.Limit ? ulong.MaxValue : IdMask.Bit(id);
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Registry.Clear();
    }
}
