using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// Debug lines of vision while playing (design 7.0): for every viewer with <see cref="VisionViewer.DrawDebug"/> on, or for all of them
    /// with <see cref="Enabled"/>: the main and peripheral cones (outline with the vertical limits) and a line from the eye to each test point
    /// of every target in its latest scan, green = seen, yellow = seen through see-through blockers (hop points marked), red = blocked (to the
    /// hit point of the blocker), grey = not tested. Drawn with <c>Debug.DrawLine</c> (Scene view, and Game view with its gizmos on) and,
    /// with <see cref="DrawInGameView"/>, with GL lines in the Game cameras (builds, no gizmos needed). The world calls it once per frame
    /// after its tick; with everything off that is one static check. Not a gameplay feature: it casts extra rays to find the hit points.
    /// </summary>
    public static class VisionDebugDraw
    {
        public static readonly Color SeenColor = new(0.2f, 1f, 0.3f, 1f);
        public static readonly Color ThroughColor = new(1f, 0.9f, 0.1f, 1f);
        public static readonly Color BlockedColor = new(1f, 0.25f, 0.2f, 1f);
        public static readonly Color NotTestedColor = new(0.6f, 0.6f, 0.6f, 0.5f);
        public static readonly Color LightLitColor = new(1f, 0.55f, 0.1f, 1f);
        public static readonly Color LightShadowedColor = new(0.3f, 0.3f, 0.33f, 1f);

        /// <summary>The ray from a viewer's eye to a light it sees or is lit by (design 8, seeing light): cyan, ending at the blocker when the way is blocked.</summary>
        public static readonly Color SeenLightColor = new(0.1f, 0.9f, 1f, 1f);
        public static readonly Color MainConeColor = new(1f, 0.85f, 0.2f, 0.9f);
        public static readonly Color PeripheralConeColor = new(1f, 0.5f, 0.1f, 0.7f);

        /// <summary>Stealth zones: bright green for a weak hiding place (factor near 1), deep green-blue for a strong one (near 0).</summary>
        public static Color ZoneColor(float factor) => Color.Lerp(new Color(0.1f, 0.55f, 0.6f, 0.9f), new Color(0.6f, 1f, 0.3f, 0.9f), Mathf.Clamp01(factor));

        private const int RingSegments = 32;
        private const float HopMarker = 0.06f;

        private struct Line
        {
            public Vector3 A;
            public Vector3 B;
            public Color Color;
        }

        private static readonly List<Line> Lines = new();
        private static readonly List<VisionTargetLos> LosScratch = new();
        private static readonly List<Vector3> PathScratch = new();
        private static readonly List<PerceptionLight> SightScratch = new();
        private static bool _enabled;
        private static bool _lightRays;
        private static int _frameStamp;
        private static bool _gameView;
        private static bool _hooked;
        private static Material _material;
        private static bool _materialFailed;

        /// <summary>Draw every viewer (the global toggle), not just those with <see cref="VisionViewer.DrawDebug"/>.</summary>
        public static bool Enabled
        {
            get => _enabled;
            set => _enabled = value;
        }

        /// <summary>Also draw the lines with GL in the Game cameras (works in builds and without the gizmos button; a URP or built-in pipeline).</summary>
        public static bool DrawInGameView
        {
            get => _gameView;
            set => _gameView = value;
        }

        /// <summary>
        /// Also draw the shadow rays of light: from the sampled points of every target a drawn viewer sees to each light that reaches it,
        /// orange = lit (through see-through blockers too), dark grey = shadowed (ends at the blocker). Casts the light rays again with
        /// Physics.Raycast: a debug tool, not free.
        /// </summary>
        public static bool DrawLightRays
        {
            get => _lightRays;
            set => _lightRays = value;
        }

        /// <summary>Something is to be drawn: the global toggle or at least one viewer's.</summary>
        public static bool Active => _enabled || VisionViewer.DebugViewerCount > 0;

        /// <summary>Lines recorded in the last frame (for tests and tools).</summary>
        public static int LineCount => Lines.Count;

        /// <summary>How many recorded lines have exactly this colour (tests).</summary>
        internal static int CountLines(Color color)
        {
            int count = 0;
            for (int i = 0; i < Lines.Count; i++)
            {
                if (Lines[i].Color == color)
                    count++;
            }

            return count;
        }

        /// <summary>The nearest and farthest line ends of this colour from <paramref name="center"/> (tests); false when there is none.</summary>
        internal static bool DistanceRange(Color color, Vector3 center, out float min, out float max)
        {
            min = float.MaxValue;
            max = 0f;
            for (int i = 0; i < Lines.Count; i++)
            {
                if (Lines[i].Color != color)
                    continue;
                float a = Vector3.Distance(Lines[i].A, center);
                float b = Vector3.Distance(Lines[i].B, center);
                min = Mathf.Min(min, Mathf.Min(a, b));
                max = Mathf.Max(max, Mathf.Max(a, b));
            }

            return max > 0f;
        }

        /// <summary>Once per frame, from the world (after its tick). Nothing but a check when off.</summary>
        internal static void Frame(VisionWorld world)
        {
            if (!Active)
            {
                if (Lines.Count > 0)
                    Lines.Clear();
                SetHooked(false);
                return;
            }

            Lines.Clear();
            _frameStamp++;
            IReadOnlyList<VisionViewer> viewers = VisionViewer.All;
            for (int i = 0; i < viewers.Count; i++)
            {
                VisionViewer viewer = viewers[i];
                if (viewer == null || viewer.Profile == null || (!_enabled && !viewer.DrawDebug))
                    continue;
                DrawViewer(world, viewer);
            }

            DrawZones();
            SetHooked(_gameView);
            for (int i = 0; i < Lines.Count; i++)
                Debug.DrawLine(Lines[i].A, Lines[i].B, Lines[i].Color);
        }

        private static void Add(Vector3 a, Vector3 b, Color color) => Lines.Add(new Line { A = a, B = b, Color = color });

        private static void DrawViewer(VisionWorld world, VisionViewer viewer)
        {
            VisionConeProfile profile = viewer.Profile;
            Vector3 eye = viewer.EyePosition;
            Quaternion rotation = viewer.EyeRotation;
            DrawCone(eye, rotation, profile.MainHalfAngle, profile.MainRadius, profile.UpAngle, profile.DownAngle, MainConeColor);
            DrawCone(eye, rotation, profile.PeripheralHalfAngle, profile.PeripheralRadius, profile.UpAngle, profile.DownAngle, PeripheralConeColor);

            int mask = profile.BlockingLayers.value | profile.TargetLayers.value;
            viewer.GetLosResults(LosScratch);
            for (int l = 0; l < LosScratch.Count; l++)
            {
                VisionTargetLos los = LosScratch[l];
                VisionTarget target = los.Target;
                if (target == null)
                    continue;

                if (_lightRays && target.LightDebugStamp != _frameStamp && los.VisibleMask != 0u)
                {
                    target.LightDebugStamp = _frameStamp;
                    DrawLight(world, target, los.VisibleMask);
                }

                int points = los.PointCount;
                for (int p = 0; p < points; p++)
                {
                    if (!target.TryGetPoint(p, out Vector3 position, out _))
                        continue;

                    VisionPointResult result = los.GetPoint(p);
                    if (!result.Tested)
                    {
                        Add(eye, position, NotTestedColor);
                        continue;
                    }

                    PathScratch.Clear();
                    world.TracePoint(eye, position, mask, target, viewer.Self, PathScratch, out _, out _, out _);
                    Color last = !result.Visible ? BlockedColor : result.Transmission < 0.999f ? ThroughColor : SeenColor;
                    for (int s = 0; s < PathScratch.Count - 1; s++)
                    {
                        bool final = s == PathScratch.Count - 2;
                        Add(PathScratch[s], PathScratch[s + 1], final ? last : ThroughColor);
                        if (s > 0)
                            DrawCross(PathScratch[s], HopMarker, ThroughColor);
                    }
                }
            }

            DrawSeenLights(world, viewer, eye, mask);
        }

        /// <summary>The ray from the eye to every light the viewer has scanned (a lamp in a cone, a beam on the eye): cyan, to the blocker's hit point when blocked.</summary>
        private static void DrawSeenLights(VisionWorld world, VisionViewer viewer, Vector3 eye, int mask)
        {
            viewer.CopySightLights(SightScratch);
            for (int i = 0; i < SightScratch.Count; i++)
            {
                PerceptionLight light = SightScratch[i];
                PathScratch.Clear();
                world.TracePoint(eye, VisionWorld.SeenLightRayEnd(eye, light.Position), mask, light.Carrier, viewer.Self, PathScratch, out _, out _, out _);
                for (int s = 0; s < PathScratch.Count - 1; s++)
                {
                    Add(PathScratch[s], PathScratch[s + 1], SeenLightColor);
                    if (s > 0)
                        DrawCross(PathScratch[s], HopMarker, SeenLightColor);
                }
            }
        }

        /// <summary>The shadow rays of the light step for a target: one line from each sampled point toward each light that may reach it.</summary>
        private static void DrawLight(VisionWorld world, VisionTarget target, uint visibleMask)
        {
            VisionLightPlan plan = world.MeasureLightNow(target, visibleMask, false);
            if (plan == null)
                return;

            for (int r = 0; r < plan.RayCount; r++)
            {
                VisionLightRayInfo ray = plan.GetRay(r);
                Add(ray.From, ray.To, ray.Lit ? LightLitColor : LightShadowedColor);
            }

            VisionWorld.ReleaseSyncPlan(plan);
        }

        /// <summary>Every stealth zone as a wire box or three wire rings (a sphere), tinted by its factor (<see cref="ZoneColor"/>).</summary>
        private static void DrawZones()
        {
            IReadOnlyList<StealthZone> zones = StealthZone.All;
            for (int z = 0; z < zones.Count; z++)
            {
                StealthZone zone = zones[z];
                if (zone == null)
                    continue;

                zone.RefreshIfChanged();
                Color color = ZoneColor(zone.Factor);
                Matrix4x4 matrix = zone.LocalToWorld;
                if (zone.Shape == StealthZoneShape.Box)
                {
                    Vector3 half = zone.Size * 0.5f;
                    for (int i = 0; i < 8; i++)
                    {
                        for (int axis = 0; axis < 3; axis++)
                        {
                            int bit = 1 << axis;
                            if ((i & bit) != 0)
                                continue; // each edge once, from its low corner
                            Add(matrix.MultiplyPoint3x4(zone.Center + BoxCorner(i, half)), matrix.MultiplyPoint3x4(zone.Center + BoxCorner(i | bit, half)), color);
                        }
                    }
                }
                else
                {
                    // The sphere as Contains tests it: a true sphere scaled by the largest scale axis (not the ellipsoid the matrix would make).
                    Vector3 scale = zone.transform.lossyScale;
                    float radius = zone.Radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
                    Vector3 center = matrix.MultiplyPoint3x4(zone.Center);
                    Quaternion rotation = zone.transform.rotation;
                    for (int axis = 0; axis < 3; axis++)
                    {
                        Vector3 previous = default;
                        for (int s = 0; s <= RingSegments; s++)
                        {
                            float phi = s / (float)RingSegments * Mathf.PI * 2f;
                            float c = Mathf.Cos(phi) * radius;
                            float sn = Mathf.Sin(phi) * radius;
                            Vector3 local = axis == 0 ? new Vector3(0f, c, sn) : axis == 1 ? new Vector3(c, 0f, sn) : new Vector3(c, sn, 0f);
                            Vector3 point = center + rotation * local;
                            if (s > 0)
                                Add(previous, point, color);
                            previous = point;
                        }
                    }
                }
            }
        }

        private static Vector3 BoxCorner(int index, Vector3 half) =>
            new((index & 1) == 0 ? -half.x : half.x, (index & 2) == 0 ? -half.y : half.y, (index & 4) == 0 ? -half.z : half.z);

        private static void DrawCross(Vector3 center, float size, Color color)
        {
            Add(center - Vector3.right * size, center + Vector3.right * size, color);
            Add(center - Vector3.up * size, center + Vector3.up * size, color);
            Add(center - Vector3.forward * size, center + Vector3.forward * size, color);
        }

        /// <summary>
        /// The outline of one cone with its vertical limits: the ring at the radius (clipped to the up and down limits, so a cone with a low
        /// ceiling shows its flat top) and four lines from the eye to it.
        /// </summary>
        private static void DrawCone(Vector3 eye, Quaternion rotation, float halfAngle, float radius, float upAngle, float downAngle, Color color)
        {
            float theta = Mathf.Min(halfAngle, 179.5f) * Mathf.Deg2Rad;
            float cosTheta = Mathf.Cos(theta);
            float sinTheta = Mathf.Sin(theta);
            float limitUp = upAngle >= 90f ? 2f : Mathf.Sin(upAngle * Mathf.Deg2Rad);
            float limitDown = downAngle >= 90f ? 2f : Mathf.Sin(downAngle * Mathf.Deg2Rad);

            Vector3 first = default;
            Vector3 previous = default;
            for (int i = 0; i <= RingSegments; i++)
            {
                float phi = i / (float)RingSegments * Mathf.PI * 2f;
                var local = new Vector3(sinTheta * Mathf.Cos(phi), sinTheta * Mathf.Sin(phi), cosTheta);
                if (local.y > limitUp || local.y < -limitDown)
                {
                    float y = local.y > 0f ? limitUp : -limitDown;
                    float xMax = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y - cosTheta * cosTheta));
                    float x = Mathf.Clamp(local.x, -xMax, xMax);
                    float z = Mathf.Sqrt(Mathf.Max(0f, 1f - x * x - y * y)) * (cosTheta >= 0f ? 1f : -1f);
                    local = new Vector3(x, y, z);
                }

                Vector3 world = eye + rotation * (local * radius);
                if (i == 0)
                    first = world;
                else
                    Add(previous, world, color);
                previous = world;

                if (i < RingSegments && i % (RingSegments / 4) == 0)
                    Add(eye, world, color);
            }

            if (RingSegments > 0)
                Add(previous, first, color);
        }

        // ---- Game view (GL) ------------------------------------------------------------------------------------------------------------

        private static void SetHooked(bool hooked)
        {
            if (hooked == _hooked)
                return;

            _hooked = hooked;
            if (hooked)
            {
                RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
                Camera.onPostRender += OnPostRender;
            }
            else
            {
                RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
                Camera.onPostRender -= OnPostRender;
            }
        }

        private static void OnEndCameraRendering(ScriptableRenderContext context, Camera camera) => RenderLines(camera);

        private static void OnPostRender(Camera camera) => RenderLines(camera);

        private static void RenderLines(Camera camera)
        {
            if (Lines.Count == 0 || camera == null || camera.cameraType != CameraType.Game)
                return;

            if (_material == null)
            {
                if (_materialFailed)
                    return;

                Shader shader = Shader.Find("Hidden/Internal-Colored");
                if (shader == null)
                {
                    _materialFailed = true;
                    Debug.LogWarning("[Perception] Vision debug lines in the Game view need the Hidden/Internal-Colored shader (not in this build).");
                    return;
                }

                _material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                _material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                _material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                _material.SetInt("_Cull", (int)CullMode.Off);
                _material.SetInt("_ZWrite", 0);
                _material.SetInt("_ZTest", (int)CompareFunction.Always);
            }

            _material.SetPass(0);
            GL.PushMatrix();
            GL.LoadProjectionMatrix(camera.projectionMatrix);
            GL.modelview = camera.worldToCameraMatrix;
            GL.Begin(GL.LINES);
            for (int i = 0; i < Lines.Count; i++)
            {
                GL.Color(Lines[i].Color);
                GL.Vertex(Lines[i].A);
                GL.Vertex(Lines[i].B);
            }

            GL.End();
            GL.PopMatrix();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            SetHooked(false);
            _enabled = false;
            _gameView = false;
            _lightRays = false;
            Lines.Clear();
            LosScratch.Clear();
            PathScratch.Clear();
            SightScratch.Clear();
            _materialFailed = false;
        }
    }
}
