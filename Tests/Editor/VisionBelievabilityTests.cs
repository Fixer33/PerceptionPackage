using System.Collections.Generic;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Vision reference scenarios (design 7.0), built with <see cref="VisionTestRoom"/>: a viewer at the origin looking along +Z (eye 1.6 m, the
    /// default cones: main 60 degrees / 25 m, peripheral 100 degrees / 8 m, factor 0.4) and a humanoid target with 6 weighted points (total 7).
    /// Each scenario checks the clarity and that <see cref="VisionWorld.Explain"/> gives the matching verdict.
    /// </summary>
    public class VisionBelievabilityTests
    {
        private VisionWorld _world;
        private VisionTestRoom _room;
        private VisionConeProfile _profile;
        private readonly List<Object> _owned = new();

        [SetUp]
        public void SetUp()
        {
            _world = new GameObject("Vision World (test)").AddComponent<VisionWorld>();
            _world.Mode = VisionWorld.ScanMode.Immediate;
            _world.MakeCurrent();
            _world.SetManualTime(0f);
            _room = VisionTestRoom.Build(Vector3.zero);
            _profile = _room.CreateProfile();
            VisionDebugDraw.Enabled = false;
            VisionDebugDraw.DrawInGameView = false;
        }

        [TearDown]
        public void TearDown()
        {
            VisionDebugDraw.Enabled = false;
            VisionDebugDraw.DrawInGameView = false;
            _room.Dispose();
            _world.ReleaseBuffers();
            Object.DestroyImmediate(_world.gameObject);
            foreach (Object owned in _owned)
            {
                if (owned != null)
                    Object.DestroyImmediate(owned);
            }

            _owned.Clear();
        }

        private VisionViewer Viewer() => _room.AddViewer(Vector3.zero, 0f, _profile);

        /// <summary>Registers the room's viewers and targets, scans once and returns the viewer's view of the target (a copy; Visible false when not seen).</summary>
        private VisibleTarget Scan(VisionViewer viewer, VisionTarget target)
        {
            _room.Register();
            _world.Tick();
            viewer.TryGetVisible(target, out VisibleTarget seen);
            return seen;
        }

        private VisionExplanation Explain(VisionViewer viewer, VisionTarget target) => _world.Explain(viewer, target);

        /// <summary>Clarity of the same target standing at <paramref name="position"/> in a bare room (the reference to compare against).</summary>
        private float BareClarity(Vector3 position)
        {
            using var bare = new BareRoom(_profile, position);
            return bare.Clarity(_world);
        }

        private sealed class BareRoom : System.IDisposable
        {
            private readonly VisionTestRoom _room;
            private readonly VisionViewer _viewer;
            private readonly VisionTarget _target;

            public BareRoom(VisionConeProfile profile, Vector3 position)
            {
                _room = VisionTestRoom.Build(new Vector3(500f, 0f, 0f));
                _viewer = _room.AddViewer(Vector3.zero, 0f, profile);
                _target = _room.AddHumanoid(position);
            }

            public float Clarity(VisionWorld world)
            {
                _room.Register();
                world.Tick();
                return _viewer.TryGetVisible(_target, out VisibleTarget seen) ? seen.Clarity : 0f;
            }

            public void Dispose() => _room.Dispose();
        }

        // ---- the scenarios ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void InFront3m_IsSeenClearly()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 3f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Clarity, Is.GreaterThan(0.8f));
            Assert.That(seen.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(seen.Factors.Parts, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(seen.Factors.Transmission, Is.EqualTo(1f).Within(1e-4f));
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Clarity, Is.EqualTo(seen.Clarity).Within(1e-5f));
            Assert.That(x.Points.Length, Is.EqualTo(6));
            Assert.That(x.Points, Has.All.Matches<VisionPointExplanation>(p => p.Verdict == VisionVerdict.Seen && p.Visible && p.HasRay));
        }

        [Test]
        public void HalfBehindACrate_IsClearlyLower()
        {
            VisionViewer viewer = Viewer();
            _room.AddCrate(2f, 1.2f);
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 3f));
            float front = BareClarity(new Vector3(0f, 0f, 3f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Clarity, Is.InRange(0.3f, 0.6f));
            Assert.That(seen.Clarity, Is.LessThan(front * 0.75f));
            Assert.That(seen.Factors.Parts, Is.EqualTo(4f / 7f).Within(1e-3f), "head and chest show over the crate");
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Points[0].Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Points[2].Verdict, Is.EqualTo(VisionVerdict.Blocked));
            Assert.That(x.Points[2].BlockerName, Is.EqualTo("Crate"));
            Assert.That(x.Points[2].RayEnd.z, Is.InRange(1.7f, 2.0f), "the ray ends on the crate (its top, just past the near face)");
        }

        [Test]
        public void OnlyTheHeadOverACrate_IsLow()
        {
            VisionViewer viewer = Viewer();
            _room.AddCrate(2f, 1.5f);
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 3f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Clarity, Is.InRange(0.05f, 0.3f));
            Assert.That(seen.Factors.Parts, Is.EqualTo(2f / 7f).Within(1e-3f));
            Assert.That(seen.VisibleMask, Is.EqualTo(1u), "only the head");
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.Seen));
        }

        [Test]
        public void InThePeriphery_IsAboutFortyPercentOfMain()
        {
            VisionViewer viewer = Viewer();
            float angle = 80f * Mathf.Deg2Rad;
            // 2 m away: inside the full-clarity distance of both cones, so only the cone factor differs (farther out the peripheral
            // cone's short radius also makes the distance factor fall faster: 0.37 at 3 m).
            var position = new Vector3(Mathf.Sin(angle) * 2f, 0f, Mathf.Cos(angle) * 2f);
            VisionTarget target = _room.AddHumanoid(position);
            float main = BareClarity(new Vector3(0f, 0f, 2f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Cone, Is.EqualTo(VisionCone.Peripheral));
            Assert.That(seen.Factors.Cone, Is.EqualTo(0.4f).Within(1e-4f));
            Assert.That(seen.Clarity / main, Is.InRange(0.38f, 0.42f));
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Points[0].Cone, Is.EqualTo(VisionCone.Peripheral));
        }

        [Test]
        public void BehindGlass_IsAboutHalf()
        {
            VisionViewer viewer = Viewer();
            _room.AddGlass(1.5f);
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 3f));
            float clear = BareClarity(new Vector3(0f, 0f, 3f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Clarity / clear, Is.InRange(0.45f, 0.55f));
            Assert.That(seen.Factors.Parts, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(seen.Factors.Transmission, Is.EqualTo(VisionTestRoom.GlassTransmission).Within(1e-4f));
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Points[0].Transmission, Is.EqualTo(0.5f).Within(1e-4f));
            Assert.That(x.Points[0].HopPoints.Length, Is.EqualTo(1), "the ray went on past the pane");
            Assert.That(x.Points[0].HopPoints[0].z, Is.EqualTo(1.5f).Within(0.1f));
        }

        [Test]
        public void BehindAWall_IsNotSeen()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(4f, 0f, VisionTestRoom.WallZ + 3f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.False);
            Assert.That(viewer.Visible, Is.Empty);
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Blocked));
            Assert.That(x.Clarity, Is.EqualTo(0f));
            Assert.That(x.Points, Has.All.Matches<VisionPointExplanation>(p => p.Verdict == VisionVerdict.Blocked && p.BlockerName.StartsWith("Wall")));
        }

        [Test]
        public void ThroughTheDoorway_IsSeen()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, VisionTestRoom.WallZ + 3f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.True, "the doorway is open");
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.Seen));
        }

        [Test]
        public void OutOfRange_IsNotSeen()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 40f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.False);
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.OutOfRange));
            Assert.That(x.Points, Has.All.Matches<VisionPointExplanation>(p => p.Verdict == VisionVerdict.OutOfRange && !p.HasRay));
        }

        [Test]
        public void BehindTheViewer_IsOutOfCone()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, -3f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.False);
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.OutOfCone));
        }

        // ---- light (design 8): the world is dark (ambient 0), lamps are PerceptionLights -------------------------------------------------

        /// <summary>The clarity a target at <paramref name="position"/> has in a fully lit world (the reference the dark scenarios are compared with).</summary>
        private float LitClarity(Vector3 position)
        {
            float ambient = _world.AmbientLevel;
            _world.AmbientLevel = 1f;
            float clarity = BareClarity(position);
            _world.AmbientLevel = ambient;
            return clarity;
        }

        [Test]
        public void InADarkRoom_IsHardToSee()
        {
            _world.AmbientLevel = 0f;
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 6f));
            float lit = LitClarity(new Vector3(0f, 0f, 6f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Visible, Is.True, "a bit visible even in the dark");
            Assert.That(seen.Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
            Assert.That(seen.Clarity / lit, Is.EqualTo(0.15f).Within(0.01f));
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Light.Illuminance, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(x.Light.Contributions, Is.Empty, "no lights at all");
        }

        [Test]
        public void UnderALamp_IsSeenAsInALitRoom()
        {
            _world.AmbientLevel = 0f;
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 6f));
            PerceptionLight lamp = _room.AddLamp(new Vector3(0f, 2.6f, 6f), name: "Ceiling Lamp");
            float lit = LitClarity(new Vector3(0f, 0f, 6f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Clarity, Is.EqualTo(lit).Within(0.01f));
            Assert.That(seen.Factors.Light, Is.EqualTo(1f).Within(1e-4f));
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Light.Contributions.Length, Is.EqualTo(1));
            Assert.That(x.Light.Contributions[0].Light, Is.EqualTo(lamp));
            Assert.That(x.Light.Contributions[0].State, Is.EqualTo(LightContributionState.Lit));
        }

        [Test]
        public void DarkButOneMetreAway_StillNoticeable()
        {
            _world.AmbientLevel = 0f;
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 1f));
            float lit = LitClarity(new Vector3(0f, 0f, 1f));

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Clarity / lit, Is.InRange(0.5f, 0.65f), "dark but in your face: more than half of the lit clarity");
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.Seen));
        }

        [Test]
        public void LampBehindTheWall_LeavesTheTargetInTheDark()
        {
            _world.AmbientLevel = 0f;
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(4f, 0f, 6f));
            PerceptionLight lamp = _room.AddLamp(new Vector3(4f, 2.5f, VisionTestRoom.WallZ + 2.5f), name: "Lamp Next Room");

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Factors.Light, Is.EqualTo(0.15f).Within(1e-3f));
            VisionLightContribution c = Explain(viewer, target).Light.Contributions[0];
            Assert.That(c.Light, Is.EqualTo(lamp));
            Assert.That(c.State, Is.EqualTo(LightContributionState.Shadowed));
        }

        // ---- seeing light (design 8): flashlights ------------------------------------------------------------------------------------------

        [Test]
        public void Scenario_FlashlightPointedAtTheAiAtNight_LitsItsEye_AndTheLampIsSeen()
        {
            _world.AmbientLevel = 0.05f;
            VisionViewer viewer = Viewer();
            PerceptionLight torch = _room.AddFlashlight(new Vector3(0f, 0f, 6f), 180f);
            int beams = 0;
            int seenLamps = 0;
            SeenLight lastBeam = default;
            viewer.LitByBeam += lit =>
            {
                beams++;
                lastBeam = lit;
            };
            viewer.LightSeen += _ => seenLamps++;
            _room.Register();

            _world.Tick();
            _world.Tick();

            Assert.That(beams, Is.EqualTo(1), "a flashlight in the face, once");
            Assert.That(seenLamps, Is.EqualTo(1));
            Assert.That(lastBeam.Light, Is.SameAs(torch));
            Assert.That(lastBeam.Instigator, Is.SameAs(torch.Carrier), "who holds it");
            Assert.That(lastBeam.Strength, Is.GreaterThan(0.8f), "striking at night");
            SeenLightExplanation x = _world.ExplainLight(viewer, torch);
            Assert.That(x.Verdict, Is.EqualTo(SeenLightVerdict.Seen), x.Summary());
            Assert.That(x.InView && x.LitByBeam, Is.True);

            _world.AmbientLevel = 1f; // the same flashlight at noon: nothing
            _world.Tick();
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(_world.ExplainLight(viewer, torch).Verdict, Is.EqualTo(SeenLightVerdict.TooDim));
        }

        [Test]
        public void Scenario_TheSameFlashlightBehindTheWall_LightsNobody()
        {
            _world.AmbientLevel = 0.05f;
            VisionViewer viewer = Viewer();
            PerceptionLight torch = _room.AddFlashlight(new Vector3(2f, 0f, 10f), 180f);
            int events = 0;
            viewer.LitByBeam += _ => events++;
            viewer.LightSeen += _ => events++;
            _room.Register();

            _world.Tick();
            _world.Tick();

            Assert.That(events, Is.EqualTo(0));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            SeenLightExplanation x = _world.ExplainLight(viewer, torch);
            Assert.That(x.Verdict, Is.EqualTo(SeenLightVerdict.Blocked), x.Summary());
            Assert.That(x.BlockerName, Does.Contain("Wall"));
        }

        [Test]
        public void Scenario_LampSwitchedOffInTheGame_IsLost_WhateverTheUnityLightSays()
        {
            _world.AmbientLevel = 0.05f;
            VisionViewer viewer = Viewer();
            PerceptionLight lamp = _room.AddLamp(new Vector3(0f, VisionTestRoom.EyeHeight, 6f), name: "Ceiling Lamp");
            Light unity = lamp.gameObject.AddComponent<Light>();
            int seenLamps = 0;
            int lost = 0;
            viewer.LightSeen += _ => seenLamps++;
            viewer.LightLost += _ => lost++;
            _room.Register();
            _world.Tick();
            Assert.That(seenLamps, Is.EqualTo(1));
            Assert.That(lost, Is.EqualTo(0));

            lamp.IsOn = false; // the game switched it off; the culler may still render it
            _world.Tick();

            Assert.That(unity.enabled, Is.True);
            Assert.That(lost, Is.EqualTo(1));
            Assert.That(viewer.SeenLights.Count, Is.EqualTo(0));
            Assert.That(_world.ExplainLight(viewer, lamp).Verdict, Is.EqualTo(SeenLightVerdict.Off));
        }

        // ---- stealth zones (design 7.0): grass and bushes ----------------------------------------------------------------------------------

        [Test]
        public void Scenario_CrouchingInTallGrass_IsAThirdAsClear()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 4f));
            StealthZone grass = _room.AddStealthBox(new Vector3(0f, 1f, 4f), new Vector3(3f, 2f, 3f), 0.3f, null, "Tall grass");

            VisibleTarget seen = Scan(viewer, target);
            float clear = BareClarity(new Vector3(0f, 0f, 4f));

            Assert.That(seen.Visible, Is.True, "grass hides, it does not block the line of sight");
            Assert.That(seen.Clarity / clear, Is.EqualTo(0.3f).Within(0.005f));
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Points[0].StealthZones[0].Zone, Is.SameAs(grass));
            Assert.That(x.Points[0].StealthZones[0].State, Is.EqualTo(StealthZoneState.Applies));
        }

        [Test]
        public void Scenario_StandingInLowGrass_HeadAndChestOut_IsSeenMostlyAsUsual()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 4f));
            _room.AddStealthBox(new Vector3(0f, 0.55f, 4f), new Vector3(3f, 1.3f, 3f), 0.3f, null, "Low grass"); // top at 1.2 m

            VisibleTarget seen = Scan(viewer, target);
            float clear = BareClarity(new Vector3(0f, 0f, 4f));

            Assert.That(seen.Clarity / clear, Is.EqualTo((3f * 0.3f + 4f) / 7f).Within(0.005f), "pelvis, hands and feet hidden, head and chest not");
            VisionExplanation x = Explain(viewer, target);
            Assert.That(x.Points[0].StealthZones, Is.Null, "the head is above the grass");
            Assert.That(x.Points[2].StealthZones[0].State, Is.EqualTo(StealthZoneState.Applies), "the pelvis is in it");
        }

        [Test]
        public void Scenario_GrassRightInFront_DoesNotHide()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 1f));
            _room.AddStealthBox(new Vector3(0f, 1f, 4f), new Vector3(3f, 2f, 7f), 0.3f, null, "Tall grass", 2.5f); // z 0.5..7.5, minimum distance 2.5 m

            VisibleTarget seen = Scan(viewer, target);
            float clear = BareClarity(new Vector3(0f, 0f, 1f));

            Assert.That(seen.Clarity, Is.EqualTo(clear).Within(0.005f), "closer than the minimum distance, the bush does not hide you");
            Assert.That(Explain(viewer, target).Points[0].StealthZones[0].State, Is.EqualTo(StealthZoneState.TooClose));
        }

        // ---- objects (design 7.0, "Objects as built"): a body is noticed once, when its clarity reaches the threshold -----------------------

        [Test]
        public void Scenario_BodyInPlainView_IsNoticedOnce()
        {
            VisionViewer viewer = Viewer();
            VisionTarget body = _room.AddBody(new Vector3(0f, 0f, 4f));
            int noticed = 0;
            viewer.ObjectNoticed += _ => noticed++;

            VisibleTarget seen = Scan(viewer, body);
            _world.Tick();
            _world.Tick();

            Assert.That(seen.Clarity, Is.GreaterThan(0.8f), "all six points in the open, 4 m away");
            Assert.That(noticed, Is.EqualTo(1), "seen for three scans, noticed once");
            Assert.That(viewer.HasNoticed(body), Is.True);
            VisionExplanation x = Explain(viewer, body);
            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Noticed, Is.True);
        }

        /// <summary>A crate edge 0.2 m to the right of the viewer's line: the head, chest and hands of a body 4 m away show past it, pelvis and feet do not.</summary>
        private VisionTarget BodyBehindCrateEdge()
        {
            _room.AddCrate(2f, 1.2f, -0.6f);
            return _room.AddBody(new Vector3(0.4f, 0f, 4f), 90f);
        }

        [Test]
        public void Scenario_BodyBehindACrateEdge_InTheDark_IsNotNoticedUntilLit()
        {
            _world.AmbientLevel = 0f;
            VisionViewer viewer = Viewer();
            VisionTarget body = BodyBehindCrateEdge();
            PerceptionLight lamp = _room.AddLamp(new Vector3(0.4f, 2.6f, 4f), name: "Lamp");
            lamp.IsOn = false;
            int noticed = 0;
            viewer.ObjectNoticed += _ => noticed++;

            VisibleTarget dark = Scan(viewer, body);
            Assert.That(dark.Visible, Is.True, "part of it shows past the crate, even in the dark");
            Assert.That(dark.Factors.Parts, Is.InRange(0.3f, 0.9f), $"only part of it: {dark.Factors.Parts}");
            Assert.That(dark.Clarity, Is.LessThan(body.NoticeThreshold), $"too faint to notice: {dark.Clarity}");
            Assert.That(noticed, Is.EqualTo(0));
            Assert.That(Explain(viewer, body).Noticed, Is.False);

            lamp.IsOn = true;
            _world.Tick();
            _world.Tick();
            viewer.TryGetVisible(body, out VisibleTarget lit);
            Assert.That(lit.Clarity, Is.GreaterThanOrEqualTo(body.NoticeThreshold), $"lit: {lit.Clarity}");
            Assert.That(noticed, Is.EqualTo(1), "noticed as soon as the light is on");
            VisionExplanation x = Explain(viewer, body);
            Assert.That(x.Points[5].Verdict, Is.EqualTo(VisionVerdict.Blocked), "the feet are behind the crate");
        }

        [Test]
        public void Scenario_BodyBehindACrateEdge_InTheDark_IsNoticedOnceYouAreCloser()
        {
            _world.AmbientLevel = 0f;
            VisionViewer viewer = Viewer();
            VisionTarget body = BodyBehindCrateEdge();
            int noticed = 0;
            viewer.ObjectNoticed += _ => noticed++;

            Scan(viewer, body);
            Assert.That(noticed, Is.EqualTo(0), "dark, 4 m away, partly hidden");

            // Step to the side and forward: past the crate, the body is a couple of metres away and the close-range rule lifts the darkness.
            viewer.transform.position = new Vector3(0.4f, 0f, 2.2f);
            _world.Tick();
            _world.Tick();

            viewer.TryGetVisible(body, out VisibleTarget close);
            Assert.That(close.Factors.Light, Is.GreaterThan(0.5f), $"close range: {close.Factors.Light}");
            Assert.That(close.Clarity, Is.GreaterThanOrEqualTo(body.NoticeThreshold), $"close: {close.Clarity}");
            Assert.That(noticed, Is.EqualTo(1));
        }

        // ---- the other verdicts ----------------------------------------------------------------------------------------------------------

        [Test]
        public void HighAboveTheViewer_IsAboveOrBelowTheCone()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 12f, 4f)); // 10 m above the eye at 4 m ahead: way over the 50 degree limit

            Scan(viewer, target);

            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.AboveOrBelowCone));
        }

        [Test]
        public void IgnoredFaction_Self_Invisible_AndNotScanned()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 3f));
            Faction faction = ScriptableObject.CreateInstance<Faction>();
            _owned.Add(faction);
            target.Faction = faction;

            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.NotScanned), "in a cone, before any scan");

            Scan(viewer, target);
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.Seen));

            viewer.IgnoreFaction(faction);
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.IgnoredFaction));
            viewer.StopIgnoringFaction(faction);

            viewer.Self = target;
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.Self));
            viewer.Self = null;

            target.Visibility = 0f;
            Assert.That(Explain(viewer, target).Verdict, Is.EqualTo(VisionVerdict.Invisible));
        }

        [Test]
        public void Summary_NamesTheVerdictFactorsAndPoints()
        {
            VisionViewer viewer = Viewer();
            _room.AddGlass(1.5f);
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 3f));
            Scan(viewer, target);

            string summary = Explain(viewer, target).Summary();

            Assert.That(summary, Does.Contain("Seen"));
            Assert.That(summary, Does.Contain("transmission 0.50"));
            Assert.That(summary, Does.Contain("[5]"));
            Assert.That(summary, Does.Contain("hop"));
        }

        // ---- debug lines -----------------------------------------------------------------------------------------------------------------

        [Test]
        public void DebugLines_AreDrawnOnlyWhenOn_AndColouredByResult()
        {
            VisionViewer viewer = Viewer();
            _room.AddCrate(2f, 1.2f);
            _room.AddHumanoid(new Vector3(0f, 0f, 3f));
            _room.Register();
            _world.Tick();

            Assert.That(VisionDebugDraw.Active, Is.False);
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.LineCount, Is.EqualTo(0), "off: nothing is recorded");

            viewer.DrawDebug = true;
            Assert.That(VisionDebugDraw.Active, Is.True);
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.SeenColor), Is.EqualTo(2), "head and chest");
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.BlockedColor), Is.EqualTo(4), "pelvis, both hands, feet");
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.MainConeColor), Is.GreaterThan(30));
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.PeripheralConeColor), Is.GreaterThan(30));

            viewer.DrawDebug = false;
            Assert.That(VisionDebugDraw.Active, Is.False);
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.LineCount, Is.EqualTo(0));

            VisionDebugDraw.Enabled = true;
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.LineCount, Is.GreaterThan(0), "the global toggle draws every viewer");
        }

        [Test]
        public void DebugLines_ThroughGlassAreYellow()
        {
            VisionViewer viewer = Viewer();
            _room.AddGlass(1.5f);
            _room.AddHumanoid(new Vector3(0f, 0f, 3f));
            _room.Register();
            _world.Tick();

            viewer.DrawDebug = true;
            VisionDebugDraw.Frame(_world);

            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.SeenColor), Is.EqualTo(0));
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.ThroughColor), Is.GreaterThanOrEqualTo(12), "two segments for each of the 6 points");
            viewer.DrawDebug = false;
            VisionDebugDraw.Frame(_world);
        }

        [Test]
        public void DebugViewerCount_FollowsEnableAndDisable()
        {
            VisionViewer viewer = Viewer();
            viewer.Register();
            int before = VisionViewer.DebugViewerCount;

            viewer.DrawDebug = true;
            Assert.That(VisionViewer.DebugViewerCount, Is.EqualTo(before + 1));
            viewer.DrawDebug = true;
            Assert.That(VisionViewer.DebugViewerCount, Is.EqualTo(before + 1), "setting it twice counts once");
            viewer.Unregister();
            Assert.That(VisionViewer.DebugViewerCount, Is.EqualTo(before));
            viewer.Register();
            Assert.That(VisionViewer.DebugViewerCount, Is.EqualTo(before + 1));
            viewer.DrawDebug = false;
            Assert.That(VisionViewer.DebugViewerCount, Is.EqualTo(before));
        }
    }
}
