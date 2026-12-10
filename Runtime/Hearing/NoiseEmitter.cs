using System;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Something that makes noise. Call <see cref="Emit()"/> to release its profile's noise at this transform (plus the offset).
    /// <see cref="Released"/> fires wherever this runs, also without a <see cref="HearingWorld"/> (for a player's own noise bar).
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Noise Emitter")]
    public sealed class NoiseEmitter : MonoBehaviour
    {
        [SerializeField] private NoiseProfile _profile;

        [Tooltip("Who is blamed for the noise when it is not this object (a player opening a door). Empty = this object.")]
        [SerializeField] private UnityEngine.Object _instigator;

        [SerializeField] private Vector3 _offset = new(0f, 0.25f, 0f);

        [Tooltip("Debug / test scenes: release the noise again every N seconds while enabled. 0 = off.")]
        [SerializeField, Min(0f)] private float _repeatEvery;

        private float _nextRepeat;

        /// <summary>Fires on every release with the level in dB and the position (the event is null without a world or when nobody can hear it).</summary>
        public event Action<float, Vector3, NoiseEvent> Released;

        public NoiseProfile Profile { get => _profile; set => _profile = value; }
        public UnityEngine.Object Instigator { get => _instigator; set => _instigator = value; }
        public float RepeatEvery { get => _repeatEvery; set => _repeatEvery = Mathf.Max(0f, value); }
        public Vector3 EmitPosition => transform.position + _offset;

        public NoiseEvent Emit() => _profile == null ? null : Emit(_profile.LevelDb);

        /// <summary>Releases the profile's noise with another level (a louder impact, a voice amplitude).</summary>
        public NoiseEvent Emit(float levelDb)
        {
            if (_profile == null)
                return null;

            Vector3 position = EmitPosition;
            HearingWorld world = HearingWorld.Instance;
            NoiseEvent noise = world != null
                ? world.Emit(position, _profile, this, _instigator != null ? _instigator : gameObject, levelDb)
                : null;
            Released?.Invoke(levelDb, position, noise);
            return noise;
        }

        private void Update()
        {
            if (_repeatEvery <= 0f || Time.time < _nextRepeat)
                return;

            _nextRepeat = Time.time + _repeatEvery;
            Emit();
        }

        private void OnDrawGizmos()
        {
            Gizmos.color = new Color(1f, 0.5f, 0f, 0.9f);
            Gizmos.DrawWireSphere(EmitPosition, 0.2f);
        }
    }
}
