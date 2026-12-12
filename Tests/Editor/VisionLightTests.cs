using System.Collections.Generic;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Light as a clarity factor (design 8): lamps, shadows, the sun, glass, ambient, night vision, the close-range rule, the shared cache,
    /// the ray budget and the allocation-free steady state. Rooms come from <see cref="VisionTestRoom"/> (viewer at the origin looking +Z,
    /// eye 1.6 m, default cones, full clarity to 2 m). The world is dark (ambient 0) unless a test says otherwise; light is measured a scan
    /// behind, so <see cref="Settle"/> ticks a few times with the clock moving past the refresh interval.
    /// </summary>
    public class VisionLightTests
    {
        private VisionWorld _world;
        private VisionConeProfile _profile;
        private readonly List<VisionTestRoom> _rooms = new();
        private readonly List<Object> _owned = new();

        [SetUp]
        public void SetUp()
        {
            _world = new GameObject("Vision World (test)").AddComponent<VisionWorld>();
            _world.Mode = VisionWorld.ScanMode.Immediate;
            _world.MakeCurrent();
            _world.SetManualTime(0f);
            _world.AmbientLevel = 0f;
            _profile = Own(VisionConeProfile.Create());
            VisionDebugDraw.Enabled = false;
            VisionDebugDraw.DrawLightRays = false;
            VisionDebugDraw.DrawInGameView = false;
        }

        [TearDown]
        public void TearDown()
        {
            VisionDebugDraw.Enabled = false;
            VisionDebugDraw.DrawLightRays = false;
            foreach (VisionTestRoom room in _rooms)
                room.Dispose();
            _rooms.Clear();
            _world.ReleaseBuffers();
            Object.DestroyImmediate(_world.gameObject);
            foreach (Object owned in _owned)
            {
                if (owned != null)
                    Object.DestroyImmediate(owned);
            }

            _owned.Clear();
            Physics.SyncTransforms();
        }

        private T Own<T>(T obj) where T : Object
        {
            _owned.Add(obj);
            return obj;
        }

        private VisionTestRoom NewRoom(float x = 0f)
        {
            VisionTestRoom room = VisionTestRoom.Build(new Vector3(x, 0f, 0f));
            _rooms.Add(room);
            return room;
        }

        /// <summary>Registers every room and ticks <paramref name="ticks"/> times, the clock moving 0.2 s each (past the light refresh interval).</summary>
        private void Settle(int ticks = 3)
        {
            foreach (VisionTestRoom room in _rooms)
                room.Register();
            for (int i = 0; i < ticks; i++)
            {
                _world.AdvanceManualTime(0.2f);
                _world.Tick();
                _world.Collect();
            }
        }

        private static VisibleTarget SeenBy(VisionViewer viewer, VisionTarget target)
        {
            viewer.TryGetVisible(target, out VisibleTarget seen);
            return seen;
        }

        private static readonly Vector3 UnderLamp = new(0f, 2.5f, 5f);

        // ---- lit and dark ----------------------------------------------------------------------------------------------------------------

        [Test]
        public void LitRoom_VersusDarkRoom_ClarityIsTheDarkFactorOfTheLit()
        {
            VisionTestRoom lit = NewRoom();
            VisionViewer litViewer = lit.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget litTarget = lit.AddHumanoid(new Vector3(0f, 0f, 5f));
            lit.AddLamp(UnderLamp);
            VisionTestRoom dark = NewRoom(500f);
            VisionViewer darkViewer = dark.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget darkTarget = dark.AddHumanoid(new Vector3(0f, 0f, 5f));

            Settle();

            VisibleTarget a = SeenBy(litViewer, litTarget);
            VisibleTarget b = SeenBy(darkViewer, darkTarget);
            Assert.That(a.Visible && b.Visible, Is.True);
            Assert.That(a.Factors.Light, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(b.Factors.Light, Is.EqualTo(_world.DarkFactor).Within(1e-4f), "3 m is past the close-range rule");
            Assert.That(a.Clarity, Is.GreaterThan(0.8f), "5 m: the distance factor 0.87, nothing else");
            Assert.That(b.Clarity / a.Clarity, Is.EqualTo(0.15f).Within(0.01f));
            Assert.That(a.Illuminance, Is.GreaterThan(_world.FullLightLevel));
            Assert.That(b.Illuminance, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(_world.TryGetLight(litTarget, out float lux) && lux > 0.5f, Is.True);
        }

        [Test]
        public void DefaultWorld_IsFullyLit_LightIsNotSampled()
        {
            _world.AmbientLevel = 1f;
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 5f));
            room.AddLamp(UnderLamp);

            Settle();

            VisibleTarget seen = SeenBy(viewer, target);
            Assert.That(_world.LightActive, Is.False);
            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Factors.Light, Is.EqualTo(1f));
            Assert.That(seen.Illuminance, Is.EqualTo(-1f), "not sampled");
            Assert.That(_world.TryGetLight(target, out _), Is.False);
            Assert.That(_world.LightPlansCommitted, Is.EqualTo(0));
        }

        [Test]
        public void NoSampler_MeansFullyLit()
        {
            _world.LightSampler = null;
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 5f));

            Settle();

            Assert.That(SeenBy(viewer, target).Factors.Light, Is.EqualTo(1f));
        }

        [Test]
        public void Ambient_IsAFloor_AndNightVisionScalesIt()
        {
            _world.AmbientLevel = 0.2f; // 0.2 / 0.5 = 0.4 of the way: 0.15 + 0.85 * 0.4
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 6f));

            Settle();
            VisibleTarget seen = SeenBy(viewer, target);

            Assert.That(seen.Illuminance, Is.EqualTo(0.2f).Within(1e-4f));
            Assert.That(seen.Factors.Light, Is.EqualTo(0.15f + 0.85f * 0.4f).Within(1e-3f));

            _profile.LightSensitivity = 2f; // night vision: 0.4 / 0.5 = 0.8
            Settle();
            Assert.That(SeenBy(viewer, target).Factors.Light, Is.EqualTo(0.15f + 0.85f * 0.8f).Within(1e-3f));
        }

        [Test]
        public void AmbientFloor_IsNotAddedToTheLights()
        {
            _world.AmbientLevel = 0.1f;
            VisionTestRoom room = NewRoom();
            room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 5f));
            PerceptionLight lamp = room.AddLamp(UnderLamp, intensity: 0.3f);
            lamp.Range = 8f;

            Settle();

            Assert.That(_world.TryGetLight(target, out float lux), Is.True);
            Assert.That(lux, Is.InRange(0.2f, 0.3f), "about the lamp's 0.3 (falloff), not 0.4");
        }

        // ---- the close-range rule --------------------------------------------------------------------------------------------------------

        [Test]
        public void DarkButOneMetreAway_IsStillNoticeablyVisible()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget near = room.AddHumanoid(new Vector3(0f, 0f, 1f), "Near");
            VisionTarget mid = room.AddHumanoid(new Vector3(1.5f, 0f, 3f), "Mid");
            VisionTarget far = room.AddHumanoid(new Vector3(-3f, 0f, 6f), "Far");

            Settle();

            VisibleTarget a = SeenBy(viewer, near);
            VisibleTarget b = SeenBy(viewer, mid);
            VisibleTarget c = SeenBy(viewer, far);
            Assert.That(a.Visible && b.Visible && c.Visible, Is.True);
            Assert.That(a.Factors.Light, Is.EqualTo(0.575f).Within(0.005f), "half of the way from 0.15 to 1");
            Assert.That(a.Clarity, Is.GreaterThan(0.5f));
            Assert.That(b.Factors.Light, Is.InRange(0.22f, 0.45f), "the blend is fading out between 2 m and 4 m");
            Assert.That(c.Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
            Assert.That(DefaultClarityModel.CloseRangeLight(0.15f, 2f, 2f), Is.EqualTo(0.575f).Within(1e-4f));
            Assert.That(DefaultClarityModel.CloseRangeLight(0.15f, 4f, 2f), Is.EqualTo(0.15f).Within(1e-4f));
            Assert.That(DefaultClarityModel.CloseRangeLight(1f, 1f, 2f), Is.EqualTo(1f));
        }

        // ---- logical state ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void LampSwitchedOffLogically_WhileUnityLightStaysEnabled_IsDark()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 5f));
            PerceptionLight lamp = room.AddLamp(UnderLamp);
            Light unityLight = lamp.gameObject.AddComponent<Light>();
            unityLight.enabled = true;

            Settle();
            Assert.That(SeenBy(viewer, target).Factors.Light, Is.EqualTo(1f).Within(1e-4f));

            lamp.IsOn = false;
            Settle();

            Assert.That(unityLight.enabled, Is.True, "the rendering light was never touched");
            Assert.That(SeenBy(viewer, target).Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
        }

        [Test]
        public void UnityLightDisabled_ButLampIsOn_IsLit()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 5f));
            PerceptionLight lamp = room.AddLamp(UnderLamp);
            Light unityLight = lamp.gameObject.AddComponent<Light>();
            unityLight.enabled = false; // what a light culler does

            Settle();

            Assert.That(lamp.IsOn, Is.True);
            Assert.That(SeenBy(viewer, target).Factors.Light, Is.EqualTo(1f).Within(1e-4f));
        }

        [Test]
        public void CopyFromUnityLight_TakesTheSettings_NotTheEnabledState()
        {
            var go = Own(new GameObject("Copy Lamp"));
            var unityLight = go.AddComponent<Light>();
            unityLight.type = LightType.Spot;
            unityLight.range = 12f;
            unityLight.spotAngle = 50f;
            unityLight.innerSpotAngle = 25f;
            unityLight.intensity = 2.5f;
            unityLight.enabled = false;
            var lamp = go.AddComponent<PerceptionLight>();

            Assert.That(lamp.CopyFromUnityLight(), Is.True);

            Assert.That(lamp.Type, Is.EqualTo(PerceptionLightType.Spot));
            Assert.That(lamp.Range, Is.EqualTo(12f));
            Assert.That(lamp.SpotAngle, Is.EqualTo(50f));
            Assert.That(lamp.SpotSoftness, Is.EqualTo(0.5f).Within(0.01f));
            Assert.That(lamp.Intensity, Is.EqualTo(2.5f));
            Assert.That(lamp.IsOn, Is.True, "the enabled state is not copied");
            Assert.That(Own(new GameObject("No Light")).AddComponent<PerceptionLight>().CopyFromUnityLight(), Is.False);
        }

        // ---- the lights ------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Lights_FalloffSpotConeAndColour()
        {
            NewRoom();
            PerceptionLight point = _rooms[0].AddLamp(new Vector3(0f, 3f, 0f), range: 10f, intensity: 2f);
            Assert.That(point.IlluminanceAt(point.Position), Is.EqualTo(2f).Within(1e-4f));
            Assert.That(point.IlluminanceAt(point.Position + Vector3.right * 5f), Is.EqualTo(2f * 0.5625f).Within(1e-3f), "(1 - 0.25)^2");
            Assert.That(point.IlluminanceAt(point.Position + Vector3.right * 10f), Is.EqualTo(0f));
            Assert.That(point.IlluminanceAt(point.Position + Vector3.right * 20f), Is.EqualTo(0f));

            point.UseColour = true;
            point.Color = new Color(0.5f, 0.5f, 0.5f);
            Assert.That(point.IlluminanceAt(point.Position), Is.EqualTo(1f).Within(1e-3f), "a dim colour counts less");

            PerceptionLight sun = _rooms[0].AddLamp(Vector3.zero, PerceptionLightType.Directional, intensity: 0.8f);
            Assert.That(sun.IlluminanceAt(new Vector3(100f, -50f, 3f)), Is.EqualTo(0.8f));
        }

        [Test]
        public void Spot_ConeEdge_IsSoft_AndTargetsOutsideAreDark()
        {
            VisionTestRoom room = NewRoom();
            PerceptionLight spot = room.AddLamp(new Vector3(0f, 3f, 6f), PerceptionLightType.Spot, 10f, 1f);
            spot.SpotAngle = 40f; // 20 degrees to the edge
            spot.SpotSoftness = 0.5f; // full inside 10 degrees
            Vector3 origin = spot.Position;
            Vector3 OnFloor(float degrees) => origin + Quaternion.AngleAxis(degrees, Vector3.forward) * Vector3.down * 3f;

            float axis = spot.IlluminanceAt(OnFloor(0f));
            float inner = spot.IlluminanceAt(OnFloor(9f));
            float mid = spot.IlluminanceAt(OnFloor(15f));
            float outside = spot.IlluminanceAt(OnFloor(25f));
            Assert.That(inner, Is.GreaterThan(mid), "the edge fades");
            Assert.That(mid, Is.GreaterThan(0.1f * axis));
            Assert.That(outside, Is.EqualTo(0f));
            Assert.That(axis, Is.GreaterThan(0.5f));

            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget inCone = room.AddHumanoid(new Vector3(0f, 0f, 6f), "In");
            VisionTarget outOfCone = room.AddHumanoid(new Vector3(3f, 0f, 6f), "Out");

            Settle();

            Assert.That(SeenBy(viewer, inCone).Factors.Light, Is.EqualTo(1f).Within(1e-3f));
            Assert.That(SeenBy(viewer, outOfCone).Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
        }

        // ---- shadows ---------------------------------------------------------------------------------------------------------------------

        [Test]
        public void LampBehindAWall_ShadowedByIt_TargetIsDark()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget shadowed = room.AddHumanoid(new Vector3(4f, 0f, 6f), "Shadowed");
            PerceptionLight behind = room.AddLamp(new Vector3(4f, 2.5f, VisionTestRoom.WallZ + 2.5f), range: 8f, name: "Behind The Wall");
            VisionTestRoom control = NewRoom(500f);
            VisionViewer controlViewer = control.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget lit = control.AddHumanoid(new Vector3(4f, 0f, 6f), "Lit");
            control.AddLamp(new Vector3(4f, 2.5f, 3.5f), range: 8f, name: "In Front");

            Settle();

            Assert.That(SeenBy(viewer, shadowed).Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
            Assert.That(SeenBy(controlViewer, lit).Factors.Light, Is.GreaterThan(0.8f), "the same lamp distance without the wall");
            VisionExplanation x = _world.Explain(viewer, shadowed);
            Assert.That(x.Light.Active, Is.True);
            VisionLightContribution c = FindContribution(x, behind);
            Assert.That(c.State, Is.EqualTo(LightContributionState.Shadowed));
            Assert.That(c.Unshadowed, Is.GreaterThan(0.1f));
            Assert.That(c.Contribution, Is.EqualTo(0f).Within(1e-4f));
        }

        [Test]
        public void LightThroughGlass_IsPartial()
        {
            VisionTestRoom withGlass = NewRoom();
            VisionViewer viewer = withGlass.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget behindGlass = withGlass.AddHumanoid(new Vector3(0f, 0f, 3f));
            withGlass.AddGlass(4.5f);
            withGlass.AddLamp(new Vector3(0f, 2.5f, 7f), intensity: 0.5f);
            VisionTestRoom open = NewRoom(500f);
            open.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget noGlass = open.AddHumanoid(new Vector3(0f, 0f, 3f));
            open.AddLamp(new Vector3(0f, 2.5f, 7f), intensity: 0.5f);

            Settle();

            Assert.That(_world.TryGetLight(behindGlass, out float dimmed), Is.True);
            Assert.That(_world.TryGetLight(noGlass, out float clear), Is.True);
            Assert.That(clear, Is.GreaterThan(0.15f));
            Assert.That(dimmed / clear, Is.EqualTo(VisionTestRoom.GlassTransmission).Within(0.02f), "glass lets half the light through");
            Assert.That(SeenBy(viewer, behindGlass).Factors.Light, Is.LessThan(1f).And.GreaterThan(0.15f));
        }

        [Test]
        public void Sun_OutdoorsIsLit_UnderARoofIsDark()
        {
            VisionTestRoom outdoors = NewRoom();
            VisionViewer outViewer = outdoors.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget open = outdoors.AddHumanoid(new Vector3(0f, 0f, 5f));
            PerceptionLight sun = outdoors.AddLamp(new Vector3(0f, 20f, 0f), PerceptionLightType.Directional, intensity: 1f, name: "Sun");
            VisionTestRoom indoors = NewRoom(500f);
            VisionViewer inViewer = indoors.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget roofed = indoors.AddHumanoid(new Vector3(0f, 0f, 5f));
            indoors.AddRoof(5f, 3f, 8f);

            Settle();

            Assert.That(SeenBy(outViewer, open).Factors.Light, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(SeenBy(inViewer, roofed).Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
            Assert.That(FindContribution(_world.Explain(inViewer, roofed), sun).State, Is.EqualTo(LightContributionState.Shadowed));
            Assert.That(FindContribution(_world.Explain(outViewer, open), sun).State, Is.EqualTo(LightContributionState.Lit));
        }

        // ---- sharing, caching, budget ----------------------------------------------------------------------------------------------------

        [Test]
        public void TwoViewers_ShareOneMeasurement_AndOnlyVisibleTargetsAreMeasured()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer a = room.AddViewer(Vector3.zero, 0f, _profile, "A");
            VisionViewer b = room.AddViewer(new Vector3(1f, 0f, 0f), 0f, _profile, "B");
            VisionTarget seen = room.AddHumanoid(new Vector3(0f, 0f, 4f), "Seen");
            VisionTarget behind = room.AddHumanoid(new Vector3(0f, 0f, -4f), "Behind");
            room.AddLamp(UnderLamp);

            foreach (VisionTestRoom r in _rooms)
                r.Register();
            _world.AdvanceManualTime(0.2f);
            _world.Tick();

            Assert.That(a.Visible.Count + b.Visible.Count, Is.EqualTo(2));
            Assert.That(_world.LightPlansCommitted, Is.EqualTo(1), "one measurement for both viewers");
            Assert.That(_world.TryGetLight(seen, out _), Is.True);
            Assert.That(_world.TryGetLight(behind, out _), Is.False, "nobody sees it: not measured");
            Assert.That(SeenBy(a, seen).Illuminance, Is.EqualTo(SeenBy(b, seen).Illuminance));

            _world.AdvanceManualTime(0.02f); // inside the refresh interval: cached
            _world.Tick();
            Assert.That(_world.LightPlansCommitted, Is.EqualTo(1));
            _world.AdvanceManualTime(0.2f);
            _world.Tick();
            Assert.That(_world.LightPlansCommitted, Is.EqualTo(2), "measured again once the value is old");
        }

        [Test]
        public void Scheduled_ShadowRays_RespectTheBudget_AndAllTargetsGetLit()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            _world.MaxRaysPerFrame = 8;
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            var targets = new List<VisionTarget>();
            for (int i = 0; i < 6; i++)
            {
                var go = new GameObject("Dot " + i);
                go.transform.SetParent(room.Root, false);
                go.transform.localPosition = new Vector3(i * 0.8f - 2f, 1.3f, 5f);
                VisionTarget target = go.AddComponent<VisionTarget>();
                room.Targets.Add(target);
                targets.Add(target);
            }

            room.AddLamp(new Vector3(-2f, 2.5f, 4f), name: "L1");
            room.AddLamp(new Vector3(0f, 2.5f, 4f), name: "L2");
            room.AddLamp(new Vector3(2f, 2.5f, 4f), name: "L3");
            room.Register();

            _world.Tick();
            _world.Collect();
            viewer.ScanInterval = 1e6f; // one scan only: from here the batches hold shadow rays alone
            int maxBatch = 0;
            int ticks = 0;
            for (; ticks < 40 && _world.PendingLightRayCount + (viewer.Visible.Count < 6 ? 1 : 0) > 0; ticks++)
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
                maxBatch = Mathf.Max(maxBatch, _world.RaysLastBatch);
            }

            Assert.That(maxBatch, Is.LessThanOrEqualTo(8), "the shadow rays share the ray budget");
            Assert.That(ticks, Is.GreaterThan(2), "18 shadow rays at most 4 a tick take several ticks");
            foreach (VisionTarget target in targets)
                Assert.That(_world.TryGetLight(target, out _), Is.True);
            Assert.That(viewer.Visible.Count, Is.EqualTo(6));
        }

        [Test]
        public void Scheduled_FirstSighting_WaitsForItsLight_NoFlashOfFullClarity()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 6f));
            int seenEvents = 0;
            float firstClarity = -1f;
            viewer.TargetSeen += seen =>
            {
                seenEvents++;
                firstClarity = seen.Clarity;
            };
            room.Register();

            float maxClarity = 0f;
            for (int i = 0; i < 6; i++)
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
                if (viewer.TryGetVisible(target, out VisibleTarget v))
                    maxClarity = Mathf.Max(maxClarity, v.Clarity);
            }

            Assert.That(seenEvents, Is.EqualTo(1));
            Assert.That(firstClarity, Is.LessThan(0.2f), "reported with its real (dark) clarity, never as fully lit first");
            Assert.That(maxClarity, Is.LessThan(0.2f));
            Assert.That(viewer.Visible.Count, Is.EqualTo(1));
        }

        [Test]
        public void Scheduled_LightSwitchedOnInTheWorld_KeepsTargetsAlreadySeen_NoGapWithoutLost()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            _world.AmbientLevel = 1f; // light off: fully lit, nothing measured
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 6f));
            int seen = 0, lost = 0;
            viewer.TargetSeen += _ => seen++;
            viewer.TargetLost += _ => lost++;
            room.Register();
            for (int i = 0; i < 3; i++)
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
            }

            Assert.That(viewer.TryGetVisible(target, out VisibleTarget lit) && lit.Factors.Light == 1f, Is.True);
            Assert.That(seen, Is.EqualTo(1));

            _world.AmbientLevel = 0f; // night falls: the target has never been measured
            for (int i = 0; i < 6; i++)
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
                Assert.That(viewer.TryGetVisible(target, out _), Is.True, $"tick {i}: still reported while its first light value is measured");
            }

            Assert.That(lost, Is.EqualTo(0));
            Assert.That(seen, Is.EqualTo(1), "not announced again");
            Assert.That(viewer.TryGetVisible(target, out VisibleTarget dark) && dark.Factors.Light < 0.2f, Is.True, "dark once measured");
        }

        // ---- queries and debugging -------------------------------------------------------------------------------------------------------

        [Test]
        public void Evaluate_MeasuresLightWithPhysicsRaycast()
        {
            VisionTestRoom lit = NewRoom();
            VisionTarget litTarget = lit.AddHumanoid(new Vector3(0f, 0f, 5f));
            lit.AddLamp(UnderLamp);
            VisionTestRoom dark = NewRoom(500f);
            VisionTarget darkTarget = dark.AddHumanoid(new Vector3(0f, 0f, 5f));
            foreach (VisionTestRoom room in _rooms)
                room.Register();

            _world.Evaluate(new Vector3(0f, 1.6f, 0f), Quaternion.identity, _profile, litTarget, out VisibleTarget a);
            _world.Evaluate(new Vector3(500f, 1.6f, 0f), Quaternion.identity, _profile, darkTarget, out VisibleTarget b);

            Assert.That(a.Visible && b.Visible, Is.True);
            Assert.That(a.Factors.Light, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(b.Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
            Assert.That(a.Illuminance, Is.GreaterThan(0.5f));
            Assert.That(_world.LightPlansCommitted, Is.EqualTo(0), "the synchronous query leaves the batched cache alone");
        }

        [Test]
        public void Explain_ListsEveryLightWithItsState_AndTheSummaryShowsThem()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            VisionTarget target = room.AddHumanoid(new Vector3(0f, 0f, 5f));
            PerceptionLight lit = room.AddLamp(UnderLamp, name: "Lit Lamp");
            PerceptionLight shadowed = room.AddLamp(new Vector3(3f, 2.5f, 9f), name: "Shadowed Lamp");
            PerceptionLight far = room.AddLamp(new Vector3(60f, 2.5f, 3f), name: "Far Lamp");
            PerceptionLight off = room.AddLamp(new Vector3(0f, 2.5f, 2f), name: "Off Lamp");
            off.IsOn = false;

            Settle();
            VisionExplanation x = _world.Explain(viewer, target);

            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(FindContribution(x, lit).State, Is.EqualTo(LightContributionState.Lit));
            Assert.That(FindContribution(x, shadowed).State, Is.EqualTo(LightContributionState.Shadowed));
            Assert.That(FindContribution(x, far).State, Is.EqualTo(LightContributionState.OutOfRange));
            Assert.That(FindContribution(x, off).State, Is.EqualTo(LightContributionState.Off));
            Assert.That(x.Light.Illuminance, Is.GreaterThan(0.5f));
            Assert.That(x.Light.Cached, Is.EqualTo(x.Light.Illuminance).Within(0.05f));
            Assert.That(x.Factors.Light, Is.EqualTo(1f).Within(1e-4f));
            string summary = x.Summary();
            Assert.That(summary, Does.Contain("light: illuminance"));
            Assert.That(summary, Does.Contain("Shadowed Lamp: Shadowed"));
            Assert.That(summary, Does.Contain("Off Lamp: Off"));
        }

        [Test]
        public void DebugLines_LightRays_AreOrangeWhenLit_AndGreyWhenShadowed()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            room.AddHumanoid(new Vector3(0f, 0f, 5f));
            room.AddLamp(UnderLamp);
            room.AddLamp(new Vector3(3f, 2.5f, 9f), name: "Behind The Wall");
            Settle();
            viewer.DrawDebug = true;

            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.LightLitColor), Is.EqualTo(0), "off by default");

            VisionDebugDraw.DrawLightRays = true;
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.LightLitColor), Is.EqualTo(3), "three sampled points reach the lamp overhead");
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.LightShadowedColor), Is.EqualTo(3), "and the lamp behind the wall is shadowed");

            viewer.DrawDebug = false;
            VisionDebugDraw.Frame(_world);
        }

        [Test]
        public void ProbeLuminance_IsTheL0Brightness()
        {
            var probe = new SphericalHarmonicsL2();
            probe.AddAmbientLight(new Color(0.5f, 0.5f, 0.5f));
            Assert.That(AnalyticLightSampler.ProbeLuminance(in probe), Is.EqualTo(0.5f).Within(1e-3f));
            Assert.That(AnalyticLightSampler.ProbeLuminance(default), Is.EqualTo(0f));
        }

        // ---- no garbage ------------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Lamps flipped on and off, targets moving through the lit and dark parts and behind glass, viewers scanning at different rates, the
        /// synchronous query: after warm-up (pools, lists and caches at the scene's size) the light step allocates nothing.
        /// </summary>
        [Test]
        public void Churn_LightMeasurements_AllocateNoManagedMemory_AfterWarmUp()
        {
            VisionTestRoom room = NewRoom();
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 4; i++)
            {
                VisionViewer viewer = room.AddViewer(new Vector3(i * 2f - 3f, 0f, 0f), 0f, _profile, "Viewer " + i);
                viewer.ScanInterval = i % 2 == 0 ? 0f : 0.1f;
                viewers.Add(viewer);
            }

            var targets = new List<VisionTarget>();
            for (int i = 0; i < 8; i++)
                targets.Add(room.AddHumanoid(new Vector3(i - 4f, 0f, 5f), "Target " + i));
            room.AddGlass(4f);
            var lamps = new List<PerceptionLight>
            {
                room.AddLamp(new Vector3(-3f, 2.5f, 3f), name: "L1"),
                room.AddLamp(new Vector3(3f, 2.5f, 6f), PerceptionLightType.Spot, 9f, 1f, null, "L2"),
                room.AddLamp(new Vector3(0f, 10f, 0f), PerceptionLightType.Directional, intensity: 0.4f, name: "Sun"),
            };
            room.Register();

            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = 0;
            int frame = 0;

            void Frames(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    frame++;
                    for (int t = 0; t < targets.Count; t++)
                    {
                        float phase = frame * (0.03f + t * 0.007f) + t;
                        targets[t].transform.position = new Vector3(t - 4f + Mathf.Sin(phase) * 3f, 0f, 3f + Mathf.Cos(phase * 0.8f) * 4f + 1.5f);
                    }

                    lamps[frame / 25 % 2].IsOn = frame / 40 % 3 != 0;
                    _world.AdvanceManualTime(0.05f);
                    long before = gc.CurrentValue;
                    _world.Tick();
                    _world.Collect();
                    _world.Evaluate(new Vector3(0f, 1.6f, 0f), Quaternion.identity, _profile, targets[3], out _);
                    allocated += gc.CurrentValue - before;
                }
            }

            // Warm-up: everybody in front of everybody once (every target measured, the plans and lists at their largest), lamps both on and off.
            for (int t = 0; t < targets.Count; t++)
                targets[t].transform.position = new Vector3(t * 0.4f - 1.4f, 0f, 2.5f + t * 0.2f);
            for (int i = 0; i < 6; i++)
            {
                lamps[0].IsOn = i % 2 == 0;
                _world.AdvanceManualTime(0.2f);
                _world.Tick();
                _world.Collect();
                _world.Evaluate(new Vector3(0f, 1.6f, 0f), Quaternion.identity, _profile, targets[3], out _);
            }

            Frames(200);
            int native = _world.NativeAllocations;
            int plans = _world.LightPlansCommitted;

            long quietest = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                allocated = 0;
                Frames(60);
                windows.Append(allocated).Append(' ');
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(_world.LightPlansCommitted - plans, Is.GreaterThan(100), "light kept being measured");
            Assert.That(_world.NativeAllocations, Is.EqualTo(native), "no native memory after warm-up");
            Assert.That(quietest, Is.LessThan(128), $"no managed allocation in the light step (bytes per window of 60 ticks: {windows})");
        }

        private static VisionLightContribution FindContribution(VisionExplanation explanation, PerceptionLight light)
        {
            foreach (VisionLightContribution c in explanation.Light.Contributions)
            {
                if (c.Light == light)
                    return c;
            }

            Assert.Fail($"{light.name} is not listed in the explanation:\n{explanation.Summary()}");
            return default;
        }
    }
}
