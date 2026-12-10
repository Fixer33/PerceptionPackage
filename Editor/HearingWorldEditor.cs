using System.IO;
using Fixer33.Perception.Hearing;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    [CustomEditor(typeof(HearingWorld))]
    internal sealed class HearingWorldEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            var world = (HearingWorld)target;
            HearingGridData grid = world.Grid;

            EditorGUILayout.Space();
            if (grid == null)
            {
                if (GUILayout.Button("Create Grid Asset"))
                {
                    string path = EditorUtility.SaveFilePanelInProject("Hearing grid", "Hearing Grid", "asset", "Where to save the baked grid");
                    if (!string.IsNullOrEmpty(path))
                    {
                        grid = CreateInstance<HearingGridData>();
                        AssetDatabase.CreateAsset(grid, path);
                        var so = new SerializedObject(world);
                        so.FindProperty("_grid").objectReferenceValue = grid;
                        so.ApplyModifiedProperties();
                    }
                }

                return;
            }

            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Bake"))
                Bake(world, grid);
            bool shown = PerceptionGridView.IsShown(SceneView.lastActiveSceneView);
            if (GUILayout.Button(shown ? "Hide grid view" : "Show grid view"))
            {
                PerceptionGridView.Grid = null;
                PerceptionGridView.SetShown(!shown);
            }

            EditorGUILayout.EndHorizontal();

            if (grid.IsBaked)
            {
                Vector3Int dims = grid.CellDims;
                EditorGUILayout.HelpBox(
                    $"Sound cells {dims.x} x {dims.y} x {dims.z} at {grid.BakedCellSize} m, geometry voxels {grid.BakedGeometryCellSize:0.###} m\n" +
                    $"Stored bricks {grid.StoredBricks}, faces with loss {grid.ClosedFaces}, memory {grid.MemoryBytes / 1024f:F0} KB, bake {grid.BakeSeconds:F2} s",
                    MessageType.Info);
                if (!Mathf.Approximately(grid.BakedCellSize, grid.CellSize) || grid.BakedSubdivisions != grid.GeometrySubdivisions)
                    EditorGUILayout.HelpBox("Bake settings changed since the last bake.", MessageType.Warning);
            }

            if (Application.isPlaying && world.LastEvent != null)
            {
                NoiseEvent last = world.LastEvent;
                EditorGUILayout.HelpBox($"Last noise #{last.Id}: {last.SourceDb:F0} dB, cells {last.CellsSettled}, " +
                                        $"fill {(last.FillMilliseconds >= 0 ? last.FillMilliseconds.ToString("F2") + " ms" : "scheduled")}, active {world.ActiveEvents.Count}",
                    MessageType.None);
                Repaint();
            }
        }

        internal static void Bake(HearingWorld world, HearingGridData grid)
        {
            HearingGridBaker.Bake(grid);
            EditorUtility.SetDirty(grid);
            AssetDatabase.SaveAssetIfDirty(grid);
            if (Application.isPlaying)
                world.LoadGrid(grid);
            PerceptionGridView.MarkDirty();
            Debug.Log($"[Perception] Baked {grid.name}: {grid.StoredBricks} bricks, {grid.ClosedFaces} faces with loss, {grid.MemoryBytes / 1024f:F0} KB, {grid.BakeSeconds:F2} s");
        }

        private const string SceneFolder = "Assets/Scenes/Perception";

        [MenuItem("Tools/Perception/Create Hearing Test Scene")]
        private static void CreateTestScene()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            Directory.CreateDirectory(SceneFolder);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            PerceptionMaterialData concrete = SaveAsset(PerceptionMaterialData.Create(0.9f, "Concrete"), "Concrete");
            PerceptionMaterialData drywall = SaveAsset(PerceptionMaterialData.Create(0.85f, "Drywall"), "Drywall");
            PerceptionMaterialData door = SaveAsset(PerceptionMaterialData.Create(0.9f, "Door"), "Door");
            NoiseProfile step = SaveAsset(NoiseProfile.Create(55f, 40f, 0.5f, 0.4f), "Running Step");
            NoiseProfile slam = SaveAsset(NoiseProfile.Create(85f, 60f, 0.8f, 0.9f), "Door Slam");

            HearingTestHouse house = HearingTestHouse.Build(Vector3.zero, null, concrete, drywall, door);

            var volume = new GameObject("Playable Volume").AddComponent<PlayableVolume>();
            volume.transform.position = house.Volume.center;
            volume.Size = house.Volume.size;

            var worldGo = new GameObject("Hearing World");
            var world = worldGo.AddComponent<HearingWorld>();
            var grid = SaveAsset(CreateInstance<HearingGridData>(), "Hearing Grid");
            var so = new SerializedObject(world);
            so.FindProperty("_grid").objectReferenceValue = grid;
            so.ApplyModifiedPropertiesWithoutUndo();
            Bake(world, grid);

            Emitter("Emitter A (running steps)", house.Points["A"], step, 1f);
            Emitter("Emitter B (door slam)", house.Points["B"], slam, 4f);
            foreach (string room in new[] { "B", "C", "D", "E", "Outside", "A far" })
            {
                var listener = new GameObject($"Listener {room}").AddComponent<NoiseListener>();
                listener.transform.position = house.Points[room];
                listener.ThresholdDb = 20f;
            }

            Camera.main.transform.SetPositionAndRotation(new Vector3(0f, 22f, -18f), Quaternion.Euler(50f, 0f, 0f));
            EditorSceneManager.SaveScene(scene, $"{SceneFolder}/Hearing Test.unity");
            Selection.activeGameObject = worldGo;
        }

        private static void Emitter(string name, Vector3 position, NoiseProfile profile, float repeat)
        {
            var emitter = new GameObject(name).AddComponent<NoiseEmitter>();
            emitter.transform.position = position;
            emitter.Profile = profile;
            emitter.RepeatEvery = repeat;
        }

        private static T SaveAsset<T>(T asset, string name) where T : Object
        {
            string path = $"{SceneFolder}/{name}.asset";
            var existing = AssetDatabase.LoadAssetAtPath<T>(path);
            if (existing != null)
                return existing;
            AssetDatabase.CreateAsset(asset, path);
            return asset;
        }
    }
}
