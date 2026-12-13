using System.Collections.Generic;
using System.IO;
using Fixer33.Perception.Vision;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>Tools > Perception > Create Vision Test Scene: one cell per reference scenario (design 7.0), debug lines on, for manual play testing.</summary>
    internal static class VisionTestScene
    {
        private const string SceneFolder = "Assets/Scenes/Perception";
        private const float CellSpacing = 30f;

        [MenuItem("Tools/Perception/Create Vision Test Scene")]
        private static void Create()
        {
            if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;

            Directory.CreateDirectory(SceneFolder);
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            var visuals = new Dictionary<string, Material>
            {
                ["floor"] = SaveMaterial("Floor", new Color(0.35f, 0.37f, 0.4f), false),
                ["wall"] = SaveMaterial("Wall", new Color(0.7f, 0.68f, 0.62f), false),
                ["crate"] = SaveMaterial("Crate", new Color(0.55f, 0.38f, 0.2f), false),
                ["glass"] = SaveMaterial("Glass", new Color(0.5f, 0.8f, 1f, 0.3f), true),
                ["body"] = SaveMaterial("Body", new Color(0.85f, 0.3f, 0.25f), false),
            };
            VisionConeProfile profile = SaveAsset(VisionConeProfile.Create(), "Vision Cone Profile");
            PerceptionMaterialData concrete = SaveAsset(PerceptionMaterialData.Create(0.9f, "Concrete"), "Concrete");
            PerceptionMaterialData glass = PerceptionMaterialData.Create(0.5f, "Glass");
            glass.SetSight(true, VisionTestRoom.GlassTransmission);
            glass = SaveAsset(glass, "Vision Glass");

            var worldGo = new GameObject("Vision World");
            var world = worldGo.AddComponent<VisionWorld>();
            world.AmbientLevel = 0.05f; // dark: light matters. The sun (below) lights every open cell, a roof shades the last one.

            var sun = new GameObject("Sun").AddComponent<PerceptionLight>();
            sun.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            sun.Type = PerceptionLightType.Directional;
            sun.Intensity = 1f;

            var categories = new[]
            {
                SaveAsset(ScriptableObject.CreateInstance<VisionCategory>(), "Vision Category Body"),
                SaveAsset(ScriptableObject.CreateInstance<VisionCategory>(), "Vision Category Open Door"),
                SaveAsset(ScriptableObject.CreateInstance<VisionCategory>(), "Vision Category Item"),
            };

            string[] names =
            {
                "In front 3 m", "Half behind a crate", "Only the head over a crate", "In the periphery",
                "Behind glass", "Behind a wall", "Out of range", "Behind the viewer", "Dark room with a lamp", "Tall grass", "Objects", "Flashlights",
            };
            for (int i = 0; i < names.Length; i++)
            {
                VisionTestRoom room = VisionTestRoom.Build(new Vector3(i * CellSpacing, 0f, 0f), null, visuals, concrete, glass);
                room.Root.name = $"Cell {i + 1}: {names[i]}";
                BuildCell(room, i, profile, categories);
            }

            Camera.main.transform.SetPositionAndRotation(new Vector3(0f, 5f, -9f), Quaternion.Euler(20f, 0f, 0f));
            EditorSceneManager.SaveScene(scene, $"{SceneFolder}/Vision Test.unity");
            Selection.activeGameObject = worldGo;
            Debug.Log("[Perception] Vision test scene: one viewer per cell (debug lines on). Open Tools > Perception > Vision Debugger, press Play, " +
                      "select a viewer; cell 9 is a dark room with a lamp (toggle Light rays in the debugger, switch the lamp's Is On while playing), cell 10 is tall grass (stealth zones), the last one has objects (a body behind a crate edge, an open door, an item: noticed once per viewer, see Vision Debugger). " +
                      "cell 12 has two flashlights held by dummies in the dark, one pointing at the viewer (lit by its beam, the lamp seen) and one pointing away (the lamp seen dimly): the Vision Debugger lists the lights and why. " +
                      "Move a target or crate in the Scene view while playing.");
        }

        private static void BuildCell(VisionTestRoom room, int cell, VisionConeProfile profile, VisionCategory[] categories)
        {
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, profile);
            viewer.DrawDebug = true;
            switch (cell)
            {
                case 0:
                    room.AddHumanoid(new Vector3(0f, 0f, 3f));
                    break;
                case 1:
                    room.AddCrate(2f, 1.2f);
                    room.AddHumanoid(new Vector3(0f, 0f, 3f));
                    break;
                case 2:
                    room.AddCrate(2f, 1.5f);
                    room.AddHumanoid(new Vector3(0f, 0f, 3f));
                    break;
                case 3:
                    float angle = 80f * Mathf.Deg2Rad;
                    room.AddHumanoid(new Vector3(Mathf.Sin(angle) * 2f, 0f, Mathf.Cos(angle) * 2f));
                    break;
                case 4:
                    room.AddGlass(1.5f);
                    room.AddHumanoid(new Vector3(0f, 0f, 3f));
                    break;
                case 5:
                    room.AddHumanoid(new Vector3(4f, 0f, VisionTestRoom.WallZ + 3f));
                    break;
                case 6:
                    room.AddHumanoid(new Vector3(0f, 0f, 40f));
                    break;
                case 8:
                    // A roof shades the sun; one lamp lights the near target, the far one stays in the dark (its lines show the shadow rays).
                    room.AddRoof(3f, 3f, 14f);
                    room.AddLamp(new Vector3(0f, 2.6f, 1f), PerceptionLightType.Point, 8f, 1f, null, "Lamp");
                    room.AddHumanoid(new Vector3(0f, 0f, 3f), "Lit");
                    room.AddHumanoid(new Vector3(4f, 0f, 6.5f), "Dark");
                    break;
                case 9:
                    // Left: crouching in 2 m tall grass (all hidden, clarity x0.3). Right: standing in 1 m grass (head and chest out, partly hidden).
                    // Walk a target to within 1.5 m of the viewer's eye while playing: the grass stops hiding it (MinDistance).
                    room.AddStealthBox(new Vector3(-1.5f, 1f, 5f), new Vector3(2.4f, 2f, 2.4f), 0.3f, null, "Tall Grass");
                    room.AddStealthBox(new Vector3(1.5f, 0.5f, 5f), new Vector3(2.4f, 1f, 2.4f), 0.3f, null, "Low Grass");
                    room.AddHumanoid(new Vector3(-1.5f, 0f, 5f), "Hidden in grass");
                    room.AddHumanoid(new Vector3(1.5f, 0f, 5f), "Head and chest out");
                    break;
                case 10:
                    // Objects: a body lying on the floor behind a crate's edge (only part of it shows), an open door and an item in plain view.
                    // Each is noticed once per viewer (the Vision Debugger shows "noticed"); call MarkChanged() on one while playing to have it noticed again.
                    room.AddCrate(2f, 1.2f, -0.6f);
                    room.AddBody(new Vector3(0.4f, 0f, 4f), 90f, "Body", categories[0]);
                    room.AddDoor(new Vector3(-4f, 0f, 5f), 90f, "Open Door", categories[1]);
                    room.AddItem(new Vector3(3f, 0f, 3f), "Misplaced Item", categories[2]);
                    break;
                case 11:
                    // Seeing light: the world is dark. The left dummy points its flashlight at the viewer (the lamp is seen and the beam lights the eye: cyan line,
                    // "Lights" in the Vision Debugger, LitByBeam), the right one points it away (the lamp is seen, dimly, no beam). Switch a light's Is On or turn a dummy while playing.
                    room.AddFlashlight(new Vector3(-1f, 0f, 7f), 180f, name: "Flashlight At Viewer");
                    room.AddFlashlight(new Vector3(4f, 0f, 6f), 0f, name: "Flashlight Away");
                    break;
                default:
                    room.AddHumanoid(new Vector3(0f, 0f, -3f));
                    break;
            }
        }

        private static Material SaveMaterial(string name, Color color, bool transparent)
        {
            string path = $"{SceneFolder}/Vision {name}.mat";
            var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (existing != null)
                return existing;

            Shader shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            var material = new Material(shader) { name = $"Vision {name}", color = color };
            if (material.HasProperty("_BaseColor"))
                material.SetColor("_BaseColor", color);
            if (transparent && material.HasProperty("_Surface"))
            {
                material.SetFloat("_Surface", 1f);
                material.SetFloat("_Blend", 0f);
                material.SetOverrideTag("RenderType", "Transparent");
                material.renderQueue = 3000;
                material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                material.SetInt("_ZWrite", 0);
                material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            }

            AssetDatabase.CreateAsset(material, path);
            return material;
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
