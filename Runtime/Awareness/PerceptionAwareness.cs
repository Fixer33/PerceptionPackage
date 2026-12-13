using System;
using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using Fixer33.Perception.Vision;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Fixer33.Perception.Awareness
{
    /// <summary>
    /// The optional awareness layer of one AI (design 9): receives the stimuli of its <see cref="VisionViewer"/> and <see cref="NoiseListener"/>
    /// (it is their <see cref="IStimulusSink"/>) and keeps a meter per source in its <see cref="Model"/>. Perception works without it; it never
    /// replicates anything (the game reads <see cref="Highest"/> or <see cref="Entries"/> and sends what it needs) and never decides what a stage
    /// means. Ticks once per frame on <see cref="Now"/> (<c>Time.time</c>, or a manual clock for tests). No allocation after warm-up.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Perception Awareness")]
    public sealed class PerceptionAwareness : MonoBehaviour, IStimulusSink
    {
        private static readonly List<PerceptionAwareness> Enabled = new();

        [Tooltip("How stimuli become meters: Accumulate And Forget (simple), Staged Meter (CrimeGame civilians: Suspicious, Alarmed, optional Panic), Aggression (never goes down). Your own IAwarenessModel works too.")]
        [SerializeReference] private IAwarenessModel _model = new AccumulateAndForget();

        [Tooltip("When enabled, plug this into the Vision Viewer and the Noise Listener on this GameObject (without replacing a sink that is already there). Off = call Plug yourself.")]
        [SerializeField] private bool _plugOnEnable = true;

        [Tooltip("Draw a meter bar above the head in the Scene view (and the Game view with gizmos on) while playing. It is also drawn when the Vision Viewer on this object has its debug lines on.")]
        [SerializeField] private bool _drawDebug;

        [Tooltip("Height of the debug bar above this object, metres.")]
        [SerializeField, Min(0f)] private float _barHeight = 2.4f;

        private readonly List<VisionViewer> _viewers = new(2);
        private readonly List<NoiseListener> _listeners = new(2);
        private IAwarenessModel _bound;
        private bool _unbinding;
        private AwarenessClock _clock;
        private bool _hasTick;
        private float _lastTick;

        public static IReadOnlyList<PerceptionAwareness> All => Enabled;

        /// <summary>The model. Set it to swap how stimuli become meters (the old model's entries are dropped; those with a stage raise <see cref="StageChanged"/> to stage 0).</summary>
        public IAwarenessModel Model
        {
            get
            {
                Bind();
                return _model;
            }
            set
            {
                if (ReferenceEquals(_model, value))
                    return;
                Unbind();
                _model = value;
                Bind();
            }
        }

        public bool DrawDebug { get => _drawDebug; set => _drawDebug = value; }

        /// <summary>The model's stages changed for a source (a threshold crossed, an entry forgotten). Raised from the call that caused it (a stimulus, the tick, <see cref="Set"/>, <see cref="Forget"/>).</summary>
        public event Action<AwarenessChange> StageChanged;

        // ---- clock -----------------------------------------------------------------------------------------------------------------------

        /// <summary>The time the awareness ticks on: <c>Time.time</c>, or the manual clock after <see cref="SetManualTime"/>. It has to be the clock of the worlds that feed it.</summary>
        public float Now => _clock.Now;

        public bool IsManualClock => _clock.IsManual;

        public void SetManualTime(float seconds) => _clock.SetManual(seconds);

        public void AdvanceManualTime(float seconds) => _clock.Advance(seconds);

        public void UseRealTime() => _clock.UseReal();

        // ---- reading ---------------------------------------------------------------------------------------------------------------------

        /// <summary>The highest value of any source, 0..1 (0 when nothing is noticed).</summary>
        public float Highest => _model != null ? _model.Highest : 0f;

        /// <summary>The highest stage of any source (0 = none).</summary>
        public int HighestStage => _model != null ? _model.HighestStage : 0;

        public int Count => _model != null ? _model.Count : 0;

        /// <summary>The entries (one per source), unordered. Reused list: do not change it.</summary>
        public IReadOnlyList<AwarenessEntry> Entries => Model != null ? Model.Entries : Array.Empty<AwarenessEntry>();

        public bool TryGet(Object source, out AwarenessEntry entry)
        {
            if (_model != null)
                return _model.TryGet(source, out entry);
            entry = default;
            return false;
        }

        /// <summary>The source with the highest value; false when there is none.</summary>
        public bool TryGetHighest(out AwarenessEntry entry)
        {
            if (_model != null)
                return _model.TryGetHighest(out entry);
            entry = default;
            return false;
        }

        // ---- writing ---------------------------------------------------------------------------------------------------------------------

        /// <summary>The game sets a source's value (a critical noise, a found body, a value replicated to a client): 0..1, the hold starts again.</summary>
        public void Set(Object source, float value)
        {
            Bind();
            _model?.Set(source, value);
        }

        /// <summary>Drops a source's entry (it died, left the level). False when it had none.</summary>
        public bool Forget(Object source)
        {
            Bind();
            return _model != null && _model.Forget(source);
        }

        /// <summary>Drops every entry.</summary>
        public void Clear()
        {
            Bind();
            _model?.Clear();
        }

        /// <summary>A stimulus from game code (or a sense); a stimulus without a time (0) is stamped with <see cref="Now"/>.</summary>
        public void Receive(in Stimulus stimulus)
        {
            Bind();
            if (_model == null)
                return;
            if (stimulus.Time > 0f)
            {
                _model.Receive(in stimulus);
                return;
            }

            Stimulus stamped = stimulus;
            stamped.Time = Now;
            _model.Receive(in stamped);
        }

        /// <summary>Moves the model to <see cref="Now"/> (Update does it every frame; tests with a manual clock call it themselves). The first tick only starts the clock.</summary>
        public void Tick()
        {
            Bind();
            float now = Now;
            float dt = _hasTick ? Mathf.Max(0f, now - _lastTick) : 0f;
            _hasTick = true;
            _lastTick = now;
            _model?.Tick(now, dt);
        }

        // ---- wiring ----------------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Plugs this into the <see cref="VisionViewer"/> and the <see cref="NoiseListener"/> on this GameObject, whichever it has, without replacing a sink
        /// that is already there (both get a <see cref="StimulusTee"/>). Returns how many senses were plugged. OnEnable does it when <c>Plug On Enable</c> is on.
        /// </summary>
        public int Plug()
        {
            int plugged = 0;
            if (TryGetComponent(out VisionViewer viewer) && Plug(viewer))
                plugged++;
            if (TryGetComponent(out NoiseListener listener) && Plug(listener))
                plugged++;
            return plugged;
        }

        /// <summary>Plugs into a viewer (anywhere, not only on this GameObject). False when it was plugged already.</summary>
        public bool Plug(VisionViewer viewer)
        {
            if (viewer == null || _viewers.Contains(viewer))
                return false;
            StimulusSinks.Plug(viewer, this);
            _viewers.Add(viewer);
            return true;
        }

        /// <summary>Plugs into a listener (anywhere, not only on this GameObject). False when it was plugged already.</summary>
        public bool Plug(NoiseListener listener)
        {
            if (listener == null || _listeners.Contains(listener))
                return false;
            StimulusSinks.Plug(listener, this);
            _listeners.Add(listener);
            return true;
        }

        /// <summary>Takes this out of every viewer and listener it was plugged into.</summary>
        public void Unplug()
        {
            for (int i = 0; i < _viewers.Count; i++)
                StimulusSinks.Unplug(_viewers[i], this);
            for (int i = 0; i < _listeners.Count; i++)
                StimulusSinks.Unplug(_listeners[i], this);
            _viewers.Clear();
            _listeners.Clear();
        }

        // ---- lifecycle -------------------------------------------------------------------------------------------------------------------

        private void OnEnable()
        {
            Bind();
            if (!Enabled.Contains(this))
                Enabled.Add(this);
            if (_plugOnEnable)
                Plug();
        }

        private void OnDisable()
        {
            Unplug();
            Enabled.Remove(this);
            _model?.Clear();
            _hasTick = false;
        }

        private void Update() => Tick();

        /// <summary>Hooks the model's events and makes its lists (one allocation, once). Cheap when nothing changed.</summary>
        private void Bind()
        {
            if (_unbinding || ReferenceEquals(_bound, _model))
                return;
            Unbind();
            _bound = _model;
            if (_bound == null)
                return;
            _bound.StageChanged += OnModelStageChanged;
            (_bound as AwarenessModelBase)?.Prepare();
        }

        private void Unbind()
        {
            if (_bound == null || _unbinding)
                return;
            _unbinding = true; // a StageChanged handler that reads Model meanwhile does not bind again
            try
            {
                _bound.Clear(); // still hooked: listeners hear the old model's sources fall to stage 0
            }
            finally
            {
                _unbinding = false;
            }

            _bound.StageChanged -= OnModelStageChanged;
            _bound = null;
        }

        private void OnModelStageChanged(AwarenessChange change) => StageChanged?.Invoke(change);

        private void OnValidate()
        {
            Bind();
            (_model as AwarenessModelBase)?.Prepare(); // a curve edited in the inspector is sampled again
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Enabled.Clear();

        // ---- debug bar -------------------------------------------------------------------------------------------------------------------

        private static readonly Color BarBack = new(0f, 0f, 0f, 0.6f);
        private static readonly Color BarLow = new(0.3f, 0.9f, 0.3f, 1f);
        private static readonly Color BarMid = new(1f, 0.85f, 0.2f, 1f);
        private static readonly Color BarHigh = new(1f, 0.25f, 0.2f, 1f);
        private static readonly Color BarPanic = new(0.8f, 0.2f, 1f, 1f);

        private void OnDrawGizmos()
        {
            if (!Application.isPlaying || _model == null)
                return;
            bool viewerDebug = TryGetComponent(out VisionViewer viewer) && viewer.DrawDebug;
            if (!_drawDebug && !viewerDebug && !VisionDebugDraw.Enabled)
                return;

            float value = 0f;
            float panic = 0f;
            IReadOnlyList<AwarenessEntry> entries = _model.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                value = Mathf.Max(value, entries[i].Value);
                panic = Mathf.Max(panic, entries[i].Panic);
            }

            Camera camera = Camera.current;
            Vector3 right = camera != null ? camera.transform.right : Vector3.right;
            Vector3 up = camera != null ? camera.transform.up : Vector3.up;
            Vector3 center = transform.position + Vector3.up * _barHeight;
            const float width = 1f;
            const float height = 0.12f;

            Gizmos.color = BarBack;
            DrawBar(center, right, up, width, height, 1f);
            Gizmos.color = value < 0.5f ? Color.Lerp(BarLow, BarMid, value * 2f) : Color.Lerp(BarMid, BarHigh, (value - 0.5f) * 2f);
            DrawBar(center - right * (width * (1f - value) * 0.5f), right, up, width * value, height * 0.8f, 1f);
            if (panic > 0f)
            {
                Gizmos.color = BarPanic;
                Vector3 below = center - up * (height * 1.1f);
                DrawBar(below - right * (width * (1f - panic) * 0.5f), right, up, width * panic, height * 0.5f, 1f);
            }

            IReadOnlyList<float> thresholds = _model.StageThresholds;
            Gizmos.color = Color.white;
            for (int i = 0; i < thresholds.Count; i++)
            {
                Vector3 tick = center + right * ((thresholds[i] - 0.5f) * width);
                Gizmos.DrawLine(tick - up * (height * 0.6f), tick + up * (height * 0.6f));
            }
        }

        private static void DrawBar(Vector3 center, Vector3 right, Vector3 up, float width, float height, float _)
        {
            if (width <= 0f)
                return;
            Vector3 a = center - right * (width * 0.5f);
            Vector3 b = center + right * (width * 0.5f);
            int lines = Mathf.Max(1, Mathf.CeilToInt(height / 0.015f));
            for (int i = 0; i < lines; i++)
            {
                Vector3 offset = up * (height * (i / (float)Mathf.Max(1, lines - 1) - 0.5f));
                Gizmos.DrawLine(a + offset, b + offset);
            }
        }
    }
}
