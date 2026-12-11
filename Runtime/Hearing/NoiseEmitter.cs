using System;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Something that makes noise. <see cref="Emit()"/> releases a pulse profile at this transform (plus the offset);
    /// <see cref="StartContinuous"/> / <see cref="StopContinuous"/> / <see cref="SetLevel"/> run a continuous one (a generator, a voice).
    /// <see cref="Released"/> fires wherever this runs, also without a <see cref="HearingWorld"/> (for a player's own noise bar).
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Noise Emitter")]
    public sealed class NoiseEmitter : MonoBehaviour
    {
        [SerializeField] private NoiseProfile _profile;

        [Tooltip("Optional side of whoever makes the noise; listeners may ignore some factions.")]
        [SerializeField] private Faction _faction;

        [Tooltip("Who is blamed for the noise when it is not this object (a player opening a door). Empty = this object.")]
        [SerializeField] private UnityEngine.Object _instigator;

        [SerializeField] private Vector3 _offset = new(0f, 0.25f, 0f);

        [Tooltip("Debug / test scenes: release the noise again every N seconds while enabled (pulse profiles). 0 = off.")]
        [SerializeField, Min(0f)] private float _repeatEvery;

        private float _nextRepeat;
        private NoiseEvent _event;
        private HearingWorld _world;
        private bool _playing;
        private float _currentLevelDb;
        private bool _warnedMode;

        /// <summary>Fires on every <see cref="Emit()"/> and <see cref="StartContinuous"/>; <see cref="NoiseRelease.Event"/> is null without a world or when nobody can hear it.</summary>
        public event Action<NoiseRelease> Released;

        public NoiseProfile Profile { get => _profile; set => _profile = value; }
        public Faction Faction { get => _faction; set => _faction = value; }
        public UnityEngine.Object Instigator { get => _instigator; set => _instigator = value; }
        public Vector3 Offset { get => _offset; set => _offset = value; }
        public float RepeatEvery { get => _repeatEvery; set => _repeatEvery = Mathf.Max(0f, value); }
        public Vector3 EmitPosition => transform.position + _offset;

        /// <summary>A continuous noise is playing.</summary>
        public bool IsPlaying => _playing;

        /// <summary>The live level of a playing continuous noise, dB (0 when nothing plays).</summary>
        public float CurrentLevelDb => _playing ? _currentLevelDb : 0f;

        /// <summary>The event of the playing continuous noise; null without a world, when nobody can hear it, or when nothing plays.</summary>
        public NoiseEvent ContinuousEvent => _event;

        public NoiseEvent Emit() => _profile == null ? null : Emit(_profile.LevelDb);

        /// <summary>Releases the profile's pulse with another level (a louder impact, a voice amplitude).</summary>
        public NoiseEvent Emit(float levelDb)
        {
            if (_profile == null || !CheckMode(NoiseMode.Pulse))
                return null;

            Vector3 position = EmitPosition;
            HearingWorld world = HearingWorld.Instance;
            NoiseEvent noise = world != null
                ? world.Emit(position, _profile, this, Blame, levelDb, _faction)
                : null;
            Released?.Invoke(new NoiseRelease(this, _profile, levelDb, position, _faction, _profile.Category, false, noise));
            return noise;
        }

        /// <summary>Starts the continuous profile at its level. Does nothing when it already plays. Returns its event (null without a world or an audience).</summary>
        public NoiseEvent StartContinuous()
        {
            if (_profile == null || !CheckMode(NoiseMode.Continuous))
                return null;
            if (_playing)
                return _event;

            Vector3 position = EmitPosition;
            _playing = true;
            _currentLevelDb = _profile.LevelDb;
            _world = HearingWorld.Instance;
            _event = _world != null ? _world.EmitContinuous(position, _profile, this, Blame, _currentLevelDb, _faction) : null;
            Released?.Invoke(new NoiseRelease(this, _profile, _currentLevelDb, position, _faction, _profile.Category, true, _event));
            return _event;
        }

        /// <summary>Stops the continuous noise: it fades over the profile's release time, then the event ends.</summary>
        public void StopContinuous()
        {
            if (!_playing)
                return;

            _playing = false;
            if (_event != null && _world != null)
                _world.StopContinuous(_event);
            _event = null;
            _world = null;
        }

        /// <summary>Changes the level of the playing continuous noise (call it every frame for a live source such as voice amplitude).</summary>
        public void SetLevel(float levelDb)
        {
            if (!_playing)
                return;

            _currentLevelDb = levelDb;
            if (_event != null && _world != null)
                _world.SetLevel(_event, levelDb);
        }

        private UnityEngine.Object Blame => _instigator != null ? _instigator : gameObject;

        private bool CheckMode(NoiseMode wanted)
        {
            if (_profile.Mode == wanted)
                return true;
            if (!_warnedMode)
            {
                _warnedMode = true;
                Debug.LogWarning($"[Perception] '{name}': profile '{_profile.name}' is {_profile.Mode}, so " +
                                 (wanted == NoiseMode.Pulse ? "Emit() does not apply: use StartContinuous()." : "StartContinuous() does not apply: use Emit()."), this);
            }

            return false;
        }

        private void OnDisable() => StopContinuous();

        private void Update()
        {
            PushPosition();
            if (_repeatEvery <= 0f || Time.time < _nextRepeat)
                return;

            _nextRepeat = Time.time + _repeatEvery;
            if (_profile != null && _profile.Mode == NoiseMode.Pulse)
                Emit();
        }

        /// <summary>A continuous emitter tells the world where it is every frame (the world refills only when the cell changes).</summary>
        internal void PushPosition()
        {
            if (!_playing || _event == null || _world == null)
                return;

            if (!_world.IsActive(_event.Id))
            {
                _event = null; // the world dropped it (reload, cleared)
                return;
            }

            _world.MoveContinuous(_event, EmitPosition);
        }

        private void OnDrawGizmos()
        {
            Gizmos.color = new Color(1f, 0.5f, 0f, 0.9f);
            Gizmos.DrawWireSphere(EmitPosition, 0.2f);
        }
    }
}
