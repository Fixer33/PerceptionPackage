using System;
using System.Collections.Generic;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Fixer33.Perception.Awareness
{
    /// <summary>
    /// Turns stimuli into meters (design 9). One entry per source (the stimulus' <c>Source</c>, else its <c>Instigator</c>, else
    /// <see cref="StimulusSources.Unknown"/>), values 0..1, an overall <see cref="Highest"/>, and <see cref="StageChanged"/> when a threshold is
    /// crossed. Everything is time-scaled (per second, integrated over the time between ticks, never per update) and fed by clarity and
    /// <c>dbAboveThreshold x salience</c>, never raw dB. A model never decides what a stage means; the game does. Implementations are
    /// <c>[SerializeReference]</c> in <see cref="PerceptionAwareness"/>: write your own or use none. No allocation after warm-up is expected.
    /// </summary>
    public interface IAwarenessModel
    {
        /// <summary>Sources with an entry now.</summary>
        int Count { get; }

        /// <summary>The entries, in no particular order. Reused list: do not change it, copy it to keep it past the next call.</summary>
        IReadOnlyList<AwarenessEntry> Entries { get; }

        /// <summary>The highest value of any entry, 0 when there is none.</summary>
        float Highest { get; }

        /// <summary>The highest stage of any entry, 0 when there is none.</summary>
        int HighestStage { get; }

        /// <summary>The values that start stages 1..n (stage i is reached when a value is at least <c>StageThresholds[i - 1]</c>).</summary>
        IReadOnlyList<float> StageThresholds { get; }

        /// <summary>Number of stages above 0 (thresholds, plus a panic stage in a model that has one).</summary>
        int StageCount { get; }

        /// <summary>A name for a stage, for HUDs and the debugger ("Unaware", "Alarmed"...).</summary>
        string StageName(int stage);

        /// <summary>A threshold was crossed up or down, or an entry with a stage was forgotten (stage 0). Raised after the call that caused it, not from inside the update loop.</summary>
        event Action<AwarenessChange> StageChanged;

        bool TryGet(Object source, out AwarenessEntry entry);

        /// <summary>The entry with the highest value; false when there is none.</summary>
        bool TryGetHighest(out AwarenessEntry entry);

        /// <summary>A stimulus from a sense: it feeds its source's entry from its time on, for the model's timeout or until the next one.</summary>
        void Receive(in Stimulus stimulus);

        /// <summary>Moves every entry to <paramref name="now"/>: <paramref name="dt"/> seconds since the last tick, however long that was.</summary>
        void Tick(float now, float dt);

        /// <summary>The game sets a value (a critical noise, a body found, a replicated value on a client): clamped to 0..1, the hold starts again, stages and events follow.</summary>
        void Set(Object source, float value);

        /// <summary>Drops the entry of a source (stage events fire first when it had a stage). False when there was none.</summary>
        bool Forget(Object source);

        /// <summary>Drops every entry.</summary>
        void Clear();
    }

    /// <summary>The key of stimuli that name neither a source nor an instigator (a noise released at a position by game code).</summary>
    public static class StimulusSources
    {
        private static Object _unknown;

        /// <summary>One shared hidden object standing for "somebody unknown", the key of such stimuli in awareness and memory.</summary>
        public static Object Unknown
        {
            get
            {
                if (_unknown == null)
                {
                    _unknown = new GameObject("Unknown source") { hideFlags = HideFlags.HideAndDontSave };
                }

                return _unknown;
            }
        }

        /// <summary>The key a stimulus is filed under: its source, else its instigator, else <see cref="Unknown"/>.</summary>
        public static Object KeyOf(in Stimulus stimulus)
        {
            if (stimulus.Source != null)
                return stimulus.Source;
            return stimulus.Instigator != null ? stimulus.Instigator : Unknown;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _unknown = null;
    }
}
