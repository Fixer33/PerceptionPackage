using System;
using UnityEngine;

namespace Fixer33.Perception.Awareness
{
    /// <summary>How one sense fills a <see cref="StagedMeter"/>: the seconds a full meter takes at the best and at the worst quality.</summary>
    [Serializable]
    public struct StagedSense
    {
        [Tooltip("Off = this sense does not fill the meter.")]
        public bool Enabled;

        [Tooltip("Seconds from empty to full at quality 1 (clear sight, a loud noise).")]
        [Min(0.01f)] public float FillSecondsBest;

        [Tooltip("Seconds from empty to full at quality near 0 (a glimpse, a faint noise).")]
        [Min(0.01f)] public float FillSecondsWorst;

        public StagedSense(bool enabled, float best, float worst)
        {
            Enabled = enabled;
            FillSecondsBest = best;
            FillSecondsWorst = worst;
        }

        /// <summary>Fill rate per second at <paramref name="difficulty"/> (0 = best, 1 = worst).</summary>
        public float Rate(float difficulty) =>
            Enabled ? 1f / Mathf.Max(0.01f, Mathf.Lerp(FillSecondsBest, FillSecondsWorst, Mathf.Clamp01(difficulty))) : 0f;
    }

    /// <summary>
    /// The CrimeGame civilian meter. Each sense fills the meter in a time that depends on its quality: <see cref="Vision"/> takes
    /// <c>FillSecondsBest</c> (1 s) at clarity 1 and <c>FillSecondsWorst</c> (4 s) near 0, along <see cref="DifficultyCurve"/> (quality to difficulty,
    /// default 1 - quality); a lamp, a beam and a noise (quality = <c>clamp01(dbAboveThreshold / dbScale) x salience</c>) have their own times and can
    /// be switched off. The stages are the thresholds (default Suspicious 0.5, Alarmed 1.0), kept until the meter is empty (hysteresis 1).
    /// After the last input the value is held for <see cref="HoldSeconds"/> (5 s), then falls over <see cref="DrainSeconds"/> (8 s).
    /// <para>
    /// An optional second meter, <see cref="PanicEnabled"/>: while the entry is in its top stage, sight (not noise) fills it in
    /// <c>PanicFillSecondsBest..Worst</c> (0.3..1 s); with <see cref="LatchPanic"/> a full panic stays (and the meter does not drain) until
    /// <see cref="ResetPanic"/>, otherwise it drains over <see cref="PanicDrainSeconds"/> when nothing is seen. Panic is one more stage above the thresholds.
    /// What a stage means (investigate, call the police) is the game's.
    /// </para>
    /// </summary>
    [Serializable]
    public sealed class StagedMeter : AwarenessModelBase
    {
        [Header("Fill time per sense")]
        [SerializeField] private StagedSense _vision = new(true, 1f, 4f);
        [SerializeField] private StagedSense _hearing = new(true, 2f, 8f);
        [SerializeField] private StagedSense _light = new(false, 2f, 6f);
        [SerializeField] private StagedSense _beam = new(true, 2f, 6f);

        [Tooltip("Quality (x, 0..1) to difficulty (y, 0 = best fill time, 1 = worst). Default: a straight line from (0, 1) to (1, 0).")]
        [SerializeField] private AnimationCurve _difficultyCurve = AnimationCurve.Linear(0f, 1f, 1f, 0f);

        [Tooltip("An object noticed (a body, an open door), added to the meter at once. 0 = ignored.")]
        [SerializeField, Range(0f, 1f)] private float _objectNoticedGain = 0.5f;

        [Header("Hold and drain")]
        [Tooltip("Seconds the value is kept after the last input.")]
        [SerializeField, Min(0f)] private float _holdSeconds = 5f;

        [Tooltip("Seconds a full meter takes to empty after the hold.")]
        [SerializeField, Min(0.01f)] private float _drainSeconds = 8f;

        [Header("Panic (optional second meter, sight only, only in the top stage)")]
        [SerializeField] private bool _panicEnabled;
        [SerializeField, Min(0.01f)] private float _panicFillSecondsBest = 0.3f;
        [SerializeField, Min(0.01f)] private float _panicFillSecondsWorst = 1f;

