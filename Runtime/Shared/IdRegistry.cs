using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception
{
    /// <summary>
    /// Hands out small runtime ids (1..n, 0 = none) to identity assets so jobs can filter with integers and 64-bit masks.
    /// An id is assigned on first use. The slot of a destroyed asset is reused, so tests and scenes that create assets over and over
    /// do not run out of the 64 maskable ids.
    /// </summary>
    internal sealed class IdRegistry
    {
        private readonly List<ScriptableObject> _items = new();

        public int GetId(ScriptableObject item, ref int cached)
        {
            if (cached > 0 && cached <= _items.Count && ReferenceEquals(_items[cached - 1], item))
                return cached;

            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i] == null) // destroyed (Unity null): take the slot
                {
                    _items[i] = item;
                    return cached = i + 1;
                }
            }

            _items.Add(item);
            return cached = _items.Count;
        }

        public void Clear() => _items.Clear();
    }

    /// <summary>64-bit masks over faction and category ids (ids 1..64; more are never filtered).</summary>
    internal static class IdMask
    {
        public const int Limit = 64;
        private static bool _warned;

        /// <summary>The mask bit of an id; 0 for "none" (id 0) and for ids above <see cref="Limit"/> (never filtered).</summary>
        public static ulong Bit(int id) => id >= 1 && id <= Limit ? 1UL << (id - 1) : 0UL;

        /// <summary>
        /// Like <see cref="Bit"/>, but an id above <see cref="Limit"/> matches every mask (all bits set): for the "always" side of a cut, where a
        /// missing bit would drop something the exact check keeps. The job only culls; the main thread decides.
        /// </summary>
        public static ulong Wide(int id) => id > Limit ? ulong.MaxValue : Bit(id);

        public static void WarnIfOver(int id, Object asset)
        {
            if (id <= Limit || _warned)
                return;

            _warned = true;
            Debug.LogWarning($"[Perception] '{asset.name}' got id {id}: only {Limit} factions and {Limit} noise categories fit the filter masks, " +
                             "the rest are never ignored or always heard.", asset);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _warned = false;
    }
}
