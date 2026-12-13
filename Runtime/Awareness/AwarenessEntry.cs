using UnityEngine;

namespace Fixer33.Perception.Awareness
{
    /// <summary>What an entry is doing now (for meters and the debugger).</summary>
    public enum AwarenessPhase : byte
    {
        /// <summary>Nothing: value 0 (or at its floor), no stimulus.</summary>
        Idle,

        /// <summary>A stimulus is feeding it now.</summary>
        Rising,

        /// <summary>The stimulus stopped; the value is kept for the hold time.</summary>
        Holding,

        /// <summary>The hold is over; the value is falling (a model without decay never gets here).</summary>
        Draining,
    }

    /// <summary>
    /// The window one input channel of an entry is fed for: its quality (0..1: clarity, or dB above threshold scaled and weighted by salience) held from
    /// <see cref="From"/> to <see cref="Until"/> (a stimulus counts for the model's timeout, or until the next one replaces it).
    /// </summary>
    internal struct AwarenessChannel
    {
        public float Quality;
        public float From;
        public float Until;

        /// <summary>Time of the stimulus that set <see cref="Quality"/> (two stimuli of one sample keep the larger).</summary>
        public float SampleTime;
    }

    /// <summary>
    /// What an awareness model knows about one source (a seen character, a heard emitter, a light), a copy: stateless data for HUDs, AI and tools.
    /// Values are 0..1 and only the model changes them.
    /// </summary>
    public struct AwarenessEntry
    {
        /// <summary>What produced the stimuli (the key): the source of the stimulus, else its instigator, else <see cref="StimulusSources.Unknown"/>.</summary>
        public Object Source;

        /// <summary>Who is to blame, from the latest stimulus that named one.</summary>
        public Object Instigator;

        public Faction Faction;
        public NoiseCategory Category;

        /// <summary>Where the latest stimulus put it (for hearing: the perceived position).</summary>
        public Vector3 Position;

        public StimulusSense LastSense;
        public StimulusKind LastKind;

        /// <summary>Strength of the latest stimulus (clarity, or dB above threshold).</summary>
        public float LastStrength;

        public float LastSalience;

        /// <summary>Time of the latest stimulus.</summary>
        public float LastStimulusTime;

        /// <summary>The meter, 0..1.</summary>
        public float Value;

        /// <summary>A second, faster meter some models keep (<see cref="StagedMeter"/>'s panic), 0..1; 0 elsewhere.</summary>
        public float Panic;

        /// <summary>0 = nothing, 1.. = the thresholds reached (see <see cref="IAwarenessModel.StageThresholds"/>).</summary>
        public int Stage;

        public AwarenessPhase Phase;

        /// <summary>Seconds of hold left before the value starts to fall.</summary>
        public float HoldRemaining;

        internal AwarenessChannel Vision;
        internal AwarenessChannel Light;
        internal AwarenessChannel Beam;
        internal AwarenessChannel Hearing;

        public override string ToString() =>
            $"{(Source != null ? Source.name : "(destroyed)")}: {Value:0.00} stage {Stage} {Phase}";
    }

    /// <summary>
    /// A source moved between stages (a threshold was crossed up or down, or its entry was forgotten or dropped: <see cref="Stage"/> 0). Small on
    /// purpose: it is made for every change; read the whole entry with <c>TryGet(Source)</c> when it still exists.
    /// </summary>
    public readonly struct AwarenessChange
    {
        public readonly Object Source;
        public readonly int PreviousStage;
        public readonly int Stage;

        /// <summary>The value and panic meter when the stage changed (0 for a forgotten entry).</summary>
        public readonly float Value;

        public readonly float Panic;

        /// <summary>The model's time (the last tick).</summary>
        public readonly float Time;

        public AwarenessChange(Object source, int previousStage, int stage, float value, float panic, float time)
        {
            Source = source;
            PreviousStage = previousStage;
            Stage = stage;
            Value = value;
            Panic = panic;
            Time = time;
        }

        public bool Rose => Stage > PreviousStage;
    }
}
