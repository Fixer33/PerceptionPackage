using Fixer33.Perception.Hearing;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>Scene view panel for the hearing grid view (Overlays menu, or Tools > Perception > Grid View).</summary>
    [Overlay(typeof(SceneView), PerceptionGridView.OverlayId, "Perception Grid", defaultDisplay = false)]
    internal sealed class PerceptionGridOverlay : IMGUIOverlay
    {
        public override void OnGUI()
        {
            PerceptionGridViewSettings s = PerceptionGridViewSettings.instance;
            EditorGUIUtility.labelWidth = 92f;
            EditorGUI.BeginChangeCheck();

            PerceptionGridView.Grid = (HearingGridData)EditorGUILayout.ObjectField(
                new GUIContent("Grid", "Empty = the grid of the HearingWorld in the scene"), PerceptionGridView.Grid, typeof(HearingGridData), false);
            HearingGridData grid = PerceptionGridView.ResolveGrid();
            if (grid == null)
                EditorGUILayout.HelpBox("No grid: add a HearingWorld with a grid, or pick one.", MessageType.Info);
            else if (!grid.IsBaked)
                EditorGUILayout.HelpBox("The grid is not baked yet.", MessageType.Info);
            else
                EditorGUILayout.LabelField($"Cells {grid.BakedCellSize:0.##} m, voxels {grid.BakedGeometryCellSize:0.###} m", EditorStyles.miniLabel);

            s.ShowVoxels = EditorGUILayout.ToggleLeft("Geometry voxels", s.ShowVoxels);
            s.ShowFaces = EditorGUILayout.ToggleLeft("Sound faces", s.ShowFaces);
            using (new EditorGUI.DisabledScope(!s.ShowFaces))
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Faces, dB", GUILayout.Width(60f));
                s.MinFaceDb = EditorGUILayout.FloatField(s.MinFaceDb, GUILayout.Width(36f));
                EditorGUILayout.MinMaxSlider(ref s.MinFaceDb, ref s.MaxFaceDb, 0f, 130f, GUILayout.MinWidth(80f));
                s.MaxFaceDb = EditorGUILayout.FloatField(s.MaxFaceDb, GUILayout.Width(36f));
                EditorGUILayout.EndHorizontal();
                s.ShowBlockingFaces = EditorGUILayout.ToggleLeft("Soundproof faces", s.ShowBlockingFaces);
                s.FaceAlpha = EditorGUILayout.Slider("Face opacity", s.FaceAlpha, 0.05f, 1f);
            }

            s.ShowField = EditorGUILayout.ToggleLeft("Last noise field (Play Mode)", s.ShowField);

            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField("Clip box", EditorStyles.boldLabel);
            s.ClipCenter = EditorGUILayout.Vector3Field("Center", s.ClipCenter);
            s.ClipSize = Vector3.Max(EditorGUILayout.Vector3Field("Size", s.ClipSize), Vector3.one * 0.1f);
            s.EditClip = EditorGUILayout.ToggleLeft("Edit with handles", s.EditClip);

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button(new GUIContent("Selection", "Fit the box to the selected objects")))
                FitSelection(s);
            if (GUILayout.Button(new GUIContent("Around view", "A 12 x 4 x 12 m box at the Scene view pivot")))
            {
                Vector3 pivot = SceneView.lastActiveSceneView != null ? SceneView.lastActiveSceneView.pivot : Vector3.zero;
                s.ClipCenter = pivot;
                s.ClipSize = new Vector3(12f, 4f, 12f);
            }

            EditorGUILayout.EndHorizontal();

            if (EditorGUI.EndChangeCheck())
            {
                s.SaveNow();
                SceneView.RepaintAll();
            }

            if (GUILayout.Button("Rebuild"))
                PerceptionGridView.MarkDirty();

            if (!string.IsNullOrEmpty(PerceptionGridView.Warning))
                EditorGUILayout.HelpBox(PerceptionGridView.Warning, MessageType.Warning);
            EditorGUILayout.LabelField(PerceptionGridView.Stats, EditorStyles.miniLabel);
        }

        private static void FitSelection(PerceptionGridViewSettings s)
        {
            bool any = false;
            var bounds = new Bounds();
            foreach (GameObject go in Selection.gameObjects)
            {
                foreach (var renderer in go.GetComponentsInChildren<Renderer>())
                    Add(renderer.bounds);
                foreach (var collider in go.GetComponentsInChildren<Collider>())
                    Add(collider.bounds);
                if (go.TryGetComponent(out PlayableVolume volume))
                    Add(volume.WorldBounds);
            }

            if (!any)
                return;
            s.ClipCenter = bounds.center;
            s.ClipSize = bounds.size + Vector3.one * 0.5f;

            void Add(Bounds b)
            {
                if (!any)
                    bounds = b;
                else
                    bounds.Encapsulate(b);
                any = true;
            }
        }

        [MenuItem("Tools/Perception/Grid View")]
        private static void Toggle()
        {
            SceneView view = SceneView.lastActiveSceneView;
            PerceptionGridView.SetShown(!PerceptionGridView.IsShown(view));
        }
    }
}
