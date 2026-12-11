using System.IO;
using Fixer33.Perception.Hearing;
using UnityEditor;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Turns <see cref="HearingPresets"/> into assets (noise profiles and materials) and gives listeners their three presets in the
    /// component's context menu. Running the command again resets the preset assets in place (the same GUIDs, so references survive).
    /// </summary>
    internal static class HearingPresetAssets
    {
        public const string DefaultFolder = "Assets/Fixer33/Perception Presets";
        public const string ProfilesSubfolder = "Noise Profiles";
        public const string MaterialsSubfolder = "Materials";

        [MenuItem("Tools/Perception/Create Hearing Presets")]
        private static void CreateInDefaultFolder() => CreateAll(DefaultFolder);

        [MenuItem("Tools/Perception/Create Hearing Presets In...")]
        private static void CreateInChosenFolder()
        {
            string chosen = EditorUtility.OpenFolderPanel("Folder for the hearing presets", "Assets", "");
            if (string.IsNullOrEmpty(chosen))
                return;

            string project = Path.GetFullPath(Application.dataPath + "/..").Replace('\\', '/');
            chosen = chosen.Replace('\\', '/');
            if (!chosen.StartsWith(project + "/Assets", System.StringComparison.OrdinalIgnoreCase))
            {
                EditorUtility.DisplayDialog("Hearing presets", "Pick a folder inside this project's Assets folder.", "OK");
                return;
            }

            CreateAll(chosen.Substring(project.Length + 1));
        }

        /// <summary>
        /// Creates (or resets) one asset per noise profile and material preset under <paramref name="folder"/>
        /// (<c>Noise Profiles</c> and <c>Materials</c> subfolders). Returns the number of assets written.
        /// </summary>
        public static int CreateAll(string folder)
        {
            EnsureFolder(folder);
            string profiles = EnsureFolder(folder + "/" + ProfilesSubfolder);
            string materials = EnsureFolder(folder + "/" + MaterialsSubfolder);
            int written = 0;

            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (HearingPresets.ProfilePreset preset in HearingPresets.Profiles)
                {
                    string path = $"{profiles}/{preset.Name}.asset";
                    var existing = AssetDatabase.LoadAssetAtPath<NoiseProfile>(path);
                    if (existing != null)
                    {
                        preset.Apply(existing);
                        EditorUtility.SetDirty(existing);
                    }
                    else
                    {
                        AssetDatabase.CreateAsset(preset.Create(), path);
                    }

                    written++;
                }

                foreach (HearingPresets.MaterialPreset preset in HearingPresets.Materials)
                {
                    string path = $"{materials}/{preset.Name}.asset";
                    var existing = AssetDatabase.LoadAssetAtPath<PerceptionMaterialData>(path);
                    if (existing != null)
                    {
                        preset.Apply(existing);
                        EditorUtility.SetDirty(existing);
                    }
                    else
                    {
                        AssetDatabase.CreateAsset(preset.Create(), path);
                    }

                    written++;
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[Perception] Hearing presets written to {folder}: {HearingPresets.Profiles.Count} noise profiles, {HearingPresets.Materials.Count} materials.");
            return written;
        }

        private static string EnsureFolder(string path)
        {
            path = path.TrimEnd('/');
            if (AssetDatabase.IsValidFolder(path))
                return path;
            int slash = path.LastIndexOf('/');
            string parent = slash > 0 ? EnsureFolder(path.Substring(0, slash)) : "Assets";
            string name = path.Substring(slash + 1);
            AssetDatabase.CreateFolder(parent, name);
            return path;
        }

        // ---- listener presets: the component's context menu -----------------------------------------------------------------------

        [MenuItem("CONTEXT/NoiseListener/Preset - Attentive (20 dB)")]
        private static void ApplyAttentive(MenuCommand command) => ApplyListener(command, HearingPresets.Attentive);

        [MenuItem("CONTEXT/NoiseListener/Preset - Distracted (30 dB)")]
        private static void ApplyDistracted(MenuCommand command) => ApplyListener(command, HearingPresets.Distracted);

        [MenuItem("CONTEXT/NoiseListener/Preset - Asleep (20 dB + 30 asleep)")]
        private static void ApplyAsleep(MenuCommand command) => ApplyListener(command, HearingPresets.Asleep);

        private static void ApplyListener(MenuCommand command, HearingPresets.ListenerPreset preset)
        {
            var listener = (NoiseListener)command.context;
            Undo.RecordObject(listener, "Listener preset " + preset.Name);
            preset.Apply(listener);
            EditorUtility.SetDirty(listener);
        }
    }
}
