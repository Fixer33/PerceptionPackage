using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>What one zone did to one point of a target (<see cref="VisionStealthContribution.State"/>).</summary>
    public enum StealthZoneState
    {
        /// <summary>The zone's factor is the point's stealth factor (the first zone by priority, then the lowest factor).</summary>
        Applies,

        /// <summary>
        /// The point is inside, but another zone wins (a higher priority, or a lower factor), or the zone is past the
        /// <see cref="StealthZone.MaxZonesPerPoint"/> (4) best ones a point remembers, so it never counts.
        /// </summary>
        Overlapped,

        /// <summary>The point is closer to the eye than the zone's <see cref="StealthZone.MinDistance"/>: no effect.</summary>
        TooClose,

        /// <summary>The viewer's eye is inside this zone and the viewer ignores the zones it is in (<see cref="VisionViewer.IgnoreOwnStealthZones"/>).</summary>
        ViewerInside,
    }

    /// <summary>One zone that contains a point of a target (for the target's faction), and what it did.</summary>
    public struct VisionStealthContribution
    {
        public StealthZone Zone;
        public StealthZoneState State;
    }

    /// <summary>
    /// The zones around the test points of a target, remembered per point (shared by every viewer: the lists do not depend on who looks).
    /// A point's list is made again only when the point moved or a zone registered, unregistered, moved or changed.
    /// </summary>
    internal sealed class VisionStealthState
    {
        private const int Points = VisionTargetLos.MaxPoints;

        public readonly Vector3[] Positions = new Vector3[Points];
        public readonly int[] PointVersion = new int[Points];
        public readonly byte[] Counts = new byte[Points];
        public readonly StealthZone[] Zones = new StealthZone[Points * StealthZone.MaxZonesPerPoint];
        public Faction Faction;
        public bool Initialized;

        public void Reset(Faction faction)
        {
            Faction = faction;
            Initialized = true;
            for (int i = 0; i < Points; i++)
            {
                PointVersion[i] = -1;
                Counts[i] = 0;
            }
        }

        /// <summary>Makes the zone list of point <paramref name="index"/> when it is stale: the zones that hide this target's faction and contain the point, best first.</summary>
        public void Refresh(int index, Vector3 position, int version, List<StealthZone> zones)
        {
            if (PointVersion[index] == version && Positions[index] == position)
                return;

            Positions[index] = position;
            PointVersion[index] = version;
            int baseIndex = index * StealthZone.MaxZonesPerPoint;
            int count = 0;
            for (int z = 0; z < zones.Count; z++)
            {
                StealthZone zone = zones[z];
                if (zone == null || !zone.Affects(Faction) || !zone.ContainsCached(position))
                    continue;

                // Insert sorted: higher priority first, then the lower factor.
                int at = count;
                while (at > 0 && Better(zone, Zones[baseIndex + at - 1]))
                    at--;
                if (at >= StealthZone.MaxZonesPerPoint)
                    continue;

                int last = Mathf.Min(count, StealthZone.MaxZonesPerPoint - 1);
                for (int k = last; k > at; k--)
                    Zones[baseIndex + k] = Zones[baseIndex + k - 1];
                Zones[baseIndex + at] = zone;
                count = Mathf.Min(count + 1, StealthZone.MaxZonesPerPoint);
            }

            for (int k = count; k < StealthZone.MaxZonesPerPoint; k++)
                Zones[baseIndex + k] = null;
            Counts[index] = (byte)count;
        }

        /// <summary>Zone a wins over zone b: a higher priority, or the same priority and a lower factor.</summary>
        public static bool Better(StealthZone a, StealthZone b) =>
            a.Priority != b.Priority ? a.Priority > b.Priority : a.Factor < b.Factor;
    }

    // Stealth zones (design 7.0, "Stealth zones as built"): a clarity factor per target point from the zones around it. The zone lists of a
    // target's points are cached on the target (shared by all viewers); the viewer-dependent rules (minimum distance, the viewer's own
    // zones) are applied on top, per rebuilt result. Nothing is allocated once a target has its cache; nothing runs without zones.
    public sealed partial class VisionWorld
    {
        private readonly float[] _stealthScratch = new float[VisionTargetLos.MaxPoints];
        private int _stealthStamp = -1;

        /// <summary>
        /// The stealth factor of every visible point of <paramref name="target"/> for an eye at <paramref name="eye"/> (1 = no zone), in a
        /// scratch array valid until the next call; null when there are no zones (or nothing is visible). <paramref name="distance"/> is the
        /// per-point distance from the eye (the scan's), <paramref name="ignoreOwn"/> skips the zones the eye is inside.
        /// </summary>
        internal float[] ResolveStealth(Vector3 eye, bool ignoreOwn, VisionTarget target, uint visibleMask, float[] distance, bool refresh)
        {
            List<StealthZone> zones = StealthZone.Registry;
            if (zones.Count == 0 || target == null || visibleMask == 0u)
                return null;

            if (refresh || _stealthStamp != _stamp)
            {
                StealthZone.RefreshAll();
                _stealthStamp = _stamp;
            }

            VisionStealthState state = target.GetStealthState();
            Faction faction = target.Faction;
            if (!state.Initialized || state.Faction != faction)
                state.Reset(faction);

            int version = StealthZone.StateVersion;
            float[] result = _stealthScratch;
            for (int i = 0; i < result.Length; i++)
                result[i] = 1f;

            int count = math.min(target.PointCount, VisionTargetLos.MaxPoints);
            for (int i = 0; i < count; i++)
            {
                if ((visibleMask & (1u << i)) == 0u || !target.TryGetPoint(i, out Vector3 position, out _))
                    continue;

                state.Refresh(i, position, version, zones);
                int found = state.Counts[i];
                if (found == 0)
                    continue;

                int baseIndex = i * StealthZone.MaxZonesPerPoint;
                for (int k = 0; k < found; k++)
                {
                    StealthZone zone = state.Zones[baseIndex + k];
                    if (zone == null || distance[i] < zone.MinDistance || (ignoreOwn && zone.ContainsCached(eye)))
                        continue;
                    result[i] = zone.Factor;
                    break;
                }
            }

            return result;
        }

        /// <summary>
        /// Every zone around a point of a target and what it does for an eye at <paramref name="eye"/> (Explain: fresh, allocates). The first
        /// <see cref="StealthZoneState.Applies"/> entry decides the point's stealth factor, which is returned (1 = none).
        /// </summary>
        internal float DescribeStealth(Vector3 eye, bool ignoreOwn, VisionTarget target, Vector3 position, float distance, out VisionStealthContribution[] contributions)
        {
            var found = new List<StealthZone>();
            IReadOnlyList<StealthZone> zones = StealthZone.All;
            for (int i = 0; i < zones.Count; i++)
            {
                StealthZone zone = zones[i];
                if (zone != null && zone.Affects(target.Faction) && zone.ContainsCached(position))
                    found.Add(zone);
            }

            found.Sort((a, b) => a == b ? 0 : VisionStealthState.Better(a, b) ? -1 : VisionStealthState.Better(b, a) ? 1 : 0);
            contributions = new VisionStealthContribution[found.Count];
            float factor = 1f;
            bool decided = false;
            for (int i = 0; i < found.Count; i++)
            {
                StealthZone zone = found[i];
                StealthZoneState state;
                if (distance < zone.MinDistance)
                    state = StealthZoneState.TooClose;
                else if (ignoreOwn && zone.ContainsCached(eye))
                    state = StealthZoneState.ViewerInside;
                else if (decided || i >= StealthZone.MaxZonesPerPoint)
                    state = StealthZoneState.Overlapped; // past the zones a point remembers, the scan never reaches it either
                else
                {
                    state = StealthZoneState.Applies;
                    decided = true;
                    factor = zone.Factor;
                }

                contributions[i] = new VisionStealthContribution { Zone = zone, State = state };
            }

            return factor;
        }
    }
}
