using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Lightweight ears. Every frame it asks the <see cref="HearingWorld"/> which active noises reach its ear above
    /// <see cref="ThresholdDb"/> and keeps them in <see cref="Heard"/>, loudest first.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Noise Listener")]
    public sealed class NoiseListener : MonoBehaviour
    {
        private static readonly List<NoiseListener> Enabled = new();

        [Tooltip("Quietest level this listener hears, dB. Senses used Low 40, Medium 20, High 5, Perfect 0.")]
        [SerializeField] private float _thresholdDb = 20f;

        [SerializeField] private Vector3 _earOffset = new(0f, 1.5f, 0f);
        [SerializeField] private bool _drawDebug = true;

        private readonly List<HeardNoise> _heard = new();
        private readonly Dictionary<int, (Vector3 position, bool plain)> _perceivedCache = new();
        private readonly List<int> _staleKeys = new();

        public static IReadOnlyList<NoiseListener> All => Enabled;

        public float ThresholdDb { get => _thresholdDb; set => _thresholdDb = value; }
        public Vector3 EarPosition => transform.position + _earOffset;
        public IReadOnlyList<HeardNoise> Heard => _heard;
        public bool HearsAnything => _heard.Count > 0;

        /// <summary>The loudest heard noise, if any.</summary>
        public bool TryGetLoudest(out HeardNoise noise)
        {
            noise = default;
            if (_heard.Count == 0)
                return false;
            noise = _heard[0];
            return true;
        }

        /// <summary>The lowest threshold of all enabled listeners (fills stop where nobody could hear), or the fallback.</summary>
        public static float LowestThreshold(float fallback)
        {
            if (Enabled.Count == 0)
                return fallback;

            float lowest = float.MaxValue;
            for (int i = 0; i < Enabled.Count; i++)
                lowest = Mathf.Min(lowest, Enabled[i]._thresholdDb);
            return lowest;
        }

        private void OnEnable() => Register();

        /// <summary>Adds this listener to <see cref="All"/> (OnEnable does it; edit-mode tests call it themselves).</summary>
        internal void Register()
        {
            if (!Enabled.Contains(this))
                Enabled.Add(this);
        }

        internal void Unregister() => Enabled.Remove(this);

        private void OnDisable()
        {
            Unregister();
            _heard.Clear();
            _perceivedCache.Clear();
        }

        private void Update() => Refresh();

        /// <summary>Samples the world now (Update does this every frame).</summary>
        public void Refresh()
        {
            HearingWorld world = HearingWorld.Instance;
            if (world == null)
            {
                _heard.Clear();
                return;
            }

            world.Sample(EarPosition, _thresholdDb, _heard, _perceivedCache);
            _heard.Sort((a, b) => b.LevelDb.CompareTo(a.LevelDb));
            ForgetEndedEvents(world);
        }

        private void ForgetEndedEvents(HearingWorld world)
        {
            if (_perceivedCache.Count == 0)
                return;

            _staleKeys.Clear();
            foreach (int id in _perceivedCache.Keys)
            {
                bool active = false;
                foreach (NoiseEvent noise in world.ActiveEvents)
                {
                    if (noise.Id == id)
                    {
                        active = true;
                        break;
                    }
                }

                if (!active)
                    _staleKeys.Add(id);
            }

            foreach (int id in _staleKeys)
                _perceivedCache.Remove(id);
        }

        private void OnDrawGizmos()
        {
            if (!_drawDebug)
                return;

            Vector3 ear = EarPosition;
            Gizmos.color = _heard.Count > 0 ? Color.red : new Color(0.3f, 0.6f, 1f);
            Gizmos.DrawWireSphere(ear, 0.25f);

            foreach (HeardNoise noise in _heard)
            {
                Gizmos.color = Color.yellow;
                Gizmos.DrawLine(ear, noise.PerceivedPosition);
                Gizmos.DrawWireCube(noise.PerceivedPosition, Vector3.one * 0.3f);
                if (!noise.SourceInPlainLine)
                {
                    Gizmos.color = new Color(1f, 1f, 1f, 0.25f);
                    Gizmos.DrawLine(noise.PerceivedPosition, noise.ExactPosition);
                }
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Enabled.Clear();
    }
}
