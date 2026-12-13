using UnityEngine;

namespace Fixer33.Perception.Awareness
{
    /// <summary>
    /// The clock of an awareness component: <c>Time.time</c>, or a manual one (tests and tools, like the worlds' <c>SetManualTime</c>). Awareness has
    /// to run on the same clock as the senses that feed it (their stimuli carry the world's <c>Now</c>): a game that moves the worlds' clocks by hand moves this one too.
    /// </summary>
    internal struct AwarenessClock
    {
        private bool _manual;
        private float _time;

        public float Now => _manual ? _time : Time.time;
        public bool IsManual => _manual;

        public void SetManual(float seconds)
        {
            _manual = true;
            _time = seconds;
        }

        public void Advance(float seconds)
        {
            if (!_manual)
                SetManual(Time.time);
            _time += seconds;
        }

        public void UseReal() => _manual = false;
    }
}
