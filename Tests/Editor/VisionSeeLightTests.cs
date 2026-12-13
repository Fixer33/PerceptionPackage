using System.Collections.Generic;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Seeing light (design 8, "Seeing light as built"): a lamp or flashlight in a viewer's cone with a line of sight is seen, a spot light's beam on the
    /// eye is "lit by a beam", at night. Rooms come from <see cref="VisionTestRoom"/> (viewer at the origin looking +Z, eye 1.6 m, default cones: main
    /// 60 degrees / 25 m, peripheral 100 degrees / 8 m, factor 0.4, full clarity to 2 m, up 50 / down 70). The world is a night (ambient 0.05: darkness
    /// 0.9) unless a test says otherwise. A lamp at eye height 5 m ahead has strength 0.87 x 0.9 = 0.78 (distance factor 1 - 3/23).
    /// </summary>
    public class VisionSeeLightTests
    {
        private const float Night = 0.05f;
        private const float EyeHeight = VisionTestRoom.EyeHeight;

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
            _world.AmbientLevel = Night;
            _profile = Own(VisionConeProfile.Create());
            VisionDebugDraw.Enabled = false;
            VisionDebugDraw.DrawLightRays = false;
            VisionDebugDraw.DrawInGameView = false;
        }

        [TearDown]
        public void TearDown()
        {
            VisionDebugDraw.Enabled = false;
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

        /// <summary>Registers every room and ticks <paramref name="ticks"/> times, the clock moving 0.2 s each.</summary>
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

        private static readonly Vector3 Ahead5 = new(0f, EyeHeight, 5f);

        /// <summary>The distance factor of a lamp (main cone, full clarity to 2 m, radius 25) times the darkness of the world.</summary>
        private static float Expected(float distance, float darkness) => Mathf.Clamp01(1f - (distance - 2f) / 23f) * darkness;

        private static SeenLight Only(VisionViewer viewer)
        {
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(1), "one light seen");
            return viewer.SeenLights[0];
        }

        private sealed class Events
        {
            public int Seen;
            public int Lost;
            public int Beam;
            public int BeamEnded;
            public SeenLight LastSeen;
            public SeenLight LastBeam;

            public Events(VisionViewer viewer)
            {
                viewer.LightSeen += s =>
                {
                    Seen++;
                    LastSeen = s;
                };
                viewer.LightLost += _ => Lost++;
                viewer.LitByBeam += s =>
                {
                    Beam++;
                    LastBeam = s;
                };
                viewer.BeamEnded += _ => BeamEnded++;
            }
        }

        private sealed class SinkRecorder : IStimulusSink
        {
            public readonly List<Stimulus> Received = new();
            public void Receive(in Stimulus stimulus) => Received.Add(stimulus);
        }

        // ---- a lamp in view --------------------------------------------------------------------------------------------------------------

        [Test]
        public void PointLamp_AheadAtNight_IsSeen_WithItsNumbers()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5);
            var events = new Events(viewer);

            Settle();

            SeenLight seen = Only(viewer);
            Assert.That(seen.Light, Is.SameAs(lamp));
            Assert.That(seen.InView, Is.True);
            Assert.That(seen.IsBeam, Is.False, "a point light has no beam");
            Assert.That(seen.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(seen.Distance, Is.EqualTo(5f).Within(1e-3f));
            Assert.That(seen.Angle, Is.EqualTo(0f).Within(0.1f));
            Assert.That(seen.Transmission, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(seen.Position, Is.EqualTo(lamp.Position));
            Assert.That(seen.Strength, Is.EqualTo(Expected(5f, 0.9f)).Within(0.01f));
            float falloff = Mathf.Pow(1f - 25f / 64f, 2f);
            Assert.That(seen.IntensityAtViewer, Is.EqualTo(falloff).Within(1e-3f), "what the lamp gives at the eye: range falloff");
            Assert.That(events.Seen, Is.EqualTo(1));
            Assert.That(events.LastSeen.Light, Is.SameAs(lamp));
            Assert.That(events.Beam, Is.EqualTo(0));
            Assert.That(viewer.TryGetSeenLight(lamp, out SeenLight again) && again.Light == lamp, Is.True);
            Assert.That(viewer.IsLitByBeam, Is.False);
        }

        [Test]
        public void LampStrength_FollowsItsBrightnessAndDistance()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5, intensity: 0.25f); // 0.25 / 0.5 = half the full light level

            Settle();
            Assert.That(Only(viewer).Strength, Is.EqualTo(0.5f * Expected(5f, 0.9f)).Within(0.01f));

            lamp.Intensity = 2f; // saturates at 1
            lamp.transform.position = new Vector3(0f, EyeHeight, 12f);
            Settle();
            Assert.That(Only(viewer).Strength, Is.EqualTo(Expected(12f, 0.9f)).Within(0.01f));

            lamp.transform.position = new Vector3(0f, EyeHeight, 1.5f); // closer than the full clarity distance
            Settle();
            Assert.That(Only(viewer).Strength, Is.EqualTo(0.9f).Within(0.01f));
        }

        [Test]
        public void LampInThePeriphery_CountsTheConeFactor()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            float angle = 80f * Mathf.Deg2Rad;
            room.AddLamp(new Vector3(Mathf.Sin(angle) * 2f, EyeHeight, Mathf.Cos(angle) * 2f));

            Settle();

            SeenLight seen = Only(viewer);
            Assert.That(seen.Cone, Is.EqualTo(VisionCone.Peripheral));
            Assert.That(seen.Strength, Is.EqualTo(0.4f * 0.9f).Within(0.01f), "peripheral factor 0.4, within the full clarity distance");
        }

        [Test]
        public void Lamp_BehindTheViewer_IsNotSeen_AndExplainsWhy()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(new Vector3(0f, EyeHeight, -5f));
            var events = new Events(viewer);

            Settle();

            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(events.Seen, Is.EqualTo(0));
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.OutOfCone));
        }

        [Test]
        public void Lamp_BeyondTheRadius_AndAboveTheLimit_AreNotSeen()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight far = room.AddLamp(new Vector3(0f, EyeHeight, 40f), name: "Far");
            PerceptionLight high = room.AddLamp(new Vector3(0f, EyeHeight + 10f, 3f), name: "High");

            Settle();

            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(_world.ExplainLight(viewer, far).Verdict, Is.EqualTo(SeenLightVerdict.OutOfRange));
            Assert.That(_world.ExplainLight(viewer, high).Verdict, Is.EqualTo(SeenLightVerdict.AboveOrBelowCone));
        }

        [Test]
        public void Lamp_BehindAWall_IsBlocked_ThroughTheDoorwayIsSeen()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight hidden = room.AddLamp(new Vector3(3f, EyeHeight, 12f), name: "Behind The Wall");
            Settle();

            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            SeenLightExplanation x = _world.ExplainLight(viewer, hidden);
            Assert.That(x.Verdict, Is.EqualTo(SeenLightVerdict.Blocked), x.Summary());
            Assert.That(x.BlockerName, Does.Contain("Wall"));

            hidden.transform.position = new Vector3(0f, EyeHeight, 12f); // the doorway
            Settle();
            Assert.That(Only(viewer).Light, Is.SameAs(hidden));
            Assert.That(_world.ExplainLight(viewer, hidden).Verdict, Is.EqualTo(SeenLightVerdict.Seen));
        }

        [Test]
        public void Lamp_BehindAnotherCharacter_IsBlocked_ButNotBehindItsOwnCarrier()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            room.AddHumanoid(new Vector3(0f, 0f, 3f), "Stranger");
            PerceptionLight behind = room.AddLamp(new Vector3(0f, EyeHeight, 6f), name: "Behind The Stranger");
            Settle();
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0), "a character in the way blocks the lamp");
            Assert.That(_world.ExplainLight(viewer, behind).Verdict, Is.EqualTo(SeenLightVerdict.Blocked));
            room.Lights.Remove(behind);
            behind.Unregister();

            // The same lamp inside the capsule of the one who carries it is not hidden by it.
            VisionTarget holder = room.AddHumanoid(new Vector3(3f, 0f, 6f), "Carrier");
            var go = new GameObject("Lamp In Chest");
            go.transform.SetParent(holder.transform, false);
            go.transform.localPosition = new Vector3(0f, 1.3f, 0f);
            PerceptionLight inside = go.AddComponent<PerceptionLight>();
            room.Lights.Add(inside);
            Settle();

            Assert.That(inside.Carrier, Is.SameAs(holder));
            Assert.That(viewer.TryGetSeenLight(inside, out _), Is.True, "the carrier's own collider never hides the lamp");
        }

        [Test]
        public void Lamp_BehindGlass_IsSeenDimmer()
        {
            VisionTestRoom lit = NewRoom();
            VisionViewer viewer = lit.AddViewer(Vector3.zero, 0f, _profile);
            lit.AddGlass(3f);
            lit.AddLamp(new Vector3(0f, EyeHeight, 6f));
            VisionTestRoom clear = NewRoom(500f);
            VisionViewer control = clear.AddViewer(Vector3.zero, 0f, _profile);
            clear.AddLamp(new Vector3(0f, EyeHeight, 6f));

            Settle();

            SeenLight through = Only(viewer);
            SeenLight direct = Only(control);
            Assert.That(through.Transmission, Is.EqualTo(VisionTestRoom.GlassTransmission).Within(1e-3f));
            Assert.That(through.Strength, Is.EqualTo(direct.Strength * VisionTestRoom.GlassTransmission).Within(0.01f));
        }

        // ---- logical state ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void IsOnFalse_WhileTheUnityLightIsEnabled_IsNotSeen_AndTheOtherWayRound()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5);
            Light unity = lamp.gameObject.AddComponent<Light>();
            unity.enabled = true;
            lamp.IsOn = false;
            Settle();

            Assert.That(unity.enabled, Is.True);
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0), "the logical state decides, not Light.enabled");
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.Off));

            lamp.IsOn = true;
            unity.enabled = false; // a light culler switching rendering off
            Settle();
            Assert.That(Only(viewer).Light, Is.SameAs(lamp));
        }

        [Test]
        public void SwitchingTheLamp_SeenOnceThenLostOnceThenSeenAgain()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5);
            var events = new Events(viewer);

            Settle(6);
            Assert.That(events.Seen, Is.EqualTo(1), "once while it stays in view");
            Assert.That(events.Lost, Is.EqualTo(0));

            lamp.IsOn = false;
            Settle(4);
            Assert.That(events.Lost, Is.EqualTo(1));
            Assert.That(events.Seen, Is.EqualTo(1));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));

            lamp.IsOn = true;
            Settle(4);
            Assert.That(events.Seen, Is.EqualTo(2));
            Assert.That(events.Lost, Is.EqualTo(1));
        }

        [Test]
        public void VisibleOff_AndDirectionalLights_AreNeverSeen()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight hidden = room.AddLamp(Ahead5, name: "Not Visible");
            hidden.Visible = false;
            PerceptionLight sun = room.AddLamp(new Vector3(0f, EyeHeight, 8f), PerceptionLightType.Directional, name: "Sun");
            PerceptionLight beam = room.AddLamp(new Vector3(0f, EyeHeight, 6f), PerceptionLightType.Spot, 15f, 1f, new Vector3(0f, 180f, 0f), "Hidden Flashlight");
            beam.Visible = false;

            Settle();

            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0), "Visible off: neither the lamp nor the beam");
            Assert.That(_world.ExplainLight(viewer, hidden).Verdict, Is.EqualTo(SeenLightVerdict.NotVisible));
            Assert.That(_world.ExplainLight(viewer, sun).Verdict, Is.EqualTo(SeenLightVerdict.NotVisible));
            Assert.That(_world.ExplainLight(viewer, beam).Verdict, Is.EqualTo(SeenLightVerdict.NotVisible));

            hidden.Visible = true;
            Settle();
            Assert.That(Only(viewer).Light, Is.SameAs(hidden));
        }

        [Test]
        public void ViewerThatIgnoresLights_SeesNone()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5);
            Settle();
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(1));
            var events = new Events(viewer);

            viewer.IgnoreLights = true;
            Settle();

            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(events.Lost, Is.EqualTo(1));
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.IgnoredLights));
        }

        [Test]
        public void OwnFlashlight_AndAnIgnoredFaction_AreNotSeen()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight own = room.AddFlashlight(new Vector3(0f, 0f, 4f), 180f, name: "Own");
            PerceptionLight other = room.AddFlashlight(new Vector3(-3f, 0f, 6f), 180f, name: "Other");
            viewer.Self = own.Carrier; // the viewer is the one holding it
            Faction faction = Own(ScriptableObject.CreateInstance<Faction>());
            other.Carrier.Faction = faction;
            Settle();
            Assert.That(viewer.TryGetSeenLight(own, out _), Is.False);
            Assert.That(viewer.TryGetSeenLight(other, out _), Is.True);
            Assert.That(_world.ExplainLight(viewer, own).Verdict, Is.EqualTo(SeenLightVerdict.Own));

            viewer.IgnoreFaction(faction);
            Settle();
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(_world.ExplainLight(viewer, other).Verdict, Is.EqualTo(SeenLightVerdict.IgnoredFaction));
        }

        // ---- ambient ---------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Ambient_ScalesTheStrength_NightStrikingNoonNothing()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5);
            var events = new Events(viewer);

            _world.AmbientLevel = 0f;
            Settle();
            float dark = Only(viewer).Strength;
            Assert.That(dark, Is.EqualTo(Expected(5f, 1f)).Within(0.01f));

            _world.AmbientLevel = Night;
            Settle();
            float night = Only(viewer).Strength;
            Assert.That(night, Is.EqualTo(Expected(5f, 0.9f)).Within(0.01f));

            _world.AmbientLevel = 0.25f; // half of the full light level
            Settle();
            float dusk = Only(viewer).Strength;
            Assert.That(dusk, Is.EqualTo(Expected(5f, 0.5f)).Within(0.01f));
            Assert.That(dark, Is.GreaterThan(night));
            Assert.That(night, Is.GreaterThan(dusk));

            _world.AmbientLevel = 0.5f; // the full light level: noon
            Settle();
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0), "at noon a lamp is nothing");
            Assert.That(events.Lost, Is.EqualTo(1));
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.TooDim));

            _world.AmbientLevel = 1f; // the default world
            Settle();
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(_world.SeenLightDarkness, Is.EqualTo(0f));
            Assert.That(events.Seen, Is.EqualTo(1));
        }

        // ---- beams -----------------------------------------------------------------------------------------------------------------------

        [Test]
        public void SpotPointedAtTheViewer_LightsTheEye_AndTheLampIsSeen_WithOneRay()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight torch = room.AddLamp(new Vector3(0f, EyeHeight, 6f), PerceptionLightType.Spot, 15f, 1f, new Vector3(0f, 180f, 0f), "Torch");
            var events = new Events(viewer);

            room.Register();
            _world.AdvanceManualTime(0.2f);
            _world.Tick();
            Assert.That(_world.RaysLastBatch, Is.EqualTo(1), "the lamp and the beam share one ray");
            Settle(3);

            SeenLight seen = Only(viewer);
            Assert.That(seen.InView, Is.True);
            Assert.That(seen.IsBeam, Is.True);
            Assert.That(viewer.IsLitByBeam, Is.True);
            float falloff = Mathf.Pow(1f - 36f / 225f, 2f);
            Assert.That(seen.IntensityAtViewer, Is.EqualTo(falloff).Within(1e-3f));
            Assert.That(seen.Strength, Is.EqualTo(0.9f).Within(0.01f), "the beam saturates: bright in the face, at night");
            Assert.That(events.Seen, Is.EqualTo(1));
            Assert.That(events.Beam, Is.EqualTo(1));
            Assert.That(events.LastBeam.Light, Is.SameAs(torch));

            torch.transform.rotation = Quaternion.identity; // turned away
            Settle(3);
            Assert.That(events.BeamEnded, Is.EqualTo(1));
            Assert.That(viewer.IsLitByBeam, Is.False);
            SeenLight away = Only(viewer);
            Assert.That(away.InView, Is.True, "the lamp itself is still in view");
            Assert.That(away.Strength, Is.LessThan(0.25f), "seen from behind it is dim");
            Assert.That(events.Beam, Is.EqualTo(1));
            Assert.That(events.Lost, Is.EqualTo(0));
        }

        [Test]
        public void SpotFromBehindTheViewer_LightsTheEye_WithoutTheLampInView()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight torch = room.AddLamp(new Vector3(0f, EyeHeight, -5f), PerceptionLightType.Spot, 15f, 1f, Vector3.zero, "Torch Behind");
            var events = new Events(viewer);

            Settle();

            SeenLight lit = Only(viewer);
            Assert.That(lit.IsBeam, Is.True);
            Assert.That(lit.InView, Is.False, "the lamp is behind the viewer");
            Assert.That(lit.Cone, Is.EqualTo(VisionCone.None));
            Assert.That(lit.Angle, Is.EqualTo(180f).Within(1f));
            Assert.That(events.Beam, Is.EqualTo(1));
            Assert.That(events.Seen, Is.EqualTo(0));
            Assert.That(_world.ExplainLight(viewer, torch).Verdict, Is.EqualTo(SeenLightVerdict.Seen));

            torch.IsOn = false;
            Settle();
            Assert.That(events.BeamEnded, Is.EqualTo(1));
            Assert.That(events.Lost, Is.EqualTo(0), "it was never seen as a lamp");
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
        }

        [Test]
        public void Beam_NeedsTheEyeInTheConeAndTheRange()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            // Too far for the spot's range (15), but the lamp is in view.
            PerceptionLight far = room.AddLamp(new Vector3(0f, EyeHeight, 20f), PerceptionLightType.Spot, 15f, 1f, new Vector3(0f, 180f, 0f), "Far Torch");
            Settle();
            SeenLight seen = Only(viewer);
            Assert.That(seen.InView, Is.True);
            Assert.That(seen.IsBeam, Is.False);
            Assert.That(seen.IntensityAtViewer, Is.EqualTo(0f));

            // Pointing across the room: the beam misses the eye, the lamp (side view) is dimmer.
            room.Lights.Remove(far);
            far.Unregister();
            PerceptionLight side = room.AddLamp(new Vector3(6f, EyeHeight, 5f), PerceptionLightType.Spot, 15f, 1f, new Vector3(0f, 180f, 0f), "Side Torch");
            side.Register();
            Settle();
            SeenLight sideSeen = Only(viewer);
            Assert.That(sideSeen.Light, Is.SameAs(side));
            Assert.That(sideSeen.IsBeam, Is.False);
            Assert.That(sideSeen.Strength, Is.EqualTo(Expected(7.8f, 0.9f) * 0.2f).Within(0.02f), "side factor 0.2");
            Assert.That(viewer.IsLitByBeam, Is.False);
        }

        [Test]
        public void SpotBehindAWall_LightsNobody()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight torch = room.AddFlashlight(new Vector3(2f, 0f, 10f), 180f, name: "Torch");
            var events = new Events(viewer);

            Settle();

            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(events.Seen + events.Beam, Is.EqualTo(0));
            SeenLightExplanation x = _world.ExplainLight(viewer, torch);
            Assert.That(x.Verdict, Is.EqualTo(SeenLightVerdict.Blocked), x.Summary());
            Assert.That(x.Beam, Is.True, "the beam would reach the eye");
        }

        [Test]
        public void HeldFlashlight_PassesTheInstigatorThrough_ToTheResultAndTheStimulus()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            var sink = new SinkRecorder();
            viewer.Sink = sink;
            PerceptionLight torch = room.AddFlashlight(new Vector3(0f, 0f, 6f), 180f);
            VisionTarget holder = torch.Carrier;
            Faction faction = Own(ScriptableObject.CreateInstance<Faction>());
            holder.Faction = faction;
            var owner = new GameObject("Room Owner");
            owner.transform.SetParent(room.Root, false);
            torch.Owner = owner;
            var events = new Events(viewer);

            Settle();

            SeenLight seen = Only(viewer);
            Assert.That(seen.Instigator, Is.SameAs(holder));
            Assert.That(seen.Owner, Is.SameAs(owner));
            Assert.That(events.LastSeen.Instigator, Is.SameAs(holder));
            Assert.That(events.LastBeam.Instigator, Is.SameAs(holder));
            Assert.That(sink.Received.Count, Is.GreaterThan(0));
            Stimulus stimulus = sink.Received[sink.Received.Count - 1];
            Assert.That(stimulus.Sense, Is.EqualTo(StimulusSense.Vision));
            Assert.That(stimulus.Source, Is.SameAs(torch));
            Assert.That(stimulus.Instigator, Is.SameAs(holder));
            Assert.That(stimulus.Faction, Is.SameAs(faction));
            Assert.That(stimulus.Position, Is.EqualTo(torch.Position));
            Assert.That(stimulus.Strength, Is.EqualTo(seen.Strength).Within(1e-4f));
            Assert.That(torch.Carrier, Is.SameAs(holder), "the carrier is found on the parents");
            Object.DestroyImmediate(owner);
        }

        [Test]
        public void FlashlightThroughTheDoorway_IsSeen_AndLitsTheEye()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight torch = room.AddFlashlight(new Vector3(0f, 0f, 11f), 180f, range: 20f);

            Settle();

            SeenLight seen = Only(viewer);
            Assert.That(seen.Light, Is.SameAs(torch));
            Assert.That(seen.InView && seen.IsBeam, Is.True);
        }

        // ---- budget, queue ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void Scheduled_LampRays_RespectTheBudget_AndEveryLampIsSeenInTheEnd()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            _world.MaxRaysPerFrame = 4;
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            for (int i = 0; i < 10; i++)
                room.AddLamp(new Vector3(i * 0.6f - 2.7f, EyeHeight, 6f), name: "Lamp " + i);
            room.Register();

            _world.Tick();
            _world.Collect();
            viewer.ScanInterval = 1e6f; // one scan only: from here the batches hold lamp rays alone
            int maxBatch = _world.RaysLastBatch;
            int ticks = 0;
            for (; ticks < 40 && (_world.PendingSightRayCount > 0 || viewer.SeenLights.Count < 10); ticks++)
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
                maxBatch = Mathf.Max(maxBatch, _world.RaysLastBatch);
            }

            Assert.That(maxBatch, Is.LessThanOrEqualTo(4), "the lamp rays share the ray budget");
            Assert.That(ticks, Is.GreaterThan(2), "10 rays at most 2 a tick take several ticks");
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(10));
        }

        [Test]
        public void Scheduled_ViewersAndLightsGoingAwayMidFlight_ResultsReachTheRightPairs()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionTestRoom room = NewRoom();
            VisionViewer a = room.AddViewer(Vector3.zero, 0f, _profile, "A");
            VisionViewer b = room.AddViewer(new Vector3(2f, 0f, 0f), 0f, _profile, "B");
            a.ScanInterval = 0f;
            b.ScanInterval = 0f;
            PerceptionLight l1 = room.AddLamp(new Vector3(1f, EyeHeight, 5f), name: "L1");
            PerceptionLight l2 = room.AddLamp(new Vector3(-1f, EyeHeight, 5f), name: "L2");
            var eventsA = new Events(a);
            var eventsB = new Events(b);
            room.Register();

            _world.Tick(); // both viewers' lamp rays are in flight now
            a.Unregister();
            room.Lights.Remove(l2);
            l2.Unregister();
            Object.DestroyImmediate(l2.gameObject);
            PerceptionLight l3 = room.AddLamp(new Vector3(3f, EyeHeight, 5f), name: "L3"); // added mid-flight
            l3.Register();
            _world.Collect();

            Assert.That(a.SeenLights.Count, Is.EqualTo(0), "a disabled viewer gets nothing from its rays in flight");
            Assert.That(eventsA.Seen + eventsA.Lost, Is.EqualTo(0));
            Assert.That(b.SeenLights.Count, Is.EqualTo(1), "the destroyed lamp's ray is dropped");
            Assert.That(b.SeenLights[0].Light, Is.SameAs(l1));

            for (int i = 0; i < 3; i++)
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
            }

            Assert.That(b.SeenLights.Count, Is.EqualTo(2));
            Assert.That(b.TryGetSeenLight(l3, out SeenLight seen3) && seen3.Position == l3.Position, Is.True);
            Assert.That(eventsB.Seen, Is.EqualTo(2));
            Assert.That(eventsB.Lost, Is.EqualTo(0), "L2 was never announced to B");

            a.Register();
            for (int i = 0; i < 3; i++)
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
            }

            Assert.That(a.SeenLights.Count, Is.EqualTo(2), "enabled again, it starts over");
            Assert.That(eventsA.Seen, Is.EqualTo(2));
            Assert.That(_world.PendingSightRayCount, Is.EqualTo(0));
        }

        [Test]
        public void Scheduled_ExplainIsPendingUntilTheRayIsRead()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5);
            room.Register();
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.NotScanned));

            _world.Tick();
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.Pending));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0), "a frame behind, like line of sight");

            _world.Collect();
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.Seen));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(1));
        }

        // ---- going away ------------------------------------------------------------------------------------------------------------------

        [Test]
        public void LampDestroyedOrDisabled_AndViewerDisabled_AreLostOnce()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight a = room.AddLamp(Ahead5, name: "A");
            PerceptionLight b = room.AddLamp(new Vector3(1f, EyeHeight, 5f), name: "B");
            PerceptionLight c = room.AddLamp(new Vector3(-1f, EyeHeight, 5f), name: "C");
            var events = new Events(viewer);
            Settle();
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(3));

            room.Lights.Remove(a);
            a.Unregister(); // the component was disabled
            Settle();
            Assert.That(events.Lost, Is.EqualTo(1));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(2));

            room.Lights.Remove(b);
            b.Unregister();
            Object.DestroyImmediate(b.gameObject);
            Settle();
            Assert.That(events.Lost, Is.EqualTo(2));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(1));

            viewer.Unregister();
            Assert.That(events.Lost, Is.EqualTo(3), "disabling the viewer loses what it saw");
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(c != null, Is.True);
        }

        [Test]
        public void ADisablingHandler_DoesNotBreakTheRest()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            room.AddLamp(Ahead5, name: "A");
            room.AddLamp(new Vector3(1f, EyeHeight, 5f), name: "B");
            int seen = 0;
            int lost = 0;
            viewer.LightSeen += _ =>
            {
                seen++;
                viewer.Unregister(); // "found a lamp, stop looking"
            };
            viewer.LightLost += _ => lost++;

            Settle(1);

            Assert.That(seen, Is.EqualTo(2), "every sighting of the rebuild is announced");
            Assert.That(lost, Is.EqualTo(2), "then everything is lost");
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
        }

        // ---- explain and debugging -------------------------------------------------------------------------------------------------------

        [Test]
        public void Explain_ReportsTheFactors_AndASummary()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight torch = room.AddLamp(new Vector3(0f, EyeHeight, 6f), PerceptionLightType.Spot, 15f, 1f, new Vector3(0f, 180f, 0f), "Torch");
            Settle();

            SeenLightExplanation x = _world.ExplainLight(viewer, torch);

            Assert.That(x.Verdict, Is.EqualTo(SeenLightVerdict.Seen), x.Summary());
            Assert.That(x.InView && x.LitByBeam && x.Beam, Is.True);
            Assert.That(x.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(x.Darkness, Is.EqualTo(0.9f).Within(1e-4f));
            Assert.That(x.LampIntensity, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(x.DistanceFactor, Is.EqualTo(1f - 4f / 23f).Within(1e-3f));
            Assert.That(x.ConeFactor, Is.EqualTo(1f));
            Assert.That(x.FacingFactor, Is.EqualTo(1f).Within(1e-3f));
            Assert.That(x.Strength, Is.EqualTo(Mathf.Max(x.Lamp, x.BeamStrength)).Within(1e-5f));
            Assert.That(x.Strength, Is.EqualTo(viewer.SeenLights[0].Strength).Within(1e-3f), "Explain agrees with the viewer's result");
            Assert.That(x.HasRay && x.Scanned && x.RayVisible, Is.True);
            Assert.That(x.Summary(), Does.Contain("Seen").And.Contain("Torch").And.Contain("beam"));

            torch.IsOn = false;
            Assert.That(_world.ExplainLight(viewer, torch).Verdict, Is.EqualTo(SeenLightVerdict.Off));
            Assert.That(_world.ExplainLight(null, torch).Verdict, Is.EqualTo(SeenLightVerdict.NotVisible));
        }

        [Test]
        public void DebugLines_DrawCyanRaysToTheLights_ToTheBlockerWhenBlocked()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            viewer.DrawDebug = true;
            PerceptionLight lamp = room.AddLamp(Ahead5, name: "Open");
            Settle();
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.SeenLightColor), Is.EqualTo(1));
            Assert.That(VisionDebugDraw.DistanceRange(VisionDebugDraw.SeenLightColor, viewer.EyePosition, out _, out float max), Is.True);
            Assert.That(max, Is.EqualTo(4.9f).Within(0.05f), "ends just before the lamp");

            lamp.transform.position = new Vector3(3f, EyeHeight, 12f); // behind the wall
            Settle();
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.SeenLightColor), Is.EqualTo(1));
            VisionDebugDraw.DistanceRange(VisionDebugDraw.SeenLightColor, viewer.EyePosition, out _, out max);
            Assert.That(max, Is.LessThan(10f), "a blocked ray ends at the wall");

            lamp.IsOn = false;
            Settle();
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.SeenLightColor), Is.EqualTo(0));
            viewer.DrawDebug = false;
        }

        // ---- cost: range cull, daylight ----------------------------------------------------------------------------------------------------

        [Test]
        public void FarLights_AreCulledWithoutARay_ButALongBeamStillReachesTheEye()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            // Beyond every cone's radius (25 m): a point lamp, and a spot that points at the viewer but whose range (10) stops short of it.
            PerceptionLight far = room.AddLamp(new Vector3(0f, EyeHeight, -30f), name: "Far Lamp Behind");
            PerceptionLight shortSpot = room.AddLamp(new Vector3(0f, EyeHeight, -28f), PerceptionLightType.Spot, 10f, 1f, Vector3.zero, "Short Spot");
            // Also beyond the radius, behind the viewer, but its beam (range 40) is on the eye: a candidate all the same.
            PerceptionLight longSpot = room.AddLamp(new Vector3(0.5f, EyeHeight, -30f), PerceptionLightType.Spot, 40f, 3f, Vector3.zero, "Long Spot");
            var events = new Events(viewer);

            Settle();

            Assert.That(viewer.TryGetSightRecord(far, out _), Is.False, "the far lamp got no pair (no ray)");
            Assert.That(viewer.TryGetSightRecord(shortSpot, out _), Is.False, "the short spot got no pair (no ray)");
            Assert.That(viewer.TryGetSightRecord(longSpot, out _), Is.True);
            SeenLight lit = Only(viewer);
            Assert.That(lit.Light, Is.SameAs(longSpot));
            Assert.That(lit.IsBeam && !lit.InView, Is.True, "the beam from 30 m behind lights the eye");
            Assert.That(events.Beam, Is.EqualTo(1));
            Assert.That(_world.ExplainLight(viewer, far).Verdict, Is.EqualTo(SeenLightVerdict.OutOfRange), "Explain agrees with the cull");
            Assert.That(_world.ExplainLight(viewer, shortSpot).Verdict, Is.EqualTo(SeenLightVerdict.OutOfRange));
            Assert.That(_world.ExplainLight(viewer, longSpot).Verdict, Is.EqualTo(SeenLightVerdict.Seen));
        }

        [Test]
        public void Daylight_CastsNoRayForLights_AndLosesWhatWasSeen()
        {
            VisionTestRoom room = NewRoom();
            VisionViewer viewer = room.AddViewer(Vector3.zero, 0f, _profile);
            PerceptionLight lamp = room.AddLamp(Ahead5);
            PerceptionLight walled = room.AddLamp(new Vector3(3f, EyeHeight, 12f), name: "Behind The Wall");
            var events = new Events(viewer);
            Settle();
            Assert.That(Only(viewer).Light, Is.SameAs(lamp));

            _world.AmbientLevel = 1f; // the default world: seeing light is off
            Settle();
            int sights = _world.SightsCommitted;
            Settle(5);

            Assert.That(_world.SightsCommitted, Is.EqualTo(sights), "no lamp ray in daylight");
            Assert.That(_world.PendingSightRayCount, Is.EqualTo(0));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(events.Lost, Is.EqualTo(1));
            Assert.That(viewer.TryGetSightRecord(lamp, out _), Is.False, "the pair was dropped");
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.TooDim));
            Assert.That(_world.ExplainLight(viewer, walled).Verdict, Is.EqualTo(SeenLightVerdict.Blocked));

            _world.SeenLightMinStrength = 0f; // every light counts, however dim: rays again
            Settle();
            Assert.That(_world.SightsCommitted, Is.GreaterThan(sights));
            Assert.That(Only(viewer).Strength, Is.EqualTo(0f));

            _world.SeenLightMinStrength = 0.02f;
            _world.AmbientLevel = Night;
            Settle();
            Assert.That(Only(viewer).Strength, Is.EqualTo(Expected(5f, 0.9f)).Within(0.01f));
            Assert.That(events.Seen, Is.EqualTo(2), "seen again with no least strength, still seen at night");
        }

        // ---- no GC -----------------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Lamps flipped, flashlights swung about, carriers walking, two viewers: after warm-up (pools, lists and caches at the scene's size) seeing
        /// light allocates nothing.
        /// </summary>
        [Test]
        public void Churn_SeeingLight_AllocatesNoManagedMemory_AfterWarmUp()
        {
            VisionTestRoom room = NewRoom();
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 2; i++)
            {
                VisionViewer viewer = room.AddViewer(new Vector3(i * 3f - 1.5f, 0f, 0f), 0f, _profile, "Viewer " + i);
                viewer.ScanInterval = i == 0 ? 0f : 0.1f;
                viewers.Add(viewer);
            }

            room.AddGlass(4f);
            var lamps = new List<PerceptionLight>
            {
                room.AddLamp(new Vector3(-3f, EyeHeight, 7f), name: "L1"),
                room.AddLamp(new Vector3(3f, EyeHeight, 6f), name: "L2"),
                room.AddFlashlight(new Vector3(0f, 0f, 6f), 180f, name: "F1"),
                room.AddFlashlight(new Vector3(2f, 0f, 9f), 200f, name: "F2"),
                room.AddFlashlight(new Vector3(-2f, 0f, -5f), 0f, name: "F3 Behind"),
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
                    lamps[2].Carrier.transform.rotation = Quaternion.Euler(0f, 180f + Mathf.Sin(frame * 0.05f) * 40f, 0f);
                    lamps[3].Carrier.transform.position = new Vector3(2f + Mathf.Sin(frame * 0.03f) * 3f, 0f, 9f);
                    lamps[0].IsOn = frame / 30 % 3 != 0;
                    lamps[4].IsOn = frame / 45 % 2 == 0;
                    _world.AdvanceManualTime(0.05f);
                    long before = gc.CurrentValue;
                    _world.Tick();
                    _world.Collect();
                    allocated += gc.CurrentValue - before;
                }
            }

            // Warm-up: every lamp on and off, the flashlights swung through their range.
            for (int i = 0; i < 12; i++)
            {
                lamps[0].IsOn = i % 2 == 0;
                lamps[4].IsOn = i % 3 != 0;
                lamps[2].Carrier.transform.rotation = Quaternion.Euler(0f, 140f + i * 8f, 0f);
                _world.AdvanceManualTime(0.2f);
                _world.Tick();
                _world.Collect();
            }

            Frames(300);
            int native = _world.NativeAllocations;
            int sights = _world.SightsCommitted;

            long quietest = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                allocated = 0;
                Frames(60);
                windows.Append(allocated).Append(' ');
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(_world.SightsCommitted - sights, Is.GreaterThan(100), "lights kept being scanned");
            Assert.That(_world.NativeAllocations, Is.EqualTo(native), "no native memory after warm-up");
            Assert.That(quietest, Is.LessThan(128), $"no managed allocation in seeing light (bytes per window of 60 ticks: {windows})");
        }
    }
}
