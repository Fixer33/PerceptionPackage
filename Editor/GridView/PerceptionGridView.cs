using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Fixer33.Perception.Hearing;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Draws the hearing grid in the Scene view while the Perception Grid overlay is shown: geometry voxels (rasterized live inside the
    /// clip box, exactly as the bake sees them), sound-cell faces that take loss (in Play Mode the runtime grid of the HearingWorld, with
    /// dynamic obstacles stamped; otherwise the baked asset), and in Play Mode the last noise's field. Hovering shows what is under the mouse.
    /// </summary>
    [InitializeOnLoad]
    internal static class PerceptionGridView
    {
        public const string OverlayId = "fixer33-perception-grid";

        private static readonly BoxBoundsHandle ClipHandle = new();
        private static readonly QuadMeshBuilder Builder = new();
        private static readonly GUIContent LabelContent = new();

        private static List<Mesh> _voxelMeshes = new();
        private static List<Mesh> _faceMeshes = new();
        private static List<Mesh> _fieldMeshes = new();
        private static Material _opaque;
        private static Material _transparent;
        private static GeometryVoxelizer _voxelizer;
        private static bool _voxelsValid;
        private static Vector3 _voxelOrigin;
        private static float _voxelSize;
        private static bool _facesValid;
        private static int _builtKey;
        private static int _fieldEventId = -1;
        private static double _fieldBuiltAt;
        private static GUIStyle _labelStyle;

        /// <summary>Play Mode: the world whose runtime grid (dynamic obstacles stamped) the faces and hover info show; null = the asset.</summary>
        private static HearingWorld _runtime;

        /// <summary>Grid picked in the overlay; null = the scene's HearingWorld grid.</summary>
        public static HearingGridData Grid;

        public static string Stats { get; private set; } = "";
        public static string Warning { get; private set; } = "";

        static PerceptionGridView()
        {
            SceneView.duringSceneGui += OnSceneGUI;
            AssemblyReloadEvents.beforeAssemblyReload += Release;
            EditorApplication.playModeStateChanged += _ => MarkDirty();
        }

        public static HearingGridData ResolveGrid()
        {
            if (Grid != null)
                return Grid;
            HearingWorld world = HearingWorld.Instance != null ? HearingWorld.Instance : Object.FindFirstObjectByType<HearingWorld>();
            return world != null ? world.Grid : null;
        }

        public static bool IsShown(SceneView view) => view != null && view.TryGetOverlay(OverlayId, out var overlay) && overlay.displayed;

        public static void MarkDirty()
        {
            _builtKey = 0;
            SceneView.RepaintAll();
        }

        /// <summary>Shows or hides the overlay in the last active Scene view.</summary>
        public static void SetShown(bool shown)
        {
            SceneView view = SceneView.lastActiveSceneView;
            if (view != null && view.TryGetOverlay(OverlayId, out var overlay))
            {
                overlay.displayed = shown;
                view.Repaint();
            }
        }

        private static void OnSceneGUI(SceneView view)
        {
            if (!IsShown(view))
                return;

            PerceptionGridViewSettings settings = PerceptionGridViewSettings.instance;
            Event e = Event.current;
            view.wantsMouseMove = true;
            if (e.type == EventType.MouseMove)
                view.Repaint();

            DrawClip(settings);

            HearingGridData grid = ResolveGrid();
            if (grid == null || !grid.IsBaked)
                return;

            if (e.type != EventType.Repaint)
                return;

            HearingWorld world = HearingWorld.Instance;
            _runtime = Application.isPlaying && world != null && world.IsReady && world.Grid == grid ? world : null;
            int key = Key(grid, settings);
            if (_runtime != null)
                key = System.HashCode.Combine(key, _runtime.GridVersion);
            // Never wait for a stamp job: rebuild once it is done.
            if (key != _builtKey && GUIUtility.hotControl == 0 && (_runtime == null || !_runtime.IsStamping))
                Rebuild(grid, settings, key);
            UpdateField(grid, settings);

            EnsureMaterials();
            _opaque.SetPass(0);
            foreach (Mesh mesh in _voxelMeshes)
                Graphics.DrawMeshNow(mesh, Matrix4x4.identity);
            foreach (Mesh mesh in _fieldMeshes)
                Graphics.DrawMeshNow(mesh, Matrix4x4.identity);
            _transparent.SetPass(0);
            foreach (Mesh mesh in _faceMeshes)
                Graphics.DrawMeshNow(mesh, Matrix4x4.identity);

            Hover(grid, settings, e);
        }

        private static void DrawClip(PerceptionGridViewSettings settings)
        {
            Bounds clip = settings.Clip;
            using (new Handles.DrawingScope(new Color(1f, 1f, 1f, 0.6f)))
                Handles.DrawWireCube(clip.center, clip.size);

            if (!settings.EditClip)
                return;

            ClipHandle.center = clip.center;
            ClipHandle.size = clip.size;
            EditorGUI.BeginChangeCheck();
            ClipHandle.DrawHandle();
            if (EditorGUI.EndChangeCheck())
            {
                settings.ClipCenter = ClipHandle.center;
                settings.ClipSize = ClipHandle.size;
                settings.SaveNow();
            }
        }

        private static int Key(HearingGridData grid, PerceptionGridViewSettings s)
        {
            int hash = System.HashCode.Combine(grid.GetHashCode(), grid.BakeVersion, s.ClipCenter, s.ClipSize, s.ShowVoxels, s.ShowFaces);
            hash = System.HashCode.Combine(hash, s.ShowBlockingFaces, s.MinFaceDb, s.MaxFaceDb, s.FaceAlpha, s.MaxVoxels);
            return hash == 0 ? 1 : hash;
        }

        private static void Rebuild(HearingGridData grid, PerceptionGridViewSettings settings, int key)
        {
            var timer = Stopwatch.StartNew();
            QuadMeshBuilder.Destroy(_voxelMeshes);
            QuadMeshBuilder.Destroy(_faceMeshes);
            Warning = "";
            _voxelsValid = false;
            _facesValid = false;
            int voxels = 0;
            int quads = 0;
            Bounds clip = settings.Clip;

            if (settings.ShowVoxels)
            {
                voxels = BuildVoxels(grid, settings, clip);
                quads += Builder.Quads;
                _voxelMeshes = Builder.Finish();
            }

            if (settings.ShowFaces)
            {
                BuildFaces(grid, settings, clip);
                quads += Builder.Quads;
                _faceMeshes = Builder.Finish();
                _facesValid = true;
            }

            _builtKey = key;
            Stats = $"{voxels:N0} solid voxels, {quads:N0} quads, built in {timer.Elapsed.TotalMilliseconds:F0} ms";
        }

        private static int BuildVoxels(HearingGridData grid, PerceptionGridViewSettings settings, Bounds clip)
        {
            float size = grid.BakedGeometryCellSize;
            Vector3 origin = grid.Origin;
            Vector3Int min = Vector3Int.FloorToInt((clip.min - origin) / size);
            Vector3Int max = Vector3Int.CeilToInt((clip.max - origin) / size);
            Vector3Int regionSize = Vector3Int.Max(max - min, Vector3Int.one);
            long count = (long)regionSize.x * regionSize.y * regionSize.z;
            if (count > settings.MaxVoxels)
            {
                Warning = $"Clip box holds {count:N0} voxels (limit {settings.MaxVoxels:N0}): shrink it to see voxels.";
                return 0;
            }

            _voxelizer ??= new GeometryVoxelizer();
            _voxelizer.Rasterize(grid.BakedSettings, origin, size, min, regionSize, true);
            _voxelOrigin = origin;
            _voxelSize = size;
            _voxelsValid = true;

            var palette = new Color32[_voxelizer.Palette.Count + 1];
            for (int i = 0; i < _voxelizer.Palette.Count; i++)
                palette[i + 1] = MaterialColor(_voxelizer.Palette[i], grid);

            int solid = 0;
            var cube = Vector3.one * size;
            for (int z = 0; z < regionSize.z; z++)
            for (int y = 0; y < regionSize.y; y++)
            for (int x = 0; x < regionSize.x; x++)
            {
                int index = _voxelizer.Index(x, y, z);
                if (_voxelizer.Fraction[index] <= 0f)
                    continue;

                solid++;
                Color32 color = palette[_voxelizer.Material[index]];
                Vector3 voxelMin = origin + (Vector3)(min + new Vector3Int(x, y, z)) * size;
                for (int axis = 0; axis < 3; axis++)
                {
                    for (int side = -1; side <= 1; side += 2)
                    {
                        var n = new Vector3Int(x, y, z);
                        n[axis] += side;
                        if (n[axis] >= 0 && n[axis] < regionSize[axis] && _voxelizer.Fraction[_voxelizer.Index(n.x, n.y, n.z)] > 0f)
                            continue; // hidden by a solid neighbour
                        Builder.BoxFace(voxelMin, cube, axis, side > 0, QuadMeshBuilder.Shade(color, axis, side > 0));
                    }
                }
            }

            return solid;
        }

        private static void BuildFaces(HearingGridData grid, PerceptionGridViewSettings settings, Bounds clip)
        {
            float cell = grid.BakedCellSize;
            Vector3Int dims = grid.CellDims;
            Vector3Int min = Vector3Int.Max(grid.WorldToCell(clip.min), Vector3Int.zero);
            Vector3Int max = Vector3Int.Min(grid.WorldToCell(clip.max), dims - Vector3Int.one);
            byte alpha = (byte)Mathf.RoundToInt(settings.FaceAlpha * 255f);
            float inset = cell * 0.03f;

            for (int z = min.z; z <= max.z; z++)
            for (int y = min.y; y <= max.y; y++)
            for (int x = min.x; x <= max.x; x++)
            {
                var c = new Vector3Int(x, y, z);
                for (int axis = 0; axis < 3; axis++)
                {
                    if (!FaceVisible(grid, settings, c, axis, out float db))
                        continue;

                    Color32 color = FaceColor(db);
                    color.a = alpha;
                    Vector3 faceMin = grid.CellMin(c);
                    Vector3 faceSize = Vector3.one * cell;
                    int u = (axis + 1) % 3;
                    int v = (axis + 2) % 3;
                    faceMin[u] += inset;
                    faceMin[v] += inset;
                    faceSize[u] -= inset * 2f;
                    faceSize[v] -= inset * 2f;
                    Builder.BoxFace(faceMin, faceSize, axis, true, color);
                }
            }
        }

        /// <summary>Face above <paramref name="lower"/> along <paramref name="axis"/> passes the view filters (volume edges never do).</summary>
        private static bool FaceVisible(HearingGridData grid, PerceptionGridViewSettings settings, Vector3Int lower, int axis, out float db)
        {
            db = 0f;
            Vector3Int upper = lower;
            upper[axis] += 1;
            if (IsOutside(grid, lower) || IsOutside(grid, upper))
                return false;

            byte face = ReadByte(grid, lower, axis);
            if (face == 0)
                return false;
            if (face == HearingGridData.Blocking)
            {
                db = float.PositiveInfinity;
                return settings.ShowBlockingFaces;
            }

            db = face * grid.BakedDbPerUnit;
            return db >= settings.MinFaceDb && db <= settings.MaxFaceDb;
        }

        private static void UpdateField(HearingGridData grid, PerceptionGridViewSettings settings)
        {
            HearingWorld world = HearingWorld.Instance;
            NoiseEvent noise = settings.ShowField && Application.isPlaying && world != null && world.IsReady ? world.LastEvent : null;
            if (noise == null)
            {
                if (_fieldMeshes.Count > 0)
                    QuadMeshBuilder.Destroy(_fieldMeshes);
                _fieldEventId = -1;
                return;
            }

            if (noise.Id == _fieldEventId && EditorApplication.timeSinceStartup - _fieldBuiltAt < 1.0)
                return;
            if (!noise.TryComplete())
                return; // draw it once its fill is done; never wait for it here
            if (!noise.HasOwnField)
                return; // heard through listener fields only (design 6.8): nothing of its own to draw

            _fieldEventId = noise.Id;
            _fieldBuiltAt = EditorApplication.timeSinceStartup;
            QuadMeshBuilder.Destroy(_fieldMeshes);

            HearingGridView view = world.View;
            Bounds clip = settings.Clip;
            Vector3Int dims = grid.CellDims;
            Vector3Int min = Vector3Int.Max(grid.WorldToCell(clip.min), Vector3Int.zero);
            Vector3Int max = Vector3Int.Min(grid.WorldToCell(clip.max), dims - Vector3Int.one);
            float cell = grid.BakedCellSize;
            for (int z = min.z; z <= max.z; z++)
            for (int y = min.y; y <= max.y; y++)
            for (int x = min.x; x <= max.x; x++)
            {
                if (!noise.Field.TryGet(view, new int3(x, y, z), out FieldCell value))
                    continue;

                float level = noise.SourceDb - value.Attenuation;
                float t = Mathf.Clamp01(level / Mathf.Max(1f, noise.SourceDb));
                Color color = Color.Lerp(new Color(0.15f, 0.35f, 1f), new Color(1f, 0.35f, 0.1f), t);
                Builder.Cube(grid.CellCenter(new Vector3Int(x, y, z)), cell * 0.3f, color);
            }

            _fieldMeshes = Builder.Finish();
        }

        private static void Hover(HearingGridData grid, PerceptionGridViewSettings settings, Event e)
        {
            Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
            Bounds clip = settings.Clip;
            float best = float.MaxValue;
            string text = null;
            Vector3 point = default;

            if (_voxelsValid && settings.ShowVoxels)
            {
                Vector3Int regionMin = _voxelizer.RegionMin;
                Vector3Int regionMax = regionMin + _voxelizer.RegionSize;
                if (March(ray, _voxelOrigin, _voxelSize, regionMin, regionMax, (c, _, _, _) =>
                    {
                        Vector3Int l = c - regionMin;
                        return _voxelizer.Fraction[_voxelizer.Index(l.x, l.y, l.z)] > 0f;
                    }, out float distance, out Vector3Int hit, out _, out _))
                {
                    best = distance;
                    point = ray.GetPoint(distance);
                    Vector3Int l = hit - regionMin;
                    int index = _voxelizer.Index(l.x, l.y, l.z);
                    ushort id = _voxelizer.Material[index];
                    PerceptionMaterialData material = id > 0 ? _voxelizer.Palette[id - 1] : null;
                    float perMetre = _voxelizer.Fraction[index] > 0f ? _voxelizer.Loss[index] / (_voxelSize * _voxelizer.Fraction[index]) : 0f;
                    text = $"Voxel {hit} ({_voxelSize:0.###} m)\n" +
                           $"Material: {(material != null ? material.name : "default")}, filled {_voxelizer.Fraction[index] * 100f:F0}%\n" +
                           $"Loss: {(float.IsPositiveInfinity(perMetre) ? "soundproof" : $"{perMetre:F0} dB/m")}";
                }
            }

            if (_facesValid && settings.ShowFaces)
            {
                Vector3Int min = Vector3Int.Max(grid.WorldToCell(clip.min), Vector3Int.zero);
                Vector3Int max = Vector3Int.Min(grid.WorldToCell(clip.max) + Vector3Int.one, grid.CellDims);
                int faceAxis = -1;
                if (March(ray, grid.Origin, grid.BakedCellSize, min, max, (c, axis, sign, previous) =>
                    {
                        if (axis < 0)
                            return false;
                        faceAxis = axis;
                        return FaceVisible(grid, settings, sign > 0 ? previous : c, axis, out _);
                    }, out float distance, out Vector3Int hit, out Vector3Int before, out int sign) && distance < best)
                {
                    best = distance;
                    point = ray.GetPoint(distance);
                    Vector3Int lower = sign > 0 ? before : hit;
                    FaceVisible(grid, settings, lower, faceAxis, out float db);
                    Vector3Int upper = lower;
                    upper[faceAxis] += 1;
                    text = $"Face {"XYZ"[faceAxis]} between cells {lower} and {upper}: {Db(db)}";
                }
            }

            if (text == null)
                return;

            Vector3Int cell = grid.WorldToCell(point - ray.direction * 0.001f);
            text += "\n" + CellInfo(grid, cell);

            using (new Handles.DrawingScope(new Color(1f, 1f, 1f, 0.9f)))
                Handles.DrawWireCube(grid.CellCenter(cell), Vector3.one * grid.BakedCellSize);

            _labelStyle ??= new GUIStyle(EditorStyles.helpBox) { fontSize = 11, richText = false, padding = new RectOffset(6, 6, 4, 4) };
            LabelContent.text = text;
            Handles.BeginGUI();
            Vector2 size = _labelStyle.CalcSize(LabelContent);
            Vector2 position = e.mousePosition + new Vector2(16f, 16f);
            GUI.Label(new Rect(position, size), LabelContent, _labelStyle);
            Handles.EndGUI();
        }

        private static string CellInfo(HearingGridData grid, Vector3Int cell)
        {
            int slot = grid.BrickSlot(cell);
            if (IsOutside(grid, cell))
                return $"Cell {cell}: outside every volume (open air, straight-line hearing)";

            var text = new StringBuilder();
            text.Append($"Cell {cell} ({grid.BakedCellSize:0.##} m){(slot == HearingGridData.BrickAir ? ", air brick" : "")}, filled {ReadByte(grid, cell, HearingGridData.FillByte) / 2.54f:F0}%\n");
            for (int axis = 0; axis < 3; axis++)
            {
                text.Append(axis == 0 ? "Faces " : "  ");
                text.Append($"+{"XYZ"[axis]} {Db(FaceDb(grid, FaceBetween(grid, cell, axis, 1)))}, ");
                text.Append($"-{"XYZ"[axis]} {Db(FaceDb(grid, FaceBetween(grid, cell, axis, -1)))}");
            }

            return text.ToString();
        }

        private static bool IsOutside(HearingGridData grid, Vector3Int cell) =>
            _runtime != null ? _runtime.IsOutsideCell(new int3(cell.x, cell.y, cell.z)) : grid.IsOutsideCell(cell);

        /// <summary>A stored byte: the runtime grid in Play Mode (the asset while a stamp job is writing it), else the asset.</summary>
        private static byte ReadByte(HearingGridData grid, Vector3Int cell, int index) =>
            _runtime != null && _runtime.TryReadCell(new int3(cell.x, cell.y, cell.z), index, out byte value) ? value : grid.ReadCell(cell, index);

        private static byte FaceBetween(HearingGridData grid, Vector3Int cell, int axis, int sign)
        {
            Vector3Int step = Vector3Int.zero;
            step[axis] = 1;
            Vector3Int lower = sign > 0 ? cell : cell - step;
            if (IsOutside(grid, lower) || IsOutside(grid, lower + step))
                return HearingGridData.Blocking;
            return ReadByte(grid, lower, axis);
        }

        private static float FaceDb(HearingGridData grid, byte face) => face == HearingGridData.Blocking ? float.PositiveInfinity : face * grid.BakedDbPerUnit;

        private static string Db(float db) => float.IsPositiveInfinity(db) ? "blocked" : db <= 0f ? "open" : $"{db:0.#} dB";

        private delegate bool StepTest(Vector3Int cell, int axis, int sign, Vector3Int previous);

        /// <summary>
        /// Walks a ray through grid cells inside [min, max). <paramref name="test"/> gets each entered cell (axis -1 for the first one) and
        /// the axis and direction it was entered by; the walk stops at the first true.
        /// </summary>
        private static bool March(Ray ray, Vector3 origin, float size, Vector3Int min, Vector3Int max, StepTest test,
            out float distance, out Vector3Int hit, out Vector3Int previous, out int hitSign)
        {
            distance = 0f;
            hit = previous = default;
            hitSign = 0;
            Vector3 o = (ray.origin - origin) / size;
            Vector3 d = ray.direction;
            float t0 = 0f, t1 = float.MaxValue;
            for (int a = 0; a < 3; a++)
            {
                if (Mathf.Abs(d[a]) < 1e-9f)
                {
                    if (o[a] < min[a] || o[a] > max[a])
                        return false;
                    continue;
                }

                float ta = (min[a] - o[a]) / d[a];
                float tb = (max[a] - o[a]) / d[a];
                if (ta > tb)
                    (ta, tb) = (tb, ta);
                t0 = Mathf.Max(t0, ta);
                t1 = Mathf.Min(t1, tb);
            }

            if (t0 > t1)
                return false;

            Vector3 p = o + d * (t0 + 1e-4f);
            var cell = Vector3Int.Min(Vector3Int.Max(Vector3Int.FloorToInt(p), min), max - Vector3Int.one);
            if (test(cell, -1, 0, cell))
            {
                distance = t0 * size;
                hit = previous = cell;
                return true;
            }

            var step = new Vector3Int(d.x > 0 ? 1 : -1, d.y > 0 ? 1 : -1, d.z > 0 ? 1 : -1);
            Vector3 tMax = default, tDelta = default;
            for (int a = 0; a < 3; a++)
            {
                if (Mathf.Abs(d[a]) < 1e-9f)
                {
                    tMax[a] = float.MaxValue;
                    tDelta[a] = float.MaxValue;
                    continue;
                }

                float boundary = cell[a] + (step[a] > 0 ? 1 : 0);
                tMax[a] = (boundary - o[a]) / d[a];
                tDelta[a] = Mathf.Abs(1f / d[a]);
            }

            for (int i = 0; i < 100000; i++)
            {
                int axis = tMax.x < tMax.y ? (tMax.x < tMax.z ? 0 : 2) : (tMax.y < tMax.z ? 1 : 2);
                float t = tMax[axis];
                if (t > t1)
                    return false;

                Vector3Int before = cell;
                cell[axis] += step[axis];
                tMax[axis] += tDelta[axis];
                if (cell[axis] < min[axis] || cell[axis] >= max[axis])
                    return false;

                if (test(cell, axis, step[axis], before))
                {
                    distance = t * size;
                    hit = cell;
                    previous = before;
                    hitSign = step[axis];
                    return true;
                }
            }

            return false;
        }

        private static Color32 MaterialColor(PerceptionMaterialData material, HearingGridData grid)
        {
            if (material == null)
                return new Color32(165, 165, 165, 255);
            if (float.IsPositiveInfinity(grid.BakedSettings.DbPerMetre(material.SoundSuppression)))
                return new Color32(45, 45, 55, 255);

            uint hash = 2166136261;
            foreach (char c in material.name)
                hash = (hash ^ c) * 16777619;
            Color color = Color.HSVToRGB((hash % 360) / 360f, 0.5f, 0.92f);
            return color;
        }

        private static Color32 FaceColor(float db)
        {
            if (float.IsPositiveInfinity(db))
                return new Color32(150, 40, 200, 255);
            if (db < 3f)
                return Color.Lerp(new Color(0.25f, 0.9f, 0.35f), new Color(0.95f, 0.88f, 0.25f), db / 3f);
            if (db < 20f)
                return Color.Lerp(new Color(0.95f, 0.88f, 0.25f), new Color(0.95f, 0.5f, 0.15f), (db - 3f) / 17f);
            return Color.Lerp(new Color(0.95f, 0.5f, 0.15f), new Color(0.75f, 0.1f, 0.1f), Mathf.Clamp01((db - 20f) / 40f));
        }

        private static void EnsureMaterials()
        {
            if (_opaque != null && _transparent != null)
                return;

            Shader shader = Shader.Find("Hidden/Internal-Colored");
            _opaque = Make(shader, true);
            _transparent = Make(shader, false);
        }

        private static Material Make(Shader shader, bool zWrite)
        {
            var material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            material.SetInt("_Cull", (int)CullMode.Off);
            material.SetInt("_ZWrite", zWrite ? 1 : 0);
            material.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            return material;
        }

        private static void Release()
        {
            QuadMeshBuilder.Destroy(_voxelMeshes);
            QuadMeshBuilder.Destroy(_faceMeshes);
            QuadMeshBuilder.Destroy(_fieldMeshes);
            _voxelizer?.Dispose();
            _voxelizer = null;
            if (_opaque != null)
                Object.DestroyImmediate(_opaque);
            if (_transparent != null)
                Object.DestroyImmediate(_transparent);
            _builtKey = 0;
        }
    }
}