        [Tooltip("Seconds a full panic meter takes to empty when nothing is seen (not while latched).")]
        [SerializeField, Min(0.01f)] private float _panicDrainSeconds = 5f;

        [Tooltip("A full panic meter stays full, and the awareness meter holds, until ResetPanic is called.")]
        [SerializeField] private bool _latchPanic = true;

        private const int TableSize = 33;

        [NonSerialized] private float[] _difficultyTable;

        private static readonly EntryEdit ClearPanic = static (ref AwarenessEntry entry) => entry.Panic = 0f;

        public StagedMeter() : base(new[] { 0.5f, 1f }, 1f, new[] { "Suspicious", "Alarmed" })
        {
        }

        public ref StagedSense Vision => ref _vision;
        public ref StagedSense Hearing => ref _hearing;
        public ref StagedSense Light => ref _light;
        public ref StagedSense Beam => ref _beam;

        /// <summary>
        /// Quality (x) to difficulty (y). It is sampled into a table of 33 values (reading the curve per frame costs allocations): assign the curve here, or call
        /// <see cref="Prepare"/> after changing its keys (the component does when its inspector changes).
        /// </summary>
        public AnimationCurve DifficultyCurve
        {
            get => _difficultyCurve;
            set
            {
                _difficultyCurve = value;
                _difficultyTable = null;
            }
        }
        public float ObjectNoticedGain { get => _objectNoticedGain; set => _objectNoticedGain = Mathf.Clamp01(value); }

        /// <summary>Seconds the value is kept after the last input.</summary>
        public float Hold { get => _holdSeconds; set => _holdSeconds = Mathf.Max(0f, value); }

        /// <summary>Seconds a full meter takes to empty after the hold.</summary>
        public float DrainSeconds { get => _drainSeconds; set => _drainSeconds = Mathf.Max(0.01f, value); }

        public bool PanicEnabled { get => _panicEnabled; set => _panicEnabled = value; }
        public float PanicFillSecondsBest { get => _panicFillSecondsBest; set => _panicFillSecondsBest = Mathf.Max(0.01f, value); }
        public float PanicFillSecondsWorst { get => _panicFillSecondsWorst; set => _panicFillSecondsWorst = Mathf.Max(0.01f, value); }
        public float PanicDrainSeconds { get => _panicDrainSeconds; set => _panicDrainSeconds = Mathf.Max(0.01f, value); }
        public bool LatchPanic { get => _latchPanic; set => _latchPanic = value; }

        public override int StageCount => base.StageCount + (_panicEnabled ? 1 : 0);

        public override string StageName(int stage) =>
            _panicEnabled && stage == StageCount ? "Panic" : base.StageName(stage);

        /// <summary>Panic back to 0 (the police left, the game calmed the civilian): the stage falls back to the top threshold and the meter drains as usual. False when the source has no entry.</summary>
        public bool ResetPanic(UnityEngine.Object source) => TryEdit(source, ClearPanic);

        protected override float HoldSeconds => _holdSeconds;
        protected override float DrainPerSecond => 1f / Mathf.Max(0.01f, _drainSeconds);

        protected override bool Accepts(AwarenessInput input) => input switch
        {
            AwarenessInput.Vision => _vision.Enabled,
            AwarenessInput.Hearing => _hearing.Enabled,
            AwarenessInput.Light => _light.Enabled,
            AwarenessInput.Beam => _beam.Enabled,
            AwarenessInput.Object => _objectNoticedGain > 0f,
            _ => false,
        };

        protected override float OneShotGain(AwarenessInput input) => _objectNoticedGain;

        /// <summary>0 = best fill time, 1 = worst, for a quality 0..1 (from the baked table of <see cref="DifficultyCurve"/>).</summary>
        public float Difficulty(float quality)
        {
            float[] table = _difficultyTable ?? BakeDifficulty();
            float x = Mathf.Clamp01(quality) * (TableSize - 1);
            int low = Mathf.Min((int)x, TableSize - 2);
            return Mathf.Lerp(table[low], table[low + 1], x - low);
        }

