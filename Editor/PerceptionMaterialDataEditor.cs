using Fixer33.Perception.Hearing;
using UnityEditor;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Shows what a suppression value means in dB: the loss per metre and the loss of a wall of a few usual thicknesses, with the same
    /// formula the bake uses (<see cref="HearingGridData.DbPerMetre(float, float)"/>), so what is shown is what a listener loses.
    /// </summary>
    [CustomEditor(typeof(PerceptionMaterialData))]
    [CanEditMultipleObjects]
    internal sealed class PerceptionMaterialDataEditor : UnityEditor.Editor
    {
        private static readonly (float metres, string label)[] Thicknesses =
        {
            (0.006f, "6 mm (glass)"),
            (0.04f, "4 cm (door)"),
            (0.15f, "15 cm (partition)"),
            (0.30f, "30 cm (outer wall)"),
        };

        /// <summary>The largest loss one face byte can hold (0.5 dB steps, 254 steps): a thicker element saturates and blocks.</summary>
        private const float FaceLimitDb = 127f;

        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            if (targets.Length != 1)
                return;

            var data = (PerceptionMaterialData)target;
            HearingGridData grid = FindGrid();
            float reference = grid != null ? grid.ReferenceDbPerMetre : HearingGridData.DefaultReferenceDbPerMetre;
            float perMetre = data.DbPerMetre(reference);

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Loss in dB (what the bake stores)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Reference", grid != null ? $"{reference:0.#} dB/m at s = 0.5 (grid '{grid.name}')" : $"{reference:0.#} dB/m at s = 0.5 (default)");
            if (float.IsPositiveInfinity(perMetre))
            {
                EditorGUILayout.HelpBox("Suppression 0.999 or more: this material blocks sound completely.", MessageType.None);
                return;
            }

            EditorGUILayout.LabelField("Per metre", $"{perMetre:0.#} dB/m");
            foreach ((float metres, string label) in Thicknesses)
            {
                float loss = data.LossDb(metres, reference);
                EditorGUILayout.LabelField(label, loss > FaceLimitDb ? $"{loss:0.#} dB  (above {FaceLimitDb:0} dB: blocks)" : $"{loss:0.#} dB");
            }

            EditorGUILayout.HelpBox(
                "A wall loses the same at any cell size. Faces hold up to 127 dB; more than that on one face blocks the sound. " +
                "A wall hit at an angle is not lengthened (the perpendicular thickness counts).", MessageType.None);
        }

        private static HearingGridData FindGrid()
        {
            HearingWorld world = HearingWorld.Instance != null ? HearingWorld.Instance : Object.FindFirstObjectByType<HearingWorld>();
            return world != null ? world.Grid : null;
        }
    }
}
