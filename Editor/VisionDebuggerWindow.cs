using System.Collections.Generic;
using Fixer33.Perception.Vision;
using UnityEditor;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Tools > Perception > Vision Debugger. Pick a viewer (follow the selection or use the dropdown) and, in Play Mode, see every target with
    /// the verdict (<see cref="VisionVerdict"/>), the clarity and its factors; expand a row for what each test point did (cone, distance,
    /// angle, line of sight, transmission, blocker, hops). The toolbar toggles the debug lines of the world (all viewers) and of the picked
    /// viewer. Uses <see cref="VisionWorld.Explain"/>, which allocates: fine for a tool that only runs while the window is open.
    /// </summary>
    internal sealed class VisionDebuggerWindow : EditorWindow
    {
        private const double RepaintInterval = 0.15;
        private const int MaxRows = 200;

        private bool _follow = true;
        private VisionViewer _picked;
        private Vector2 _scroll;
        private double _lastRepaint;
        private GUIStyle _rowStyle;
        private readonly HashSet<VisionTarget> _expanded = new();
        private readonly Dictionary<VisionTarget, VisionExplanation> _explanations = new();

        [MenuItem("Tools/Perception/Vision Debugger")]
        private static void Open()
        {
            var window = GetWindow<VisionDebuggerWindow>("Vision Debugger");
            window.minSize = new Vector2(420f, 240f);
        }

        private void OnEnable()
        {
            SceneView.duringSceneGui += OnSceneGui;
            EditorApplication.update += OnUpdate;
            Selection.selectionChanged += Repaint;
        }

        private void OnDisable()
        {
            SceneView.duringSceneGui -= OnSceneGui;
            EditorApplication.update -= OnUpdate;
            Selection.selectionChanged -= Repaint;
        }

        private void OnUpdate()
        {
            if (!Application.isPlaying || EditorApplication.timeSinceStartup - _lastRepaint < RepaintInterval)
                return;
            _lastRepaint = EditorApplication.timeSinceStartup;
            Repaint();
            if (_expanded.Count > 0)
                SceneView.RepaintAll();
        }

        private VisionViewer CurrentViewer()
        {
            if (_follow && Selection.activeGameObject != null)
            {
                VisionViewer selected = Selection.activeGameObject.GetComponentInParent<VisionViewer>();
                if (selected != null)
                    return selected;
            }

            if (_picked != null)
                return _picked;
            return VisionViewer.All.Count > 0 ? VisionViewer.All[0] : null;
        }

        private void OnGUI()
        {
            _rowStyle ??= new GUIStyle(EditorStyles.miniButtonLeft) { alignment = TextAnchor.MiddleLeft, richText = true, fixedHeight = 20f };

            if (!Application.isPlaying)
            {
                EditorGUILayout.HelpBox("Enter Play Mode: the debugger lists what the viewer you pick sees and why not.", MessageType.Info);
                DrawGlobalToolbar(null);
                _explanations.Clear();
                return;
            }

            VisionWorld world = VisionWorld.Instance;
            if (world == null)
            {
                EditorGUILayout.HelpBox("No VisionWorld is running.", MessageType.Info);
                _explanations.Clear();
                return;
            }

            VisionViewer viewer = CurrentViewer();
            DrawGlobalToolbar(viewer);
            if (viewer == null)
            {
                EditorGUILayout.HelpBox("No viewer: add a VisionViewer, or pick one.", MessageType.Info);
                _explanations.Clear();
                return;
            }

            IReadOnlyList<VisionTarget> targets = VisionTarget.All;
            EditorGUILayout.LabelField($"{viewer.name}: {targets.Count} target(s), {viewer.Visible.Count} seen", EditorStyles.miniBoldLabel);
            _explanations.Clear();
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            int rows = Mathf.Min(targets.Count, MaxRows);
            for (int i = 0; i < rows; i++)
            {
                VisionTarget target = targets[i];
                if (target == null)
                    continue;

                VisionExplanation x = world.Explain(viewer, target);
                _explanations[target] = x;
                DrawRow(x);
                if (_expanded.Contains(target))
                    DrawDetails(x);
            }

            if (targets.Count > rows)
                EditorGUILayout.LabelField($"... and {targets.Count - rows} more", EditorStyles.miniLabel);
            if (targets.Count == 0)
                EditorGUILayout.LabelField("No VisionTarget in the scene.", EditorStyles.miniLabel);
            DrawLights(world, viewer);
            EditorGUILayout.EndScrollView();
        }

        /// <summary>The lights the viewer sees (lamps in view, beams on its eye) and why it does not see the others (<see cref="VisionWorld.ExplainLight"/>).</summary>
        private void DrawLights(VisionWorld world, VisionViewer viewer)
        {
            IReadOnlyList<PerceptionLight> lights = PerceptionLight.All;
            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField($"Lights: {viewer.SeenLights.Count} seen{(viewer.IsLitByBeam ? ", lit by a beam" : "")}  (darkness {world.SeenLightDarkness:0.00})",
                EditorStyles.miniBoldLabel);
            var small = new GUIStyle(EditorStyles.miniLabel) { richText = true };
            int shown = 0;
            for (int i = 0; i < lights.Count && shown < MaxRows; i++)
            {
                PerceptionLight light = lights[i];
                if (light == null || light.Type == PerceptionLightType.Directional)
                    continue;

                shown++;
                SeenLightExplanation x = world.ExplainLight(viewer, light);
                string flags = (x.InView ? "  in view" : "") + (x.LitByBeam ? "  lit by the beam" : "");
                string carrier = light.Carrier != null ? $"  carried by {light.Carrier.name}" : "";
                EditorGUILayout.LabelField($"<color={ColorOf(x.Verdict)}><b>{x.Verdict}</b></color>  {light.name}  strength {x.Strength:0.00}{flags}  " +
                                           $"{x.Distance:0.0} m, {x.Cone}{(x.Beam ? $", beam {x.IntensityAtViewer:0.00}" : "")}{(!x.RayVisible && !string.IsNullOrEmpty(x.BlockerName) ? $", blocked by {x.BlockerName}" : "")}{carrier}",
                    small);
            }

            if (shown == 0)
                EditorGUILayout.LabelField("No PerceptionLight (point or spot) in the scene.", EditorStyles.miniLabel);
        }

        private static string ColorOf(SeenLightVerdict verdict) => verdict switch
        {
            SeenLightVerdict.Seen => "#5fd068",
            SeenLightVerdict.Pending or SeenLightVerdict.NotScanned => "#f0a030",
            SeenLightVerdict.Blocked or SeenLightVerdict.TooDim => "#ee6666",
            _ => "#a0a0a0",
        };

        private void DrawGlobalToolbar(VisionViewer viewer)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            _follow = GUILayout.Toggle(_follow, new GUIContent("Follow selection", "Use the VisionViewer on the selected object"), EditorStyles.toolbarButton);

            IReadOnlyList<VisionViewer> viewers = VisionViewer.All;
            if (viewers.Count > 0)
            {
                var names = new string[viewers.Count];
                int index = 0;
                for (int i = 0; i < viewers.Count; i++)
                {
                    names[i] = viewers[i] != null ? viewers[i].name : "(destroyed)";
                    if (viewers[i] == viewer)
                        index = i;
                }

                int picked = EditorGUILayout.Popup(index, names, EditorStyles.toolbarPopup);
                if (picked != index && viewers[picked] != null)
                {
                    _picked = viewers[picked];
                    _follow = false;
                }
            }

            GUILayout.FlexibleSpace();
            if (viewer != null)
            {
                bool draw = GUILayout.Toggle(viewer.DrawDebug, new GUIContent("Lines: this viewer", "Draw this viewer's cones and rays while playing"), EditorStyles.toolbarButton);
                if (draw != viewer.DrawDebug)
                    viewer.DrawDebug = draw;
            }

            VisionDebugDraw.Enabled = GUILayout.Toggle(VisionDebugDraw.Enabled, new GUIContent("Lines: all", "Draw the debug lines of every viewer (global toggle)"),
                EditorStyles.toolbarButton);
            VisionDebugDraw.DrawLightRays = GUILayout.Toggle(VisionDebugDraw.DrawLightRays,
                new GUIContent("Light rays", "Draw the shadow rays from the sampled points to the lights (orange = lit, grey = shadowed)"), EditorStyles.toolbarButton);
            VisionDebugDraw.DrawInGameView = GUILayout.Toggle(VisionDebugDraw.DrawInGameView,
                new GUIContent("Game view", "Also draw the lines in the Game view with GL (works in builds)"), EditorStyles.toolbarButton);
            EditorGUILayout.EndHorizontal();
        }

        private void DrawRow(VisionExplanation x)
        {
            ClarityFactors f = x.Factors;
            string factors = x.Verdict is VisionVerdict.Seen or VisionVerdict.Blocked or VisionVerdict.Pending
                ? $"  parts {f.Parts:0.00} trans {f.Transmission:0.00} dist {f.Distance:0.00} cone {f.Cone:0.00} vis {f.Visibility:0.00} light {f.Light:0.00}{(x.Light.Active ? $" ({x.Light.Cached:0.00} lx)" : "")} stealth {f.StealthZone:0.00}"
                : "";
            string kind = "";
            if (x.Kind == VisionTargetKind.Object)
            {
                string noticed = x.Noticed ? "noticed" : x.AboveThreshold ? "notices now" : "not noticed";
                kind = $"  <color=#8ab4f0>[object{(x.Category != null ? " " + x.Category.name : "")}  threshold {x.NoticeThreshold:0.00}  {noticed}  state {x.StateVersion}]</color>";
            }

            string text = $"<color={ColorOf(x.Verdict)}><b>{x.Verdict}</b></color>  {x.Target.name}{kind}  clarity {x.Clarity:0.00}{factors}";
            bool open = _expanded.Contains(x.Target);
            bool now = GUILayout.Toggle(open, text, _rowStyle);
            if (now != open)
            {
                if (now)
                    _expanded.Add(x.Target);
                else
                    _expanded.Remove(x.Target);
                Selection.activeGameObject = x.Target.gameObject;
            }
        }

        private static void DrawDetails(VisionExplanation x)
        {
            EditorGUI.indentLevel++;
            foreach (VisionPointExplanation p in x.Points)
            {
                string cone = p.Cone != VisionCone.None ? $"{p.Cone}, " : "";
                string line = $"[{p.Index}] w {p.Weight:0.0#}  <color={ColorOf(p.Verdict)}>{p.Verdict}</color>  {cone}{p.Distance:0.0} m, {p.Angle:0} deg, pitch {p.Pitch:0}";
                if (p.Visible && p.Transmission < 0.999f)
                    line += $"  through see-through x{p.Transmission:0.00}";
                if (p.HopPoints != null && p.HopPoints.Length > 0)
                    line += $"  {p.HopPoints.Length} hop(s)";
                if (!string.IsNullOrEmpty(p.BlockerName))
                    line += $"  blocked by {p.BlockerName}";
                if (p.StealthZones != null && p.StealthZones.Length > 0)
                {
                    line += $"  stealth {p.Stealth:0.00}:";
                    foreach (VisionStealthContribution zone in p.StealthZones)
                    {
                        string zoneColor = zone.State == StealthZoneState.Applies ? "#80d050" : "#a0a0a0";
                        line += $" <color={zoneColor}>{(zone.Zone != null ? zone.Zone.name : "(destroyed)")} {zone.State}</color>";
                    }
                }

                EditorGUILayout.LabelField(line, new GUIStyle(EditorStyles.miniLabel) { richText = true });
            }

            VisionLightExplanation light = x.Light;
            if (light != null && light.Active)
            {
                var small = new GUIStyle(EditorStyles.miniLabel) { richText = true };
                EditorGUILayout.LabelField($"light: illuminance {light.Illuminance:0.00} (lights {light.Direct:0.00}, baked {light.Probe:0.00}, ambient floor {light.Ambient:0.00}), " +
                                           $"factor {light.Factor:0.00}, used by clarity {light.Cached:0.00}", small);
                foreach (VisionLightContribution c in light.Contributions)
                {
                    string color = c.State == LightContributionState.Lit ? "#ffa030" : c.State == LightContributionState.Shadowed ? "#a0a0a8" : "#707070";
                    string share = c.State is LightContributionState.Lit or LightContributionState.Shadowed ? $"  {c.Contribution:0.00} of {c.Unshadowed:0.00}" : "";
                    EditorGUILayout.LabelField($"   {(c.Light != null ? c.Light.name : "(destroyed)")}  <color={color}>{c.State}</color>{share}", small);
                }
            }

            EditorGUI.indentLevel--;
            EditorGUILayout.Space(2f);
        }

        private static string ColorOf(VisionVerdict verdict) => verdict switch
        {
            VisionVerdict.Seen => "#5fd068",
            VisionVerdict.Pending or VisionVerdict.NotScanned => "#f0a030",
            VisionVerdict.Blocked => "#ee6666",
            _ => "#a0a0a0",
        };

        // ---- Scene view: point labels of the expanded targets ---------------------------------------------------------------------------

        private void OnSceneGui(SceneView view)
        {
            if (!Application.isPlaying)
                return;

            foreach (KeyValuePair<VisionTarget, VisionExplanation> pair in _explanations)
            {
                if (pair.Key == null || !_expanded.Contains(pair.Key))
                    continue;

                foreach (VisionPointExplanation p in pair.Value.Points)
                    Handles.Label(p.Position + Vector3.up * 0.05f, $"{p.Index}: w{p.Weight:0.#} {p.Verdict}");
            }
        }
    }

    /// <summary>The clarity of every seen target as a label in the Scene view, for the viewers whose debug lines are on.</summary>
    [InitializeOnLoad]
    internal static class VisionDebugLabels
    {
        static VisionDebugLabels() => SceneView.duringSceneGui += OnSceneGui;

        private static void OnSceneGui(SceneView view)
        {
            if (!Application.isPlaying || !VisionDebugDraw.Active)
                return;

            IReadOnlyList<VisionViewer> viewers = VisionViewer.All;
            for (int i = 0; i < viewers.Count; i++)
            {
                VisionViewer viewer = viewers[i];
                if (viewer == null || (!VisionDebugDraw.Enabled && !viewer.DrawDebug))
                    continue;

                IReadOnlyList<VisibleTarget> visible = viewer.Visible;
                for (int v = 0; v < visible.Count; v++)
                {
                    VisibleTarget seen = visible[v];
                    if (seen.Target == null)
                        continue;

                    string objectLine = seen.Kind == VisionTargetKind.Object
                        ? $"object {(seen.Target.Category != null ? seen.Target.Category.name : "(no category)")}  threshold {seen.Target.NoticeThreshold:0.00}  {(viewer.HasNoticed(seen.Target) ? "noticed" : "not noticed")}\n"
                        : "";
                    Handles.Label(seen.Position + Vector3.up * 2.1f,
                        $"{seen.Target.name}  clarity {seen.Clarity:0.00}\n{objectLine}{seen.Cone}  parts {seen.Factors.Parts:0.00}  trans {seen.Factors.Transmission:0.00}  light {seen.Factors.Light:0.00}  stealth {seen.Factors.StealthZone:0.00}");
                }

                IReadOnlyList<SeenLight> seenLights = viewer.SeenLights;
                for (int l = 0; l < seenLights.Count; l++)
                {
                    SeenLight light = seenLights[l];
                    if (light.Light != null)
                        Handles.Label(light.Position + Vector3.up * 0.3f, $"{light.Light.name}  strength {light.Strength:0.00}{(light.InView ? "  seen" : "")}{(light.IsBeam ? "  beam" : "")}");
                }
            }
        }
    }
}
