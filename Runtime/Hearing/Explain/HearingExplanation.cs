using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>Why a listener does or does not hear a noise (design 6.9). The first line that applies, in this order of the enum.</summary>
    public enum HearingVerdict
    {
        /// <summary>The level at the ear beats the effective threshold.</summary>
        Heard,

        /// <summary>Audible in principle but quieter than the listener's own threshold (with sleep) at the ear.</summary>
        BelowThreshold,

        /// <summary>Louder than the listener's threshold but hidden by a continuous noise or the ambient floor (<see cref="HearingExplanation.MaskedByEventId"/>).</summary>
        Masked,

        /// <summary>The wave front has not reached the ear yet.</summary>
        NotArrivedYet,

        /// <summary>The noise is over at the ear (envelope or release finished) or the event no longer exists.</summary>
        Ended,

        /// <summary>Too far: even in a straight line it is below the threshold, or beyond the profile's reach.</summary>
        OutOfRange,

        /// <summary>The walls and floors on every route cost more than the noise has (no path within its budget).</summary>
        NoPath,

        /// <summary>The listener ignores this faction (and the noise's category is not always heard).</summary>
        IgnoredFaction,

        /// <summary>The listener is deaf (incapacitated).</summary>
        Deaf,

        /// <summary>The noise's fill (or the listener's field) is still running: no answer yet, try again next frame.</summary>
        NotFilledYet,
    }

    /// <summary>Which route produced the level at the ear.</summary>
    public enum HearingPathKind
    {
        None,

        /// <summary>The noise's own field: from the source cell to the ear cell.</summary>
        EventField,

        /// <summary>The listener's field (design 6.8): from the noise's start cell (or the exit facing an outdoor noise) to the ear.</summary>
        ListenerField,

        /// <summary>Source and ear are both in the open air: a straight line.</summary>
        OutdoorStraightLine,

        /// <summary>Indoor source, ear in the open air: out through the exit facing the ear, then a straight line.</summary>
        Exit,
    }

    public enum PathFaceKind
    {
        /// <summary>A face inside the grid (wall, door, floor).</summary>
        Face,

        /// <summary>Where the sound left a volume for the open air.</summary>
        ExitFace,

        /// <summary>Where the sound came into a volume from the open air.</summary>
        EntryFace,
    }

    /// <summary>A place on the sound path that costs level.</summary>
    public struct PathFace
    {
        /// <summary>World position of the face centre.</summary>
        public Vector3 Position;

        /// <summary>Loss, dB.</summary>
        public float Db;

        /// <summary>Axis the sound crosses it along (0 = X, 1 = Y, 2 = Z), -1 = unknown (a hand-over through the open air).</summary>
        public int Axis;

        public PathFaceKind Kind;

        public override string ToString()
        {
            string axis = Axis switch { 0 => "x", 1 => "y", 2 => "z", _ => "?" };
            return $"{Kind} {Db:0.#} dB at ({Position.x:0.0}, {Position.y:0.0}, {Position.z:0.0}) along {axis}";
        }
    }

    /// <summary>
    /// The answer of <see cref="HearingWorld.Explain"/>: every number that went into one listener's verdict on one event. A debug object
    /// (allocates); nothing in the package builds it unless asked.
    /// </summary>
    public sealed class HearingExplanation
    {
        public HearingVerdict Verdict;
        public int EventId;
        public string EventName;
        public NoiseListener Listener;

        /// <summary>The event was gone (or finished) when this was taken last; the numbers are from the last time it could be explained.</summary>
        public bool EventEnded;

        /// <summary>Time of the explanation (the world's clock).</summary>
        public float Time;

        public float EventStartTime;

        /// <summary>Where the noise was filled from, and the ear.</summary>
        public Vector3 SourcePosition;

        public Vector3 EarPosition;

        /// <summary>Straight-line distance between them, m.</summary>
        public float StraightLineDistance;

        /// <summary>Length of the sound path, m (0 when there is none).</summary>
        public float PathLength;

        public HearingPathKind PathKind;

        // ---- level --------------------------------------------------------------------------------------------------------

        /// <summary>Level at 1 m, dB.</summary>
        public float SourceDb;

        /// <summary>Envelope gain at the ear now in dB (0 = full, -infinity = over; 0 until the wave arrives).</summary>
        public float EnvelopeGainDb;

        /// <summary>Loss from the distance, 20 log10(path), dB.</summary>
        public float DistanceLossDb;

        /// <summary>Loss from the faces on the path, dB (the sum of <see cref="Faces"/>, up to rounding).</summary>
        public float MaterialLossDb;

        /// <summary>
        /// Share of each face's loss this noise pays (1 = all; <see cref="NoiseProfile.MaterialLossScale"/>). <see cref="MaterialLossDb"/> and
        /// <see cref="Faces"/> already have it applied (faces crossed going down when <see cref="MaterialLossDownwardOnly"/>).
        /// </summary>
        public float MaterialLossScale = 1f;

        /// <summary>The scale applies only to faces crossed going down.</summary>
        public bool MaterialLossDownwardOnly;

        /// <summary>Source - distance - materials + envelope gain, dB (-infinity when the noise is over).</summary>
        public float LevelAtEarDb;

        // ---- threshold ----------------------------------------------------------------------------------------------------

        /// <summary>The listener's own threshold, dB.</summary>
        public float ListenerThresholdDb;

        /// <summary>Extra threshold while asleep, dB.</summary>
        public float SleepDb;

        /// <summary>Ambient floor: world ambient minus the masking margin (-infinity when the ambient is off), dB.</summary>
        public float AmbientFloorDb = float.NegativeInfinity;

        /// <summary>Loudest continuous noise at the ear minus the margin (-infinity when none or when this noise is that one), dB.</summary>
        public float MaskingFloorDb = float.NegativeInfinity;

        /// <summary>The continuous noise that sets <see cref="MaskingFloorDb"/> (0 = none) and its level at the ear.</summary>
        public int MaskedByEventId;

        public string MaskedByName;
        public float MaskerLevelDb;

        /// <summary>max(listener + sleep, ambient floor, masking floor), dB.</summary>
        public float EffectiveThresholdDb;

        /// <summary>Level at the ear minus the effective threshold, dB (positive = heard).</summary>
        public float MarginDb;

        // ---- path ---------------------------------------------------------------------------------------------------------

        /// <summary>When the wave front reaches the ear (event start + path / speed).</summary>
        public float ArrivalTime;

        /// <summary>The faces on the path that cost anything, from the source to the ear.</summary>
        public readonly List<PathFace> Faces = new();

        /// <summary>The path as points from the source to the ear (cell centres, openings), for drawing.</summary>
        public readonly List<Vector3> PathPoints = new();

        public bool IsHeard => Verdict == HearingVerdict.Heard;

        /// <summary>One line: verdict, level, threshold, margin.</summary>
        public string Summary() => Verdict switch
        {
            HearingVerdict.Heard or HearingVerdict.BelowThreshold or HearingVerdict.Masked =>
                $"{Verdict}: {LevelAtEarDb:0.0} dB at the ear, threshold {EffectiveThresholdDb:0.0} dB, margin {MarginDb:+0.0;-0.0}",
            HearingVerdict.NotArrivedYet => $"NotArrivedYet: the wave arrives at t={ArrivalTime:0.00} (now {Time:0.00}), {LevelAtEarDb:0.0} dB when it does",
            _ => Verdict.ToString(),
        };

        /// <summary>The whole breakdown, one fact per line.</summary>
        public override string ToString()
        {
            var sb = new StringBuilder(256);
            string listener = Listener != null ? Listener.name : "?";
            sb.Append("#").Append(EventId).Append(' ').Append(EventName).Append(" -> ").Append(listener).Append(": ").Append(Summary()).Append('\n');
            sb.Append("  level ").Append(LevelAtEarDb.ToString("0.0")).Append(" = source ").Append(SourceDb.ToString("0.0"))
                .Append(" - distance ").Append(DistanceLossDb.ToString("0.0")).Append(" - materials ").Append(MaterialLossDb.ToString("0.0"))
                .Append(MaterialLossScale < 1f ? $" (scale {MaterialLossScale:0.00}{(MaterialLossDownwardOnly ? ", downward only" : "")})" : "")
                .Append(" + envelope ").Append(EnvelopeGainDb.ToString("0.0")).Append('\n');
            sb.Append("  threshold ").Append(EffectiveThresholdDb.ToString("0.0")).Append(" = max(listener ").Append(ListenerThresholdDb.ToString("0.0"))
                .Append(" + sleep ").Append(SleepDb.ToString("0.0")).Append(", ambient floor ").Append(Format(AmbientFloorDb))
                .Append(", masking ").Append(Format(MaskingFloorDb));
            if (MaskedByEventId != 0)
                sb.Append(" by #").Append(MaskedByEventId).Append(' ').Append(MaskedByName).Append(" at ").Append(MaskerLevelDb.ToString("0.0")).Append(" dB");
            sb.Append(")\n");
            sb.Append("  path ").Append(PathKind).Append(' ').Append(PathLength.ToString("0.0")).Append(" m (straight ")
                .Append(StraightLineDistance.ToString("0.0")).Append(" m)");
            for (int i = 0; i < Faces.Count; i++)
                sb.Append("\n    ").Append(Faces[i]);
            return sb.ToString();
        }

        private static string Format(float db) => float.IsNegativeInfinity(db) ? "-" : db.ToString("0.0");
    }
}
