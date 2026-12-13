using System.Collections.Generic;
using Fixer33.Perception.Awareness;
using UnityEditor;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Tools > Perception > Awareness Debugger. Pick a <see cref="PerceptionAwareness"/> (follow the selection or use the dropdown) and, in Play Mode, see
    /// every source it knows: the value as a bar with the stage thresholds, the stage name, the phase (rising, holding, draining), the panic meter, the hold left
    /// and the last stimulus (sense, kind, strength, salience, how long ago). Sources are sorted by value. The toolbar toggles the bar over the head and, for a
    /// <see cref="StimulusMemory"/> on the same object, its points. Reads copies of the model's entries: it changes nothing.
    /// </summary>
    internal sealed class AwarenessDebuggerWindow : EditorWindow
    {
        private const double RepaintInterval = 0.1;
        private const int MaxRows = 100;

        private bool _follow = true;
        private PerceptionAwareness _picked;
        private Vector2 _scroll;
        private double _lastRepaint;
        private readonly List<AwarenessEntry> _rows = new();
        private readonly List<MemoryPoint> _points = new();

        [MenuItem("Tools/Perception/Awareness Debugger")]
        private static void Open()
        {
            var window = GetWindow<AwarenessDebuggerWindow>("Awareness Debugger");
            window.minSize = new Vector2(460f, 220f);
        }

        private void OnEnable()
        {
            EditorApplication.update += OnUpdate;
            Selection.selectionChanged += Repaint;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnUpdate;
            Selection.selectionChanged -= Repaint;
        }

        private void OnUpdate()
        {
            if (!Application.isPlaying || EditorApplication.timeSinceStartup - _lastRepaint < RepaintInterval)
                return;
            _lastRepaint = EditorApplication.timeSinceStartup;
            Repaint();
        }

        private PerceptionAwareness Current()
        {
            if (_follow && Selection.activeGameObject != null)
            {
                PerceptionAwareness selected = Selection.activeGameObject.GetComponentInParent<PerceptionAwareness>();
                if (selected != null)
                    return selected;
            }

            if (_picked != null)
                return _picked;
            return PerceptionAwareness.All.Count > 0 ? PerceptionAwareness.All[0] : null;
        }

        private void OnGUI()
        {
            if (!Application.isPlaying)
            {
                EditorGUILayout.HelpBox("Enter Play Mode: the debugger lists what the awareness you pick knows about each source.", MessageType.Info);
                return;
            }

            PerceptionAwareness awareness = Current();
            DrawToolbar(awareness);
            if (awareness == null)
            {
                EditorGUILayout.HelpBox("No PerceptionAwareness is enabled: add one to an AI next to its Vision Viewer / Noise Listener.", MessageType.Info);
                return;
            }

            IAwarenessModel model = awareness.Model;
            if (model == null)
            {
                EditorGUILayout.HelpBox("This awareness has no model.", MessageType.Info);
                return;
            }

            _rows.Clear();
            _rows.AddRange(model.Entries);
            _rows.Sort((a, b) => b.Value.CompareTo(a.Value));
            EditorGUILayout.LabelField($"{awareness.name}: {model.GetType().Name}, {_rows.Count} source(s), highest {model.Highest:0.00} (stage {model.StageName(model.HighestStage)})",
                EditorStyles.miniBoldLabel);

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            var small = new GUIStyle(EditorStyles.miniLabel) { richText = true };
            float now = awareness.Now;
            for (int i = 0; i < _rows.Count && i < MaxRows; i++)
                DrawRow(model, _rows[i], now, small);
            if (_rows.Count == 0)
                EditorGUILayout.LabelField("Nothing noticed.", EditorStyles.miniLabel);
            DrawMemory(awareness, small);
            EditorGUILayout.EndScrollView();
        }

        private static void DrawRow(IAwarenessModel model, in AwarenessEntry entry, float now, GUIStyle small)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            string name = entry.Source != null ? entry.Source.name : "(destroyed)";
            string stage = model.StageName(entry.Stage);
            EditorGUILayout.LabelField($"<b>{name}</b>   {stage}   <color={PhaseColor(entry.Phase)}>{entry.Phase}</color>" +
                                       (entry.Phase == AwarenessPhase.Holding ? $" ({entry.HoldRemaining:0.0} s)" : ""), small);

            Rect bar = EditorGUILayout.GetControlRect(false, 14f);
            DrawBar(bar, entry.Value, model.StageThresholds, new Color(0.3f, 0.75f, 0.35f));
            if (entry.Panic > 0f)
            {
                Rect panic = EditorGUILayout.GetControlRect(false, 8f);
                DrawBar(panic, entry.Panic, null, new Color(0.8f, 0.25f, 0.95f));
            }

            string last = entry.LastKind == StimulusKind.Unspecified && entry.LastStimulusTime <= 0f
                ? "set by the game"
                : $"{entry.LastKind} ({entry.LastSense}), strength {entry.LastStrength:0.00}{(entry.LastSense == StimulusSense.Hearing ? " dB, salience " + entry.LastSalience.ToString("0.00") : "")}, " +
                  $"{Mathf.Max(0f, now - entry.LastStimulusTime):0.0} s ago, at {entry.Position.x:0.0}, {entry.Position.y:0.0}, {entry.Position.z:0.0}";
            EditorGUILayout.LabelField($"value {entry.Value:0.00}{(entry.Panic > 0f ? $"   panic {entry.Panic:0.00}" : "")}   last: {last}", small);
            EditorGUILayout.EndVertical();
        }

        private static void DrawBar(Rect rect, float value, IReadOnlyList<float> thresholds, Color color)
        {
            EditorGUI.DrawRect(rect, new Color(0.12f, 0.12f, 0.12f, 1f));
            var fill = new Rect(rect.x, rect.y, rect.width * Mathf.Clamp01(value), rect.height);
            EditorGUI.DrawRect(fill, color);
            if (thresholds == null)
                return;
            for (int i = 0; i < thresholds.Count; i++)
            {
                float x = rect.x + rect.width * Mathf.Clamp01(thresholds[i]);
                EditorGUI.DrawRect(new Rect(Mathf.Min(x, rect.xMax - 1f), rect.y, 1f, rect.height), Color.white);
            }
        }

        private static string PhaseColor(AwarenessPhase phase) => phase switch
        {
            AwarenessPhase.Rising => "#ee6666",
            AwarenessPhase.Holding => "#f0a030",
            AwarenessPhase.Draining => "#5fd068",
            _ => "#a0a0a0",
        };

        private void DrawMemory(PerceptionAwareness awareness, GUIStyle small)
        {
            if (!awareness.TryGetComponent(out StimulusMemory memory))
                return;
            memory.GetAll(_points);
            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField($"Memory: {_points.Count} point(s)", EditorStyles.miniBoldLabel);
            float now = memory.Now;
            for (int i = _points.Count - 1; i >= 0 && _points.Count - i <= 20; i--)
            {
                MemoryPoint p = _points[i];
                EditorGUILayout.LabelField($"{(p.Source != null ? p.Source.name : "(destroyed)")}  {p.Sense}  intensity {p.CurrentIntensity(now):0.00} of {p.Intensity:0.00}  " +
                                           $"{p.Age(now):0.0} s old  at {p.Position.x:0.0}, {p.Position.y:0.0}, {p.Position.z:0.0}", small);
            }
        }

        private void DrawToolbar(PerceptionAwareness awareness)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            _follow = GUILayout.Toggle(_follow, new GUIContent("Follow selection", "Use the PerceptionAwareness on the selected object"), EditorStyles.toolbarButton);

            IReadOnlyList<PerceptionAwareness> all = PerceptionAwareness.All;
            if (all.Count > 0)
            {
                var names = new string[all.Count];
                int index = 0;
                for (int i = 0; i < all.Count; i++)
                {
                    names[i] = all[i] != null ? all[i].name : "(destroyed)";
                    if (all[i] == awareness)
                        index = i;
                }

                int picked = EditorGUILayout.Popup(index, names, EditorStyles.toolbarPopup);
                if (picked != index && all[picked] != null)
                {
                    _picked = all[picked];
                    _follow = false;
                }
            }

            GUILayout.FlexibleSpace();
            if (awareness != null)
                awareness.DrawDebug = GUILayout.Toggle(awareness.DrawDebug, new GUIContent("Bar over head", "Draw the highest meter above this AI in the Scene view"), EditorStyles.toolbarButton);
            EditorGUILayout.EndHorizontal();
        }
    }
}
