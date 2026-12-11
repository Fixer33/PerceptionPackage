using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using UnityEditor;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Tools > Perception > Hearing Debugger. Pick a listener (follow the selection or use the dropdown) and, in Play Mode, see every recent
    /// noise with the verdict, the level at the ear, the threshold and the margin. Selecting a row draws its sound path in the Scene view with
    /// the loss of every wall, door and floor it crossed, and lists the whole breakdown. While the window is open the world records the
    /// explanations; closed, it costs nothing.
    /// </summary>
    internal sealed class HearingDebuggerWindow : EditorWindow
    {
        private const double RepaintInterval = 0.15;

        private bool _follow = true;
        private NoiseListener _picked;
        private int _selectedEvent;
        private Vector2 _listScroll;
        private Vector2 _detailScroll;
        private double _lastRepaint;
        private GUIStyle _rowStyle;
        private HearingExplanation _drawn;
        private readonly List<HearingExplanation> _ordered = new();

        [MenuItem("Tools/Perception/Hearing Debugger")]
        private static void Open()
        {
            var window = GetWindow<HearingDebuggerWindow>("Hearing Debugger");
            window.minSize = new Vector2(380f, 240f);
        }

        private void OnEnable()
        {
            HearingWorld.HistoryRequests++;
            SceneView.duringSceneGui += OnSceneGui;
            EditorApplication.update += OnUpdate;
            Selection.selectionChanged += Repaint;
        }

        private void OnDisable()
        {
            HearingWorld.HistoryRequests = Mathf.Max(0, HearingWorld.HistoryRequests - 1);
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
            if (_drawn != null)
                SceneView.RepaintAll();
        }

        private NoiseListener CurrentListener()
        {
            if (_follow && Selection.activeGameObject != null)
            {
                NoiseListener selected = Selection.activeGameObject.GetComponentInParent<NoiseListener>();
                if (selected != null)
                    return selected;
            }

            if (_picked != null)
                return _picked;
            return NoiseListener.All.Count > 0 ? NoiseListener.All[0] : null;
        }

        private void OnGUI()
        {
            _rowStyle ??= new GUIStyle(EditorStyles.miniButtonLeft) { alignment = TextAnchor.MiddleLeft, richText = true, fixedHeight = 20f };

            if (!Application.isPlaying)
            {
                EditorGUILayout.HelpBox("Enter Play Mode: the debugger lists what the listener you pick heard and did not hear.", MessageType.Info);
                _drawn = null;
                return;
            }

            HearingWorld world = HearingWorld.Instance;
            if (world == null || !world.IsReady)
            {
                EditorGUILayout.HelpBox("No HearingWorld with a baked grid is running.", MessageType.Info);
                _drawn = null;
                return;
            }

            DrawToolbar(world);
            NoiseListener listener = CurrentListener();
            if (listener == null)
            {
                EditorGUILayout.HelpBox("No listener: add a NoiseListener, or pick one.", MessageType.Info);
                _drawn = null;
                return;
            }

            DrawHeader(world, listener);
            IReadOnlyList<HearingExplanation> history = world.ExplainHistory(listener);
            _ordered.Clear();
            for (int i = history.Count - 1; i >= 0; i--)
                _ordered.Add(history[i]);

            _listScroll = EditorGUILayout.BeginScrollView(_listScroll, GUILayout.MinHeight(90f), GUILayout.MaxHeight(position.height * 0.5f));
            if (_ordered.Count == 0)
                EditorGUILayout.LabelField("No noise yet. (Recording starts when this window opens.)", EditorStyles.miniLabel);
            foreach (HearingExplanation x in _ordered)
                DrawRow(x);
            DrawDropped(world);
            EditorGUILayout.EndScrollView();

            HearingExplanation selected = _ordered.Find(x => x.EventId == _selectedEvent);
            if (selected == null && _ordered.Count > 0)
                selected = _ordered[0]; // nothing picked: the newest
            _drawn = selected;
            if (selected != null)
            {
                _detailScroll = EditorGUILayout.BeginScrollView(_detailScroll);
                EditorGUILayout.SelectableLabel(selected.ToString(), EditorStyles.textArea, GUILayout.ExpandHeight(true), GUILayout.MinHeight(110f));
                EditorGUILayout.EndScrollView();
            }
        }

        private void DrawToolbar(HearingWorld world)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            _follow = GUILayout.Toggle(_follow, new GUIContent("Follow selection", "Use the NoiseListener on the selected object"), EditorStyles.toolbarButton);

            var names = new List<string>();
            int index = 0;
            NoiseListener current = CurrentListener();
            for (int i = 0; i < NoiseListener.All.Count; i++)
            {
                names.Add(NoiseListener.All[i] != null ? NoiseListener.All[i].name : "(destroyed)");
                if (NoiseListener.All[i] == current)
                    index = i;
            }

            if (names.Count > 0)
            {
                int picked = EditorGUILayout.Popup(index, names.ToArray(), EditorStyles.toolbarPopup);
                if (picked != index && picked >= 0 && picked < NoiseListener.All.Count)
                {
                    _picked = NoiseListener.All[picked];
                    _follow = false;
                }
            }

            GUILayout.FlexibleSpace();
            if (GUILayout.Button("Clear", EditorStyles.toolbarButton))
            {
                world.ClearExplainHistory();
                _selectedEvent = 0;
            }

            EditorGUILayout.EndHorizontal();
        }

        private static void DrawHeader(HearingWorld world, NoiseListener listener)
        {
            string sleep = listener.State == SenseState.Awake ? "" : $" + {listener.EffectiveThresholdDb - listener.ThresholdDb:0.#} ({listener.State})";
            string ambient = world.AmbientDb > 0f ? $", ambient floor {world.AmbientDb - listener.MaskingMarginDb:0.#}" : "";
            EditorGUILayout.LabelField($"{listener.name}: threshold {listener.ThresholdDb:0.#}{sleep}{ambient}, margin {listener.MaskingMarginDb:0.#} dB", EditorStyles.miniBoldLabel);
        }

        private void DrawRow(HearingExplanation x)
        {
            string level = float.IsNegativeInfinity(x.LevelAtEarDb) ? "-" : x.LevelAtEarDb.ToString("0.0");
            string margin = x.Verdict is HearingVerdict.Heard or HearingVerdict.BelowThreshold or HearingVerdict.Masked
                ? $" ({x.MarginDb:+0.0;-0.0})" : "";
            string ended = x.EventEnded ? " <i>ended</i>" : "";
            string masked = x.Verdict == HearingVerdict.Masked && x.MaskedByEventId != 0 ? $" by {x.MaskedByName}" : "";
            string text = $"<color={ColorOf(x.Verdict)}><b>{x.Verdict}</b></color>{masked}  #{x.EventId} {x.EventName} {x.SourceDb:0} dB  " +
                          $"ear {level} / thr {x.EffectiveThresholdDb:0.0}{margin}  {x.StraightLineDistance:0.0} m{ended}";
            bool on = GUILayout.Toggle(x.EventId == _selectedEvent || (_selectedEvent == 0 && x == _ordered[0]), text, _rowStyle);
            if (on && x.EventId != _selectedEvent)
                _selectedEvent = x.EventId;
        }

        private static void DrawDropped(HearingWorld world)
        {
            IReadOnlyList<DroppedNoise> dropped = world.DroppedNoises;
            if (dropped.Count == 0)
                return;
            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField("Released but nobody could hear it (no event)", EditorStyles.miniBoldLabel);
            for (int i = dropped.Count - 1; i >= 0; i--)
            {
                DroppedNoise d = dropped[i];
                EditorGUILayout.LabelField($"t={d.Time:0.0}  {d.Name} {d.SourceDb:0} dB at ({d.Position.x:0.0}, {d.Position.y:0.0}, {d.Position.z:0.0})", EditorStyles.miniLabel);
            }
        }

        private static string ColorOf(HearingVerdict verdict) => verdict switch
        {
            HearingVerdict.Heard => "#5fd068",
            HearingVerdict.BelowThreshold or HearingVerdict.Masked => "#f0a030",
            HearingVerdict.NotArrivedYet or HearingVerdict.NotFilledYet or HearingVerdict.Ended => "#a0a0a0",
            _ => "#ee6666",
        };

        private static Color SceneColor(HearingVerdict verdict) => verdict switch
        {
            HearingVerdict.Heard => new Color(0.37f, 0.82f, 0.41f),
            HearingVerdict.BelowThreshold or HearingVerdict.Masked => new Color(0.94f, 0.63f, 0.19f),
            HearingVerdict.NotArrivedYet or HearingVerdict.NotFilledYet or HearingVerdict.Ended => new Color(0.65f, 0.65f, 0.65f),
            _ => new Color(0.93f, 0.4f, 0.4f),
        };

        // ---- Scene view ---------------------------------------------------------------------------------------------------------

        private void OnSceneGui(SceneView view)
        {
            HearingExplanation x = _drawn;
            if (x == null || !Application.isPlaying)
                return;

            Color color = SceneColor(x.Verdict);
            Handles.color = color;
            var style = new GUIStyle(EditorStyles.boldLabel) { normal = { textColor = color } };

            if (x.PathPoints.Count >= 2)
            {
                Handles.DrawAAPolyLine(5f, x.PathPoints.ToArray());
            }
            else
            {
                Handles.DrawDottedLine(x.SourcePosition, x.EarPosition, 4f);
            }

            float size = HandleUtility.GetHandleSize(x.SourcePosition) * 0.12f;
            Handles.SphereHandleCap(0, x.SourcePosition, Quaternion.identity, size, EventType.Repaint);
            Handles.Label(x.SourcePosition + Vector3.up * size * 2f, $"{x.EventName} {x.SourceDb:0} dB", style);

            foreach (PathFace face in x.Faces)
            {
                float faceSize = HandleUtility.GetHandleSize(face.Position) * 0.08f;
                Handles.DrawWireCube(face.Position, Vector3.one * faceSize * 2f);
                Handles.Label(face.Position + Vector3.up * faceSize * 2.5f, $"-{face.Db:0.#} dB", style);
            }

            float earSize = HandleUtility.GetHandleSize(x.EarPosition) * 0.12f;
            Handles.SphereHandleCap(0, x.EarPosition, Quaternion.identity, earSize, EventType.Repaint);
            string level = float.IsNegativeInfinity(x.LevelAtEarDb) ? "-" : x.LevelAtEarDb.ToString("0.0");
            Handles.Label(x.EarPosition + Vector3.up * earSize * 2f, $"{x.Verdict}: {level} dB vs {x.EffectiveThresholdDb:0.0}", style);
        }
    }
}
