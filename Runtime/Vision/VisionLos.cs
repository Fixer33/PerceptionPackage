using System;
using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>The line-of-sight result of one target point for one viewer (design 7.0).</summary>
    public readonly struct VisionPointResult
    {
        public VisionPointResult(bool tested, bool visible, float transmission, Collider blocker, float distance = 0f, float angle = 0f,
            VisionCone cone = VisionCone.None)
        {
            Tested = tested;
            Visible = visible;
            Transmission = transmission;
            Blocker = blocker;
            Distance = distance;
            Angle = angle;
            Cone = cone;
        }

        /// <summary>Metres from the eye (0 when not tested).</summary>
        public float Distance { get; }

        /// <summary>Degrees between the eye's forward and the direction to the point (0 when not tested).</summary>
        public float Angle { get; }

        /// <summary>The cone the point was in when it was scanned (<see cref="VisionCone.None"/> when not tested).</summary>
        public VisionCone Cone { get; }

        /// <summary>The point was in a cone and its ray was cast. False for points outside both cones (they are not seen, nothing was measured).</summary>
        public bool Tested { get; }

        /// <summary>The ray reached the point (nothing in between, only see-through blockers, or the target's own collider) with transmission above 0.</summary>
        public bool Visible { get; }

        /// <summary>0..1: 1 = clear view, the product of the <see cref="PerceptionMaterialData.SightTransmission"/> of every see-through blocker passed. 0 when not visible.</summary>
        public float Transmission { get; }

        /// <summary>The collider that blocked the ray (for debugging); null when visible or not tested.</summary>
        public Collider Blocker { get; }
    }

    /// <summary>
    /// The line-of-sight result of one viewer for one target (design 7.0): per point visible / transmission / blocker, and a bit mask of the
    /// visible points (bit i = point i of the target; at most <see cref="MaxPoints"/> points are tested). Stateless: it holds no awareness or
    /// memory. A view into the viewer's result, replaced when a newer scan completes (read what you need in the frame you ask); it is only
    /// replaced once the new scan is complete, so a see-through hop in flight keeps showing the previous result (<see cref="Pending"/>).
    /// </summary>
    public readonly struct VisionTargetLos
    {
        /// <summary>Points per target that line of sight tests (the width of <see cref="VisibleMask"/>). Points beyond it are never seen (a warning is logged).</summary>
        public const int MaxPoints = 32;

        private readonly VisionLosRecord _record;
        private readonly int _generation;

        internal VisionTargetLos(VisionLosRecord record)
        {
            _record = record;
            _generation = record.Generation;
        }

        /// <summary>False for a default struct or when the result was dropped (the target left the viewer's cones, the viewer was disabled).</summary>
        public bool IsValid => _record != null && _record.Generation == _generation;

        public VisionViewer Viewer => IsValid ? _record.Viewer : null;
        public VisionTarget Target => IsValid ? _record.Target : null;

        /// <summary>Bit i set = point i is visible (<see cref="VisionPointResult.Visible"/>).</summary>
        public uint VisibleMask => IsValid ? _record.VisibleMask : 0u;

        /// <summary>Bit i set = point i was in a cone and was tested.</summary>
        public uint TestedMask => IsValid ? _record.TestedMask : 0u;

        public int VisiblePointCount => CountBits(VisibleMask);

        public bool AnyVisible => VisibleMask != 0u;

        /// <summary>World time (<see cref="VisionWorld.Now"/>) of the scan this result is from.</summary>
        public float Time => IsValid ? _record.Time : 0f;

        /// <summary>A newer scan of this pair is still waiting for a see-through follow-up ray; this result is the previous one.</summary>
        public bool Pending => IsValid && _record.InFlight > 0;

        /// <summary>The points of the target that line of sight covers (its point count, at most <see cref="MaxPoints"/>).</summary>
        public int PointCount => IsValid && _record.Target != null ? Math.Min(_record.Target.PointCount, MaxPoints) : 0;

        public bool IsVisible(int point) => IsValid && (uint)point < MaxPoints && (_record.VisibleMask & (1u << point)) != 0u;

        /// <summary>The result of point <paramref name="point"/> (an untested, invisible one for an index out of range or an invalid result).</summary>
        public VisionPointResult GetPoint(int point)
        {
            if (!IsValid || (uint)point >= MaxPoints)
                return default;

            // The arrays are pooled and swapped between scans: what an untested point holds is left over from an older scan, so it is not read.
            uint bit = 1u << point;
            if ((_record.TestedMask & bit) == 0u)
                return default;

            return new VisionPointResult(true, (_record.VisibleMask & bit) != 0u, _record.Transmission[point], _record.Blocker[point],
                _record.Distance[point], _record.Angle[point], _record.Cone[point]);
        }

        /// <summary>Sum of the weights of the visible points (what the clarity step divides by <see cref="VisionTarget.TotalWeight"/>).</summary>
        public float VisibleWeight
        {
            get
            {
                if (!IsValid || _record.Target == null)
                    return 0f;

                float total = 0f;
                uint mask = _record.VisibleMask;
                for (int i = 0; mask != 0u; i++, mask >>= 1)
                {
                    if ((mask & 1u) != 0u && _record.Target.TryGetPoint(i, out _, out float weight))
                        total += weight;
                }

                return total;
            }
        }

        /// <summary>Visible parts: <see cref="VisibleWeight"/> / the target's total weight, 0..1 (0 for a target without weight).</summary>
        public float VisibleFraction
        {
            get
            {
                if (!IsValid || _record.Target == null)
                    return 0f;
                float total = _record.Target.TotalWeight;
                return total > 0f ? Mathf.Clamp01(VisibleWeight / total) : 0f;
            }
        }

        private static int CountBits(uint value)
        {
            int count = 0;
            for (; value != 0u; value &= value - 1u)
                count++;
            return count;
        }
    }

    /// <summary>The committed line-of-sight result of one viewer x target pair. Pooled; <see cref="Generation"/> changes when it is released.</summary>
    internal sealed class VisionLosRecord
    {
        public int Generation;
        public VisionViewer Viewer;
        public VisionTarget Target;
        public uint VisibleMask;
        public uint TestedMask;
        public float Time;

        /// <summary>Id of the scan the committed result is from (scans commit in order: an older one never replaces a newer one).</summary>
        public int CommittedId;

        /// <summary>Scans of this pair that are not complete yet.</summary>
        public int InFlight;

        /// <summary>The viewer's scan number this pair was last a candidate in (the pair is dropped when a scan did not touch it).</summary>
        public int TouchedScan;

        /// <summary>The viewer's <see cref="VisionViewer.Visible"/> list held this target after its last rebuild (what decides seen / lost events).</summary>
        public bool WasVisible;

        /// <summary>
        /// The target was in <see cref="VisionViewer.Visible"/> as a character after the last rebuild (announced with TargetSeen, owed a TargetLost).
        /// Kept apart from <see cref="WasVisible"/> so a target whose <see cref="VisionTarget.Kind"/> changes while in view (a guard goes down
        /// and becomes a body, the body gets up) is lost / seen as a character.
        /// </summary>
        public bool WasCharacter;

        public float[] Transmission = new float[VisionTargetLos.MaxPoints];
        public Collider[] Blocker = new Collider[VisionTargetLos.MaxPoints];

        /// <summary>The candidate data of each tested point (from the scan job): what the clarity step needs next to the ray results.</summary>
        public float[] Distance = new float[VisionTargetLos.MaxPoints];

        public float[] Angle = new float[VisionTargetLos.MaxPoints];
        public VisionCone[] Cone = new VisionCone[VisionTargetLos.MaxPoints];
    }

    /// <summary>A scan of one viewer x target pair that is being worked out (rays in flight). Pooled.</summary>
    internal sealed class VisionLosWork
    {
        public int Id;
        public VisionViewer Viewer;
        public VisionTarget Target;
        public VisionLosRecord Record;
        public int RecordGeneration;
        public float Time;
        public uint VisibleMask;
        public uint TestedMask;

        /// <summary>Follow-up rays waiting, plus 1 while the first rays are still being read.</summary>
        public int Unresolved;

        public float[] Transmission = new float[VisionTargetLos.MaxPoints];
        public Collider[] Blocker = new Collider[VisionTargetLos.MaxPoints];
        public float[] Distance = new float[VisionTargetLos.MaxPoints];
        public float[] Angle = new float[VisionTargetLos.MaxPoints];
        public VisionCone[] Cone = new VisionCone[VisionTargetLos.MaxPoints];
    }

    /// <summary>A ray continued past a see-through blocker: cast in the next batch from <see cref="Origin"/> toward <see cref="PointPosition"/>.</summary>
    internal struct VisionHopRay
    {
        public VisionLosWork Work;
        public int Point;
        public Vector3 PointPosition;
        public Vector3 Origin;
        public float Transmission;
        public int Hops;

        /// <summary>Colliders of the viewer's own target passed so far (they cost no hop).</summary>
        public int SelfPasses;

        public int Mask;
    }

    /// <summary>Pools of the managed result objects: nothing is allocated per frame once they have grown to the scene's size.</summary>
    internal static class VisionLosPool
    {
        private static readonly Stack<VisionLosRecord> Records = new();
        private static readonly Stack<VisionLosWork> Works = new();

        public static VisionLosRecord AcquireRecord(VisionViewer viewer, VisionTarget target)
        {
            VisionLosRecord record = Records.Count > 0 ? Records.Pop() : new VisionLosRecord();
            record.Viewer = viewer;
            record.Target = target;
            record.VisibleMask = 0u;
            record.TestedMask = 0u;
            record.Time = 0f;
            record.CommittedId = 0;
            record.InFlight = 0;
            record.TouchedScan = 0;
            record.WasVisible = false;
            record.WasCharacter = false;
            Array.Clear(record.Transmission, 0, record.Transmission.Length);
            Array.Clear(record.Blocker, 0, record.Blocker.Length);
            return record;
        }

        public static void ReleaseRecord(VisionLosRecord record)
        {
            record.Generation++;
            record.Viewer = null;
            record.Target = null;
            Array.Clear(record.Blocker, 0, record.Blocker.Length);
            Records.Push(record);
        }

        public static VisionLosWork AcquireWork()
        {
            VisionLosWork work = Works.Count > 0 ? Works.Pop() : new VisionLosWork();
            work.VisibleMask = 0u;
            work.TestedMask = 0u;
            work.Unresolved = 0;
            Array.Clear(work.Transmission, 0, work.Transmission.Length);
            Array.Clear(work.Blocker, 0, work.Blocker.Length);
            return work;
        }

        public static void ReleaseWork(VisionLosWork work)
        {
            work.Viewer = null;
            work.Target = null;
            work.Record = null;
            Array.Clear(work.Blocker, 0, work.Blocker.Length);
            Works.Push(work);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Records.Clear();
            Works.Clear();
        }
    }
}
