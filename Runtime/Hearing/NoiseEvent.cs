using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>Everything the world needs to start an event (from a profile, or ad hoc).</summary>
    internal unsafe struct NoiseSpec
    {
        public NoiseProfile Profile;
        public float LevelDb;

        /// <summary>The level the fill is sized for: the level itself for a pulse, max(profile level, level) for a continuous noise.</summary>
        public float SizingDb;

        public float MaxRadius;
        public bool Continuous;
        public float EnvelopeSeconds;

        /// <summary>Envelope table (<see cref="NoiseProfile.EnvelopeSamples"/> gains) owned by the world; null = flat gain 1.</summary>
        public float* Table;

        public float ReleaseSeconds;
        public float Speed;
        public float Salience;
        public float HalfLife;
        public Faction Faction;
        public NoiseCategory Category;

        /// <summary>Share of each face's loss the noise pays, 0..1 (1 = all; an ad-hoc noise is always 1).</summary>
        public float LossScale;

        /// <summary>The scale applies only to faces crossed going down.</summary>
        public bool DownwardOnly;
    }

    /// <summary>
    /// One released noise: where, how loud, who made it, its envelope and its own field (native, owned by <see cref="HearingWorld"/>).
    /// </summary>
    public sealed unsafe class NoiseEvent
    {
        private static int _nextId = 1;

        public int Id { get; }

        /// <summary>The live source position. A continuous event follows its emitter; the field is refilled when it changes cell and stays where it was filled until then (<see cref="FieldPosition"/>).</summary>
        public Vector3 Position { get; internal set; }

        /// <summary>Level at 1 m, dB. For a continuous noise the live level (<see cref="NoiseEmitter.SetLevel"/>).</summary>
        public float SourceDb { get; internal set; }

        /// <summary>Same as <see cref="SourceDb"/>, named for continuous noises.</summary>
        public float CurrentLevelDb => SourceDb;

        /// <summary>The level the latest fill was sized for (a continuous noise louder than this needs a refill).</summary>
        public float FieldSizedDb { get; internal set; }

        public float Salience { get; }
        public float StartTime { get; }

        /// <summary>When a continuous noise was stopped; +infinity while it plays (and for pulses).</summary>
        public float StopTime { get; internal set; } = float.PositiveInfinity;

        /// <summary>The component that released it (usually a <see cref="NoiseEmitter"/>). May be null.</summary>
        public Object Emitter { get; }

        /// <summary>Who is to blame, when that is not the emitter (a player slamming a door). May be null = unknown.</summary>
        public Object Instigator { get; }

        /// <summary>The profile it was released with; null for an ad-hoc noise.</summary>
        public NoiseProfile Profile { get; }

        public Faction Faction { get; }
        public NoiseCategory Category { get; }

        /// <summary>Runtime id of <see cref="Faction"/>, 0 = none.</summary>
        public int FactionId { get; }

        /// <summary>Runtime id of <see cref="Category"/>, 0 = none.</summary>
        public int CategoryId { get; }

        public NoiseMode Mode => IsContinuous ? NoiseMode.Continuous : NoiseMode.Pulse;
        public bool IsContinuous { get; }

        /// <summary>Share of each face's loss this noise pays (1 = all). Below 1 it never uses listener fields (see <see cref="UsesListenerFields"/>).</summary>
        public float MaterialLossScale { get; }

        /// <summary>The scale applies only to faces the sound crosses going down (-Y moves from the source).</summary>
        public bool DownwardOnly { get; }

        /// <summary>
        /// Listener fields are filled from the ear and shared by every noise, so they cannot carry a per-noise (or per-direction) loss scale:
        /// a noise with a scale below 1 always fills on its own (design 6.8).
        /// </summary>
        public bool UsesListenerFields => MaterialLossScale >= 1f;

        /// <summary>A continuous noise that has not been stopped yet.</summary>
        public bool IsPlaying => IsContinuous && float.IsPositiveInfinity(StopTime);

        /// <summary>Pulse: its length. Continuous: the attack length (the table covers this, then gain 1 holds).</summary>
        public float EnvelopeSeconds { get; }

        /// <summary>Continuous only: the fade-out after the stop reaches an ear.</summary>
        public float ReleaseSeconds { get; }

        /// <summary>Wave speed in m/s, 0 = instant.</summary>
        public float PropagationSpeed { get; }

        public float HabituationHalfLife { get; }

        /// <summary>Time of the event's last possible sound at its farthest point (+infinity while a continuous noise plays).</summary>
        public float EndTime
        {
            get
            {
                float travel = PropagationSpeed > 0f ? MaxPathLength / PropagationSpeed : 0f;
                if (!IsContinuous)
                    return StartTime + EnvelopeSeconds + travel;
                return float.IsPositiveInfinity(StopTime) ? float.PositiveInfinity : StopTime + ReleaseSeconds + travel;
            }
        }

        /// <summary>Cells the current field settled (0 until complete).</summary>
        public int CellsSettled { get; private set; }

        /// <summary>Wall-clock fill time in ms of the current field when it ran synchronously; -1 when it ran as a scheduled job.</summary>
        public double FillMilliseconds { get; private set; } = -1;

        /// <summary>
        /// True once the first fill has finished and been collected. A scheduled fill is never waited for: it is collected in the first
        /// <see cref="HearingWorld"/> update or sample after its job is done, so a noise is heard from the next frame on.
        /// </summary>
        public bool IsComplete => Fieldless || (Slot != null && Slot.IsReady);

        /// <summary>
        /// Every listener that could hear it had it covered by its listener field (design 6.8): no fill of its own ran, it is heard through
        /// those fields from the frame it was released.
        /// </summary>
        public bool HasOwnField => !Fieldless;

        /// <summary>No fill of its own (see <see cref="HasOwnField"/>).</summary>
        internal bool Fieldless;

        /// <summary>
        /// Listener fields look the noise up here: the cell its own fill starts (or would start) from. Valid when <see cref="LookupOk"/>
        /// (false for continuous noises, which always fill on their own, and when the start cell could not be read).
        /// </summary>
        internal int3 LookupCell;

        internal bool LookupOk;

        /// <summary>True when the current fill ran as managed code (Burst off or not compiled yet): much slower.</summary>
        public bool RanWithoutBurst { get; private set; }

        /// <summary>Heap pushes of the current fill (a cell is pushed again each time a cheaper path to it is found).</summary>
        public int HeapPushes { get; private set; }

        /// <summary>The source is outside every volume (at the position the current field was filled from): outdoor listeners hear it in a straight line.</summary>
        public bool OutdoorSource { get; internal set; }

        /// <summary>Profile cap on the path length, metres.</summary>
        public float MaxPathLength { get; internal set; }

        /// <summary>
        /// Where the current field was filled from: the position at the last finished refill (the spawn position for a pulse). The sampler,
        /// the wave path, the perceived position and <see cref="HeardNoise.ExactPosition"/> all use this one, so they agree with each
        /// other; <see cref="Position"/> is the live emitter position and can be ahead of it (less than a cell plus one refill's latency).
        /// </summary>
        public Vector3 FieldPosition { get; internal set; }

        /// <summary>
        /// Goes up each time a refilled field is swapped in (1 once the first fill is in, 0 before). Per-listener caches of the perceived
        /// position are keyed by (event id, field version), so a refilled event is walked again.
        /// </summary>
        public int FieldVersion { get; private set; }

        /// <summary>
        /// Continuous only: the emitter is in another cell than the latest fill started from, the level went above the level the latest
        /// fill was sized for, a listener woke up below the threshold it was sized for, or a stamp touched its bricks (phase 3). The world
        /// starts the refill in its next <see cref="HearingWorld.Tick"/> (a second field; listeners keep the old one until it is done).
        /// </summary>
        public bool NeedsRefill { get; internal set; }

        /// <summary>A refill is running (the first fill is not a refill: see <see cref="IsComplete"/>).</summary>
        public bool IsRefilling => Slot != null && Slot.IsReady && Slot.HasPending;

        /// <summary>Fills started for this event: the first one plus every refill.</summary>
        public int FillsStarted => Slot != null ? Slot.FillsStarted : 0;

        /// <summary>Bricks the current fill reached (inclusive, brick coordinates); empty when nothing was reached.</summary>
        internal int3 ReachedMin = int.MaxValue;
        internal int3 ReachedMax = int.MinValue;

        /// <summary>The double-buffered field (current + pending), pooled by the world.</summary>
        internal FieldSlot Slot;

        /// <summary>The current field (default struct until the first fill is in).</summary>
        internal NoiseField Field => Slot?.Current != null ? Slot.Current.Field : default;

        internal NativeList<NoiseExit> Exits => Slot?.Current != null ? Slot.Current.Exits : default;

        /// <summary>Cell the latest fill (pending, else current) starts from: a move to another cell asks for a refill.</summary>
        internal int3 StartCell;

        internal int SourceCellLinear = -1;

        /// <summary>Level of the profile, dB: the floor of the sizing level of every fill (continuous noises).</summary>
        internal float ProfileLevelDb;

        /// <summary>The lowest effective threshold the latest fill was sized for, dB (a listener waking up below it asks for a refill).</summary>
        internal float FieldThresholdDb;

        /// <summary>The <see cref="NoiseListener.ListenersVersion"/> the wake-up check last looked at (-1 = never).</summary>
        internal int EligibleVersion = -1;

        /// <summary>Envelope table owned by the world, null = flat.</summary>
        internal float* EnvelopeTable;

        /// <summary>Tests only: identity of the envelope table (0 = flat).</summary>
        internal long EnvelopeTableAddress => (long)EnvelopeTable;

        /// <summary>Tests only: one gain of the envelope table (1 when flat).</summary>
        internal float EnvelopeGainAt(int index) => EnvelopeTable == null ? 1f : EnvelopeTable[index];

        /// <summary>Index in the sampler's event views (-1 = none).</summary>
        internal int ViewIndex = -1;

        internal NoiseEvent(in NoiseSpec spec, Vector3 position, float startTime, Object emitter, Object instigator, FillPools pools)
        {
            Id = _nextId++;
            Slot = new FieldSlot(pools);
            Position = position;
            FieldPosition = position;
            SourceDb = spec.LevelDb;
            FieldSizedDb = spec.SizingDb;
            ProfileLevelDb = spec.Profile != null ? spec.Profile.LevelDb : spec.LevelDb;
            Salience = spec.Salience;
            StartTime = startTime;
            Emitter = emitter;
            Instigator = instigator;
            Profile = spec.Profile;
            Faction = spec.Faction;
            Category = spec.Category;
            FactionId = spec.Faction != null ? spec.Faction.Id : 0;
            CategoryId = spec.Category != null ? spec.Category.Id : 0;
            IsContinuous = spec.Continuous;
            EnvelopeSeconds = spec.EnvelopeSeconds;
            ReleaseSeconds = spec.ReleaseSeconds;
            PropagationSpeed = spec.Speed;
            HabituationHalfLife = spec.HalfLife;
            EnvelopeTable = spec.Table;
            MaxPathLength = spec.MaxRadius;
            MaterialLossScale = Mathf.Clamp01(spec.LossScale);
            DownwardOnly = spec.DownwardOnly;
        }

        /// <summary>Collects the pending fill if its job is done and swaps it in; never blocks. Returns <see cref="IsComplete"/>.</summary>
        internal bool TryComplete()
        {
            if (Slot != null && Slot.TryCollect())
                Apply();
            return IsComplete;
        }

        /// <summary>Waits for the pending fill (blocks the calling thread) and swaps it in. Only for tests, tools and shutdown.</summary>
        internal void Complete()
        {
            if (Slot != null && Slot.Complete())
                Apply();
        }

        /// <summary>Copies what the field that was just swapped in knows about the source into the event.</summary>
        private void Apply()
        {
            FillBuffers current = Slot.Current;
            FieldPosition = current.Position;
            OutdoorSource = current.OutdoorSource;
            ReachedMin = current.ReachedMin;
            ReachedMax = current.ReachedMax;
            CellsSettled = current.CellsSettled;
            SourceCellLinear = current.SourceCellLinear;
            RanWithoutBurst = current.RanWithoutBurst;
            HeapPushes = current.HeapPushes;
            FillMilliseconds = current.FillMilliseconds;
            FieldVersion = Slot.Version;
        }

        /// <summary>Waits for a running job and gives every buffer back to the pools (the world calls it when the event ends).</summary>
        internal void Dispose()
        {
            EnvelopeTable = null;
            Slot?.Release();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _nextId = 1;
    }
}
