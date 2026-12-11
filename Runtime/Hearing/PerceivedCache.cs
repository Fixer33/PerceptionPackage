using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Per-listener memory of where each noise seems to come from (design 6.4): the perceived-position walk runs once per event and
    /// <see cref="NoiseEvent.FieldVersion"/> and ear cell, then the result is reused. A refilled event has a new version and a listener that
    /// moved to another cell has a new ear cell, so both are walked again.
    /// </summary>
    /// <remarks>
    /// Native memory (an unsafe hash map made on first use) so the batched sampling job (design 6.10) can read it. While a batch that reads
    /// it is in flight the world <see cref="Lock"/>s it: <see cref="Clear"/> and <see cref="Dispose"/> then wait for the unlock. The main
    /// thread writes it only outside a batch (the collector, direct sampling). Freed by <see cref="Dispose"/> or, as a last resort, the finalizer.
    /// </remarks>
    public sealed class PerceivedCache : IDisposable
    {
        internal struct Entry
        {
            public int Version;
            public int3 EarCell;
            public float3 Position;
            public int Plain;

            /// <summary>Radius of the position error, from the margin when the event was first heard; it stays for the event's life.</summary>
            public float Radius;
        }

        private UnsafeParallelHashMap<int, Entry> _map;
        private int _locks;
        private bool _clearAfterUnlock;
        private bool _disposeAfterUnlock;

        public int Count => _map.IsCreated ? _map.Count() : 0;

        /// <summary>The cached position of this event, only when it was computed for this field version and ear cell.</summary>
        internal bool TryGet(int eventId, int fieldVersion, int3 earCell, out (Vector3 position, bool plain) perceived, out float radius)
        {
            if (_map.IsCreated && _map.TryGetValue(eventId, out Entry entry) && entry.Version == fieldVersion && math.all(entry.EarCell == earCell))
            {
                perceived = (entry.Position, entry.Plain != 0);
                radius = entry.Radius;
                return true;
            }

            perceived = default;
            radius = 0f;
            return false;
        }

        /// <summary>The position-error radius this event was first heard with (any field version and ear cell); false when it was never cached.</summary>
        internal bool TryGetRadius(int eventId, out float radius)
        {
            if (_map.IsCreated && _map.TryGetValue(eventId, out Entry entry))
            {
                radius = entry.Radius;
                return true;
            }

            radius = 0f;
            return false;
        }

        /// <summary>The cached position of this event for any field version and ear cell (stale is better than nothing while the grid is being written).</summary>
        internal bool TryGetAny(int eventId, out (Vector3 position, bool plain) perceived, out float radius)
        {
            if (_map.IsCreated && _map.TryGetValue(eventId, out Entry entry))
            {
                perceived = (entry.Position, entry.Plain != 0);
                radius = entry.Radius;
                return true;
            }

            perceived = default;
            radius = 0f;
            return false;
        }

        /// <summary>Stores a position (with its error already applied) and the radius of that error.</summary>
        internal void Set(int eventId, int fieldVersion, int3 earCell, (Vector3 position, bool plain) perceived, float radius)
        {
            EnsureCreated();
            _map[eventId] = new Entry { Version = fieldVersion, EarCell = earCell, Position = perceived.position, Plain = perceived.plain ? 1 : 0, Radius = radius };
        }

        public bool Contains(int eventId) => _map.IsCreated && _map.ContainsKey(eventId);

        public bool Remove(int eventId) => _map.IsCreated && _map.Remove(eventId);

        /// <summary>Forgets everything (after the batch that reads this cache is collected, if one is in flight).</summary>
        public void Clear()
        {
            if (_locks > 0)
            {
                _clearAfterUnlock = true;
                return;
            }

            if (_map.IsCreated)
                _map.Clear();
        }

        /// <summary>
        /// Removes the entries of events that are no longer active (<paramref name="scratch"/> is reused: no allocation). Main thread, no
        /// batch in flight.
        /// </summary>
        internal void RemoveInactive(HearingWorld world, System.Collections.Generic.List<int> scratch)
        {
            if (!_map.IsCreated || _map.IsEmpty)
                return;

            scratch.Clear();
            foreach (KeyValue<int, Entry> pair in _map)
            {
                if (!world.IsActive(pair.Key))
                    scratch.Add(pair.Key);
            }

            for (int i = 0; i < scratch.Count; i++)
                _map.Remove(scratch[i]);
            scratch.Clear();
        }

        /// <summary>The read-only map a job looks cached positions up in (made on first use).</summary>
        internal UnsafeParallelHashMap<int, Entry>.ReadOnly AsReadOnly()
        {
            EnsureCreated();
            return _map.AsReadOnly();
        }

        /// <summary>A batch is reading this cache: it must not be cleared or freed until <see cref="Unlock"/>.</summary>
        internal void Lock() => _locks++;

        internal void Unlock()
        {
            if (--_locks > 0)
                return;

            _locks = 0;
            if (_disposeAfterUnlock)
            {
                _disposeAfterUnlock = false;
                Free();
            }
            else if (_clearAfterUnlock && _map.IsCreated)
            {
                _map.Clear();
            }

            _clearAfterUnlock = false;
        }

        internal bool IsLocked => _locks > 0;

        private void EnsureCreated()
        {
            if (!_map.IsCreated)
                _map = new UnsafeParallelHashMap<int, Entry>(16, Allocator.Persistent);
        }

        /// <summary>Frees the native memory (after the batch that reads it, if one is in flight). The cache is empty and usable afterwards.</summary>
        public void Dispose()
        {
            GC.SuppressFinalize(this);
            if (_locks > 0)
            {
                _disposeAfterUnlock = true;
                return;
            }

            Free();
        }

        private void Free()
        {
            if (_map.IsCreated)
                _map.Dispose();
            _map = default;
        }

        ~PerceivedCache()
        {
            if (_map.IsCreated)
                _map.Dispose();
        }
    }
}