        /// <summary>Samples the difficulty curve again (call it after changing the curve's keys in place).</summary>
        public override void Prepare()
        {
            base.Prepare();
            BakeDifficulty();
        }

        private float[] BakeDifficulty()
        {
            var table = new float[TableSize];
            bool hasCurve = _difficultyCurve != null && _difficultyCurve.length > 0;
            for (int i = 0; i < TableSize; i++)
            {
                float quality = i / (float)(TableSize - 1);
                table[i] = hasCurve ? Mathf.Clamp01(_difficultyCurve.Evaluate(quality)) : 1f - quality;
            }

            _difficultyTable = table;
            return table;
        }

        /// <summary>Seconds a full meter takes for this sense at this quality.</summary>
        public float FillSeconds(in StagedSense sense, float quality) =>
            Mathf.Lerp(sense.FillSecondsBest, sense.FillSecondsWorst, Difficulty(quality));

        protected override int EvaluateStage(in AwarenessEntry entry)
        {
            int stage = base.EvaluateStage(in entry);
            if (_panicEnabled && entry.Panic >= 1f)
                stage = StageCount;
            return stage;
        }

        protected override void Advance(ref AwarenessEntry entry, in AwarenessStep step)
        {
            bool latched = _panicEnabled && _latchPanic && entry.Panic >= 1f;

            if (!latched)
            {
                Decay(ref entry, step.PassiveBefore);
                if (_panicEnabled && entry.Panic > 0f && step.PassiveBefore > 0f)
                    entry.Panic = Mathf.Max(0f, entry.Panic - step.PassiveBefore / Mathf.Max(0.01f, _panicDrainSeconds));
            }

            float rise = 0f;
            if (step.Vision.Seconds > 0f)
                rise += _vision.Rate(Difficulty(step.Vision.Quality)) * step.Vision.Seconds;
            if (step.Hearing.Seconds > 0f)
                rise += _hearing.Rate(Difficulty(step.Hearing.Quality)) * step.Hearing.Seconds;
            if (step.Light.Seconds > 0f)
                rise += _light.Rate(Difficulty(step.Light.Quality)) * step.Light.Seconds;
            if (step.Beam.Seconds > 0f)
                rise += _beam.Rate(Difficulty(step.Beam.Quality)) * step.Beam.Seconds;

            if (_panicEnabled && step.Vision.Seconds > 0f)
                FillPanic(ref entry, in step, rise);

            Raise(ref entry, rise);

            if (latched || (_panicEnabled && _latchPanic && entry.Panic >= 1f))
            {
                entry.HoldRemaining = _holdSeconds; // a latched panic keeps the awareness meter where it is
            }
            else
            {
                Decay(ref entry, step.PassiveAfter);
                if (_panicEnabled && entry.Panic > 0f && step.PassiveAfter > 0f)
                    entry.Panic = Mathf.Max(0f, entry.Panic - step.PassiveAfter / Mathf.Max(0.01f, _panicDrainSeconds));
            }

            // Panic only exists in the top stage (CrimeGame: back to Unaware sets it to 0): an empty awareness meter takes an unlatched panic with it.
            if (entry.Value <= 0f && entry.Panic > 0f && !(_panicEnabled && _latchPanic && entry.Panic >= 1f))
                entry.Panic = 0f;
        }

        /// <summary>Panic fills from sight while the entry is in its top stage; when the awareness meter reaches it inside this step, only the rest of the step counts.</summary>
        private void FillPanic(ref AwarenessEntry entry, in AwarenessStep step, float rise)
        {
            float[] thresholds = StageThresholdArray;
            int alarm = thresholds != null ? thresholds.Length : 0;
            float seconds = step.Vision.Seconds;
            if (entry.Stage < alarm)
            {
                float top = thresholds[alarm - 1];
                float need = top - entry.Value;
                if (rise <= 0f || rise < need)
                    return;
                seconds *= 1f - need / rise; // the part of the step after the meter reached the top stage
            }

            float rate = 1f / Mathf.Max(0.01f, Mathf.Lerp(_panicFillSecondsBest, _panicFillSecondsWorst, Difficulty(step.Vision.Quality)));
            entry.Panic = Mathf.Min(1f, entry.Panic + rate * seconds);
        }
    }
}
