using System.Collections.Generic;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Stealth zones as a clarity factor (design 7.0, "Stealth zones as built"): the volume test, the per-point factor and its weighted average,
    /// overlaps and priority, the faction mask, the minimum distance, the viewer inside the same zone, zones that move, Explain, debug lines and
    /// the allocation-free steady state. Rooms come from <see cref="VisionTestRoom"/> (viewer at the origin looking +Z, eye 1.6 m, default
    /// cones, full clarity to 2 m, light off). The humanoid: head 2 (1.7 m), chest 2 (1.3 m), pelvis 1 (0.95 m), hands 0.5 each (0.9 m), feet 1 (0.1 m).
    /// </summary>
    public class VisionStealthZoneTests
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

        private VisionViewer Viewer(float z = 0f) => _room.AddViewer(new Vector3(0f, 0f, z), 0f, _profile, "Viewer " + z);

        private Faction NewFaction()
        {
            var faction = ScriptableObject.CreateInstance<Faction>();
            _owned.Add(faction);
            return faction;
        }

        /// <summary>Registers everything, ticks once (the clock moves a little) and returns the viewer's view of the target.</summary>
        private VisibleTarget Scan(VisionViewer viewer, VisionTarget target)
        {
            _room.Register();
            _world.AdvanceManualTime(0.05f);
            _world.Tick();
            _world.Collect();
            viewer.TryGetVisible(target, out VisibleTarget seen);
            return seen;
        }

        /// <summary>Clarity of the same humanoid at <paramref name="position"/> in a bare room far away (nothing hides it).</summary>
        private float BareClarity(Vector3 position)
        {
            VisionTestRoom bare = VisionTestRoom.Build(new Vector3(500f, 0f, 0f));
            try
            {
                VisionViewer viewer = bare.AddViewer(Vector3.zero, 0f, _profile);
                VisionTarget target = bare.AddHumanoid(position);
                bare.Register();
                _world.AdvanceManualTime(0.05f);
                _world.Tick();
                _world.Collect();
                return viewer.TryGetVisible(target, out VisibleTarget seen) ? seen.Clarity : 0f;
            }
            finally
            {
                bare.Dispose();
            }
        }

        private static readonly Vector3 Far = new(0f, 0f, 5f);

        // ---- the volume ------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Contains_BoxWithRotationAndScale_IsAnalytic()
        {
            StealthZone zone = _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(1f, 2f, 6f), 0.3f, new Vector3(0f, 90f, 0f));
            zone.transform.localScale = new Vector3(1f, 1f, 2f); // local z 6 m x 2 = 12 m, now along world x

            Assert.That(zone.Contains(new Vector3(5.9f, 1f, 5f)), Is.True, "inside along the rotated, scaled long axis");
            Assert.That(zone.Contains(new Vector3(6.1f, 1f, 5f)), Is.False);
            Assert.That(zone.Contains(new Vector3(0f, 1f, 5.6f)), Is.False, "the narrow side is x 1 m local = z in world");
            Assert.That(zone.Contains(new Vector3(0f, 1f, 5.4f)), Is.True);
            Assert.That(zone.Contains(new Vector3(0f, 2.1f, 5f)), Is.False, "above");
            Assert.That(zone.WorldBounds.size.x, Is.EqualTo(12f).Within(1e-3f));
        }

        [Test]
        public void Contains_Sphere_UsesTheLargestScaleAxis()
        {
            StealthZone zone = _room.AddStealthSphere(new Vector3(0f, 1f, 5f), 1f);
            zone.transform.localScale = new Vector3(1f, 2f, 1f);

            Assert.That(zone.Contains(new Vector3(1.9f, 1f, 5f)), Is.True);
            Assert.That(zone.Contains(new Vector3(2.1f, 1f, 5f)), Is.False);
            Assert.That(zone.Contains(new Vector3(0f, 1f, 5f)), Is.True);
        }

        [Test]
        public void DebugLines_SphereWithUnevenScale_IsDrawnAsTheSphereContainsTests()
        {
            VisionViewer viewer = Viewer();
            StealthZone zone = _room.AddStealthSphere(new Vector3(0f, 1f, 5f), 1f, 0.55f);
            zone.transform.localScale = new Vector3(1f, 2f, 1f);
            _room.Register();
            _world.Tick();

            viewer.DrawDebug = true;
            VisionDebugDraw.Frame(_world);
            viewer.DrawDebug = false;
            Assert.That(VisionDebugDraw.DistanceRange(VisionDebugDraw.ZoneColor(0.55f), zone.transform.position, out float min, out float max), Is.True);
            Assert.That(min, Is.EqualTo(2f).Within(1e-3f), "every ring point at the radius Contains uses (1 x the largest scale axis 2), not an ellipsoid");
            Assert.That(max, Is.EqualTo(2f).Within(1e-3f));
            Assert.That(zone.Contains(zone.transform.position + new Vector3(1.9f, 0f, 0f)), Is.True);
            VisionDebugDraw.Frame(_world);
        }

        [Test]
        public void FactionList_EmptySlotsCountAsEmpty_AndFactionsAreComparedByReference()
        {
            Faction thieves = NewFaction();
            Faction guards = NewFaction();
            StealthZone zone = _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(2f, 2f, 2f), 0.3f);
            var list = (List<Faction>)zone.AffectsFactions;

            list.Add(null); // a slot added in the inspector and not filled yet
            Assert.That(zone.Affects(thieves), Is.True, "only empty slots = every faction, as an empty list");
            Assert.That(zone.Affects(null), Is.True);

            zone.AddAffectedFaction(thieves);
            Assert.That(zone.Affects(thieves), Is.True);
            Assert.That(zone.Affects(guards), Is.False, "the empty slot does not widen the list");
            Assert.That(zone.Affects(null), Is.False, "a target without a faction is not in the list");

            // A destroyed faction frees its id for the next one: the zone must not start hiding the newcomer.
            zone.ClearAffectedFactions();
            Faction gone = NewFaction();
            _ = gone.Id;
            zone.AddAffectedFaction(thieves);
            zone.AddAffectedFaction(gone);
            Assert.That(zone.Affects(gone), Is.True);
            Object.DestroyImmediate(gone);
            Faction newcomer = NewFaction();
            _ = newcomer.Id;
            Assert.That(zone.Affects(newcomer), Is.False);
        }

        [Test]
        public void CopyFromCollider_TakesBoxAndSphereShapes_NoPhysicsNeeded()
        {
            var go = new GameObject("Zone");
            go.transform.SetParent(_room.Root, false);
            go.transform.localPosition = new Vector3(0f, 0f, 5f);
            var box = go.AddComponent<BoxCollider>();
            box.center = new Vector3(0f, 1f, 0f);
            box.size = new Vector3(2f, 2f, 4f);
            box.enabled = false; // never read
            StealthZone zone = go.AddComponent<StealthZone>();

            Assert.That(zone.CopyFromCollider(), Is.True);
            Assert.That(zone.Shape, Is.EqualTo(StealthZoneShape.Box));
            Assert.That(zone.Contains(new Vector3(0f, 1f, 6.9f)), Is.True);
            Assert.That(zone.Contains(new Vector3(0f, 1f, 7.1f)), Is.False);

            Object.DestroyImmediate(box);
            var sphere = go.AddComponent<SphereCollider>();
            sphere.center = new Vector3(0f, 1f, 0f);
            sphere.radius = 0.5f;
            Assert.That(zone.CopyFromCollider(), Is.True);
            Assert.That(zone.Shape, Is.EqualTo(StealthZoneShape.Sphere));
            Assert.That(zone.Contains(new Vector3(0f, 1.4f, 5f)), Is.True);
            Assert.That(zone.Contains(new Vector3(0f, 1.6f, 5f)), Is.False);
        }

        // ---- the factor ------------------------------------------------------------------------------------------------------------------

        [Test]
        public void FullyInsideGrass_ClarityIsTheFactorOfTheClearOne()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(4f, 3f, 4f), 0.3f);

            VisibleTarget seen = Scan(viewer, target);
            float clear = BareClarity(Far);

            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
            Assert.That(seen.Clarity / clear, Is.EqualTo(0.3f).Within(0.005f));
        }

        [Test]
        public void HeadOutOfTheGrass_IsOnlyPartlyHidden_ByTheWeightsOfThePointsInside()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            _room.AddStealthBox(new Vector3(0f, 0.55f, 5f), new Vector3(4f, 1.3f, 4f), 0.3f); // top at 1.2 m: pelvis, hands, feet inside; chest and head out

            VisibleTarget seen = Scan(viewer, target);
            float clear = BareClarity(Far);

            float expected = (3f * 0.3f + 4f * 1f) / 7f;
            Assert.That(seen.Factors.StealthZone, Is.EqualTo(expected).Within(1e-4f));
            Assert.That(seen.Clarity / clear, Is.EqualTo(expected).Within(0.005f));
        }

        [Test]
        public void OnlyTheFeetInTheGrass_BarelyHides()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            _room.AddStealthBox(new Vector3(0f, 0.15f, 5f), new Vector3(4f, 0.5f, 4f), 0f); // top at 0.4 m: only the feet (weight 1 of 7)

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Factors.StealthZone, Is.EqualTo(6f / 7f).Within(1e-4f));
        }

        [Test]
        public void OverlappingZones_TheLowestFactorWins()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(4f, 3f, 4f), 0.5f, null, "Light grass");
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(2f, 3f, 2f), 0.2f, null, "Dense bush");
            _room.AddStealthSphere(new Vector3(0f, 1f, 5f), 3f, 0.8f, "Mist");

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Factors.StealthZone, Is.EqualTo(0.2f).Within(1e-4f), "not the product, not the average");
        }

        [Test]
        public void HigherPriority_WinsBeforeTheLowerFactor()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(6f, 3f, 6f), 0.2f, null, "Deep grass");
            StealthZone path = _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(1.5f, 3f, 6f), 1f, null, "Cleared path");
            path.Priority = 1;

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f), "the path overrides the grass");
        }

        [Test]
        public void RotatedBox_HidesWhatIsInsideItsRotatedVolume()
        {
            VisionViewer viewer = Viewer();
            VisionTarget inside = _room.AddHumanoid(new Vector3(2f, 0f, 5f), "Inside");
            VisionTarget outside = _room.AddHumanoid(new Vector3(0f, 0f, 7f), "Outside");
            // 1 m x 6 m on the floor plan, turned 90 degrees: spans x -3..3 and z 4.5..5.5 (unrotated it would cover z 2..8 at x -0.5..0.5).
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(1f, 3f, 6f), 0.3f, new Vector3(0f, 90f, 0f));

            Scan(viewer, inside);
            viewer.TryGetVisible(inside, out VisibleTarget a);
            viewer.TryGetVisible(outside, out VisibleTarget b);

            Assert.That(a.Visible && b.Visible, Is.True);
            Assert.That(a.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
            Assert.That(b.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f));
        }

        [Test]
        public void FactionMask_HidesOnlyTheListedFactions_EmptyHidesAll()
        {
            VisionViewer viewer = Viewer();
            Faction thieves = NewFaction();
            Faction guards = NewFaction();
            VisionTarget thief = _room.AddHumanoid(new Vector3(-1.5f, 0f, 5f), "Thief");
            VisionTarget guard = _room.AddHumanoid(new Vector3(1.5f, 0f, 5f), "Guard");
            thief.Faction = thieves;
            guard.Faction = guards;
            StealthZone zone = _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(8f, 3f, 4f), 0.3f);

            Scan(viewer, thief);
            viewer.TryGetVisible(thief, out VisibleTarget a);
            viewer.TryGetVisible(guard, out VisibleTarget b);
            Assert.That(a.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f), "empty mask = every faction");
            Assert.That(b.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));

            zone.AddAffectedFaction(thieves);
            Scan(viewer, thief);
            viewer.TryGetVisible(thief, out a);
            viewer.TryGetVisible(guard, out b);
            Assert.That(a.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f), "the listed faction is hidden");
            Assert.That(b.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f), "the other one is not");

            zone.ClearAffectedFactions();
            Scan(viewer, thief);
            viewer.TryGetVisible(guard, out b);
            Assert.That(b.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f), "back to all");
        }

        [Test]
        public void MinDistance_CloseUpTheGrassDoesNotHide()
        {
            VisionViewer viewer = Viewer();
            VisionTarget near = _room.AddHumanoid(new Vector3(-1f, 0f, 1f), "Near");
            VisionTarget far = _room.AddHumanoid(new Vector3(1f, 0f, 5f), "Far");
            // One zone over both (z 0.5..7.5: the eye at the origin is outside). Every point of the near one is within 2.5 m of the eye (feet: 1.8 m).
            _room.AddStealthBox(new Vector3(0f, 1f, 4f), new Vector3(6f, 3f, 7f), 0.3f, null, "Grass", 2.5f);

            Scan(viewer, near);
            viewer.TryGetVisible(near, out VisibleTarget a);
            viewer.TryGetVisible(far, out VisibleTarget b);

            Assert.That(a.Visible, Is.True);
            Assert.That(a.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f), "right next to someone the bush does not hide you");
            Assert.That(b.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
        }

        [Test]
        public void MinDistance_DefaultIsOneAndAHalfMetres_AndCountsPerPoint()
        {
            StealthZone zone = _room.AddStealthBox(new Vector3(0f, 1f, 4f), new Vector3(6f, 3f, 7f));
            Assert.That(zone.MinDistance, Is.EqualTo(1.5f));

            // At 1 m in front the head, chest and pelvis are closer than 1.5 m, the feet (1.8 m away, 1.5 m below the eye) are not.
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 1f));
            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Factors.StealthZone, Is.EqualTo((6f + 0.3f) / 7f).Within(1e-3f));
        }

        [Test]
        public void ViewerInsideTheSameZone_IgnoresIt_ByDefault()
        {
            // The zone covers z 3..8. Viewer A stands outside it; viewer B stands inside (eye at 1.6 m is within its 3 m height) and both look at a target in it.
            _room.AddStealthBox(new Vector3(0f, 1.5f, 5.5f), new Vector3(8f, 3f, 5f), 0.3f);
            VisionViewer outsider = Viewer(0f);
            VisionViewer insider = Viewer(4f);
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 7f));

            Scan(outsider, target);
            outsider.TryGetVisible(target, out VisibleTarget fromOutside);
            insider.TryGetVisible(target, out VisibleTarget fromInside);

            Assert.That(insider.IgnoreOwnStealthZones, Is.True, "default on");
            Assert.That(fromOutside.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
            Assert.That(fromInside.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f), "two people in the same bush see each other");

            insider.IgnoreOwnStealthZones = false;
            Scan(outsider, target);
            insider.TryGetVisible(target, out fromInside);
            Assert.That(fromInside.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f), "the rule is off: the zone hides from the viewer inside too");
        }

        [Test]
        public void ViewerInsideOneZone_StillSeesThroughAnotherOne()
        {
            _room.AddStealthBox(new Vector3(0f, 1.5f, 4f), new Vector3(8f, 3f, 3f), 0.5f, null, "Viewer bush"); // z 2.5..5.5 around the insider
            _room.AddStealthBox(new Vector3(0f, 1.5f, 8f), new Vector3(8f, 3f, 3f), 0.4f, null, "Target bush"); // z 6.5..9.5 around the target
            VisionViewer insider = Viewer(4f);
            VisionTarget target = _room.AddHumanoid(new Vector3(0f, 0f, 8f));

            VisibleTarget seen = Scan(insider, target);

            Assert.That(seen.Factors.StealthZone, Is.EqualTo(0.4f).Within(1e-4f), "only the zone the viewer is in is ignored");
        }

        [Test]
        public void ZoneMoved_UpdatesTheNextScan()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            StealthZone zone = _room.AddStealthBox(new Vector3(20f, 1f, 5f), new Vector3(4f, 3f, 4f), 0.3f);

            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f), "the zone is elsewhere");

            zone.transform.localPosition = new Vector3(0f, 1f, 5f);
            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f), "moved over the target");

            zone.transform.localRotation = Quaternion.Euler(0f, 0f, 0f);
            zone.Size = new Vector3(1f, 3f, 1f);
            zone.transform.localPosition = new Vector3(3f, 1f, 5f);
            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f), "moved and shrunk away");

            zone.Factor = 0.1f;
            zone.transform.localPosition = new Vector3(0f, 1f, 5f);
            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(0.1f).Within(1e-4f), "a changed factor counts at once");
        }

        [Test]
        public void TargetWalksIn_AndOut_Updates()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(new Vector3(-4f, 0f, 5f));
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(4f, 3f, 4f), 0.3f);

            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f));
            target.transform.position = new Vector3(0f, 0f, 5f);
            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
            target.transform.position = new Vector3(-1f, 0f, 5f);
            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
        }

        [Test]
        public void DisabledZone_StopsHiding()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            StealthZone zone = _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(4f, 3f, 4f), 0.3f);

            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
            _room.Zones.Remove(zone); // the room would register it again
            zone.Unregister();
            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f));
            _room.Zones.Add(zone);
            Assert.That(Scan(viewer, target).Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
        }

        [Test]
        public void Evaluate_CountsZones_AndTheEyeInsideIgnoresThem()
        {
            VisionTarget target = _room.AddHumanoid(Far);
            _room.AddStealthBox(new Vector3(0f, 1f, 3f), new Vector3(4f, 3f, 6f), 0.3f); // z 0..6: the eye at the origin is on the edge, so move it
            _room.Register();
            Vector3 outsideEye = new(0f, 1.6f, -3f);
            Vector3 insideEye = new(0f, 1.6f, 1f);

            _world.Evaluate(outsideEye, Quaternion.identity, _profile, target, out VisibleTarget hidden);
            _world.Evaluate(insideEye, Quaternion.identity, _profile, target, out VisibleTarget same);
            _world.Evaluate(insideEye, Quaternion.identity, _profile, target, out VisibleTarget notIgnored, null, false);

            Assert.That(hidden.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
            Assert.That(same.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(notIgnored.Factors.StealthZone, Is.EqualTo(0.3f).Within(1e-4f));
        }

        [Test]
        public void NoZones_FactorIsOne()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);

            VisibleTarget seen = Scan(viewer, target);

            Assert.That(seen.Factors.StealthZone, Is.EqualTo(1f));
        }

        // ---- debugging -------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Explain_ListsTheZonesOfEveryPointWithTheirState()
        {
            VisionViewer viewer = Viewer();
            VisionTarget target = _room.AddHumanoid(Far);
            StealthZone light = _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(4f, 3f, 4f), 0.5f, null, "Light grass");
            StealthZone dense = _room.AddStealthBox(new Vector3(0f, 0.55f, 5f), new Vector3(4f, 1.3f, 4f), 0.2f, null, "Dense bush"); // top at 1.2 m
            Scan(viewer, target);

            VisionExplanation x = _world.Explain(viewer, target);

            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Factors.StealthZone, Is.EqualTo((3f * 0.2f + 4f * 0.5f) / 7f).Within(1e-4f));
            VisionPointExplanation head = x.Points[0];
            Assert.That(head.StealthZones, Has.Length.EqualTo(1), "the head is above the bush");
            Assert.That(head.StealthZones[0].Zone, Is.SameAs(light));
            Assert.That(head.StealthZones[0].State, Is.EqualTo(StealthZoneState.Applies));
            Assert.That(head.Stealth, Is.EqualTo(0.5f).Within(1e-4f));
            VisionPointExplanation pelvis = x.Points[2];
            Assert.That(pelvis.StealthZones, Has.Length.EqualTo(2));
            Assert.That(pelvis.StealthZones[0].Zone, Is.SameAs(dense), "best first: the lowest factor");
            Assert.That(pelvis.StealthZones[0].State, Is.EqualTo(StealthZoneState.Applies));
            Assert.That(pelvis.StealthZones[1].State, Is.EqualTo(StealthZoneState.Overlapped));
            Assert.That(pelvis.Stealth, Is.EqualTo(0.2f).Within(1e-4f));
            string summary = x.Summary();
            Assert.That(summary, Does.Contain("stealth 0.2"));
            Assert.That(summary, Does.Contain("Dense bush Applies"));
            Assert.That(summary, Does.Contain("Light grass Overlapped"));
        }

        [Test]
        public void Explain_TooClose_And_ViewerInside_AreNamed()
        {
            StealthZone zone = _room.AddStealthBox(new Vector3(0f, 1.5f, 3f), new Vector3(8f, 3f, 10f), 0.3f, null, "Grass", 2.5f);
            VisionViewer viewer = Viewer(0f); // inside the zone (z -2..8)
            VisionTarget near = _room.AddHumanoid(new Vector3(0f, 0f, 1f), "Near");
            Scan(viewer, near);

            VisionExplanation inside = _world.Explain(viewer, near);
            Assert.That(inside.Points[0].StealthZones[0].State, Is.EqualTo(StealthZoneState.TooClose), "the minimum distance is checked first");

            VisionTarget far = _room.AddHumanoid(new Vector3(0f, 0f, 6f), "Far");
            Scan(viewer, far);
            VisionExplanation farExplanation = _world.Explain(viewer, far);
            Assert.That(farExplanation.Points[0].StealthZones[0].Zone, Is.SameAs(zone));
            Assert.That(farExplanation.Points[0].StealthZones[0].State, Is.EqualTo(StealthZoneState.ViewerInside));
            Assert.That(farExplanation.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f));
        }

        [Test]
        public void Explain_FifthOverlappingZone_IsNotRemembered_LikeTheScan()
        {
            // Four zones around the viewer and the target (all ignored: the viewer is inside them), a fifth, weaker one around the target only.
            // A point remembers the best 4, so the scan never reaches the fifth: Explain must not claim it applies.
            VisionViewer viewer = Viewer(0f);
            VisionTarget target = _room.AddHumanoid(Far, "Target");
            for (int i = 0; i < StealthZone.MaxZonesPerPoint; i++)
                _room.AddStealthBox(new Vector3(0f, 1.5f, 2.5f), new Vector3(4f, 3f, 8f), 0.1f + i * 0.1f, null, "Around both " + i).Priority = 1;
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(2f, 3f, 2f), 0.5f, null, "Fifth");

            VisibleTarget seen = Scan(viewer, target);
            Assert.That(seen.Factors.StealthZone, Is.EqualTo(1f).Within(1e-4f));

            VisionExplanation explanation = _world.Explain(viewer, target);
            VisionPointExplanation head = explanation.Points[0];
            Assert.That(head.StealthZones.Length, Is.EqualTo(5));
            Assert.That(head.StealthZones[4].Zone.name, Is.EqualTo("Fifth"));
            Assert.That(head.StealthZones[4].State, Is.EqualTo(StealthZoneState.Overlapped));
            Assert.That(head.Stealth, Is.EqualTo(1f).Within(1e-4f), "the same factor as the scan");
        }

        [Test]
        public void DebugLines_DrawTheZones_TintedByFactor()
        {
            VisionViewer viewer = Viewer();
            _room.AddHumanoid(Far);
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(4f, 3f, 4f), 0.3f);
            _room.AddStealthSphere(new Vector3(5f, 1f, 5f), 1f, 0.8f);
            _room.Register();
            _world.Tick();

            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.LineCount, Is.EqualTo(0), "debug lines off: nothing, zones included");

            viewer.DrawDebug = true;
            VisionDebugDraw.Frame(_world);
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.ZoneColor(0.3f)), Is.EqualTo(12), "a wire box");
            Assert.That(VisionDebugDraw.CountLines(VisionDebugDraw.ZoneColor(0.8f)), Is.EqualTo(3 * 32), "three rings");
            Assert.That(VisionDebugDraw.ZoneColor(0.3f), Is.Not.EqualTo(VisionDebugDraw.ZoneColor(0.8f)));

            viewer.DrawDebug = false;
            VisionDebugDraw.Frame(_world);
        }

        // ---- no garbage ------------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Targets walking through overlapping zones, a zone moving now and then, viewers in and out of them, the synchronous query: after
        /// warm-up (the per-target caches made) the stealth step allocates nothing.
        /// </summary>
        [Test]
        public void Churn_StealthZones_AllocateNoManagedMemory_AfterWarmUp()
        {
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 3; i++)
                viewers.Add(_room.AddViewer(new Vector3(i * 2f - 2f, 0f, 0f), 0f, _profile, "Viewer " + i));
            var targets = new List<VisionTarget>();
            Faction faction = NewFaction();
            for (int i = 0; i < 8; i++)
            {
                VisionTarget target = _room.AddHumanoid(new Vector3(i - 4f, 0f, 5f), "Target " + i);
                if (i % 2 == 0)
                    target.Faction = faction;
                targets.Add(target);
            }

            StealthZone moving = _room.AddStealthBox(new Vector3(0f, 1f, 6f), new Vector3(5f, 3f, 4f), 0.3f, null, "A");
            _room.AddStealthBox(new Vector3(-3f, 0.6f, 5f), new Vector3(4f, 1.2f, 4f), 0.2f, new Vector3(0f, 30f, 0f), "B");
            _room.AddStealthSphere(new Vector3(3f, 1f, 6f), 2.5f, 0.5f, "C");
            _room.AddStealthBox(new Vector3(0f, 1f, 5f), new Vector3(2f, 3f, 8f), 1f, null, "Path").Priority = 1;
            _room.Zones[1].AddAffectedFaction(faction);
            _room.Register();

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

                    if (frame % 20 == 0)
                        moving.transform.position += new Vector3(frame / 20 % 2 == 0 ? 0.5f : -0.5f, 0f, 0f);
                    _world.AdvanceManualTime(0.05f);
                    long before = gc.CurrentValue;
                    _world.Tick();
                    _world.Collect();
                    _world.Evaluate(new Vector3(0f, 1.6f, 0f), Quaternion.identity, _profile, targets[3], out _);
                    allocated += gc.CurrentValue - before;
                }
            }

            for (int t = 0; t < targets.Count; t++)
                targets[t].transform.position = new Vector3(t * 0.4f - 1.4f, 0f, 2.5f + t * 0.2f);
            for (int i = 0; i < 6; i++)
            {
                _world.AdvanceManualTime(0.2f);
                _world.Tick();
                _world.Collect();
                _world.Evaluate(new Vector3(0f, 1.6f, 0f), Quaternion.identity, _profile, targets[3], out _);
            }

            Frames(200);

            long quietest = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                allocated = 0;
                Frames(60);
                windows.Append(allocated).Append(' ');
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(quietest, Is.LessThan(128), $"no managed allocation in the stealth step (bytes per window of 60 ticks: {windows})");
        }
    }
}
