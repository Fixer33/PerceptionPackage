using UnityEngine;

namespace Fixer33.Perception
{
    /// <summary>
    /// How a surface affects perception. Sound: <see cref="SoundSuppression"/> from 0 (air) to 1 (soundproof); the grid bake turns it into a
    /// loss in dB per metre, so a thicker wall muffles more and the cell size does not change the result. Sight: optional partial
    /// see-through for glass or foliage (vision uses layers otherwise).
    /// </summary>
    [CreateAssetMenu(fileName = "Perception Material", menuName = "Fixer33/Perception/Material")]
    public sealed class PerceptionMaterialData : ScriptableObject
    {
        [Tooltip("0 = air (no loss), 1 = soundproof (blocks sound completely). Concrete is about 0.9, a wooden door about 0.6.")]
        [SerializeField, Range(0f, 1f)] private float _soundSuppression = 0.9f;

        [Tooltip("Vision only (not used yet): when on, sight passes this blocker with the given share of its range left.")]
        [SerializeField] private bool _seeThrough;

        [SerializeField, Range(0f, 1f)] private float _sightTransmission = 0.5f;

        [Tooltip("Free text: what this stands for in the real world (reference values the preset was calibrated to).")]
        [SerializeField, TextArea(2, 5)] private string _notes;

        /// <summary>Free text for the real-world reference of this material (shown in the inspector).</summary>
        public string Notes { get => _notes; set => _notes = value; }

        /// <summary>Loss in dB per metre the bake gives this material (infinity = blocking), at the grid's reference loss.</summary>
        public float DbPerMetre(float referenceDbPerMetre = Hearing.HearingGridData.DefaultReferenceDbPerMetre) =>
            Hearing.HearingGridData.DbPerMetre(_soundSuppression, referenceDbPerMetre);

        /// <summary>Loss in dB of a wall of this material, <paramref name="thicknessMetres"/> thick (the bake gives the same at any cell size).</summary>
        public float LossDb(float thicknessMetres, float referenceDbPerMetre = Hearing.HearingGridData.DefaultReferenceDbPerMetre) =>
            DbPerMetre(referenceDbPerMetre) * thicknessMetres;

        public float SoundSuppression
        {
            get => _soundSuppression;
            set => _soundSuppression = Mathf.Clamp01(value);
        }

        public bool SeeThrough => _seeThrough;
        public float SightTransmission => _sightTransmission;

        public static PerceptionMaterialData Create(float soundSuppression, string name = null)
        {
            var data = CreateInstance<PerceptionMaterialData>();
            data.SoundSuppression = soundSuppression;
            if (name != null)
                data.name = name;
            return data;
        }
    }
}
