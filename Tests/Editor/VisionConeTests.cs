using System.Collections.Generic;
using System.Linq;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Vision step 1 (design 7.0): the cone test of every viewer x target point, the registries, the scan interval and the allocations.
    /// A viewer at the origin looks along +Z with the profile below: main cone 40 degrees / 20 m, peripheral 90 degrees / 10 m,
    /// 30 degrees up and 40 degrees down. Everything made is destroyed after each test.
    /// </summary>
    public class VisionConeTests
    {
        private readonly List<Object> _owned = new();
        private readonly List<VisionViewer> _viewers = new();
        private readonly List<VisionTarget> _targets = new();
        private readonly List<VisionCandidate> _results = new();
        private VisionWorld _world;
        private VisionConeProfile _profile;

        [SetUp]
        public void SetUp()
        {
            _profile = Own(VisionConeProfile.Create(40f, 20f, 90f, 10f, 30f, 40f));
            _world = new GameObject("Vision World (test)").AddComponent<VisionWorld>();
            _world.Mode = VisionWorld.ScanMode.Immediate;
            _world.MakeCurrent();
            _world.SetManualTime(0f); // tests never read real time
        }

        [TearDown]
        public void DestroyAll()
        {
            // Edit mode: OnDisable does not run, so everything registered is removed here.
            foreach (VisionViewer viewer in _viewers)
            {
                if (viewer != null)
                    viewer.Unregister();
            }

            foreach (VisionTarget target in _targets)
            {
                if (target != null)
                    target.Unregister();
            }

            _viewers.Clear();
            _targets.Clear();
            _world.ReleaseBuffers();
            _owned.Add(_world.gameObject);
            _world = null;
            foreach (Object owned in _owned)
            {
                if (owned != null)
                    Object.DestroyImmediate(owned);
            }

            _owned.Clear();
        }

        private T Own<T>(T obj) where T : Object
        {
            _owned.Add(obj is Component component ? component.gameObject : obj);
            return obj;
        }

        /// <summary>A registered viewer at <paramref name="position"/>, rotated by <paramref name="rotation"/>, scanning on every tick.</summary>
        private VisionViewer AddViewer(Vector3 position = default, Quaternion? rotation = null, VisionConeProfile profile = null)
        {
            var viewer = Own(new GameObject("Viewer (test)").AddComponent<VisionViewer>());
            viewer.transform.SetPositionAndRotation(position, rotation ?? Quaternion.identity);
            viewer.Profile = profile != null ? profile : _profile;
            viewer.ScanInterval = 0f;
            viewer.Register();
            _viewers.Add(viewer);
            return viewer;
        }

        private VisionTarget AddTarget(Vector3 position, Faction faction = null)
        {
            var target = Own(new GameObject("Target (test)").AddComponent<VisionTarget>());
            target.transform.position = position;
            target.Faction = faction;
            target.Register();
            _targets.Add(target);
            return target;
        }

        private Faction NewFaction() => Own(ScriptableObject.CreateInstance<Faction>());

        /// <summary>A point <paramref name="distance"/> metres away from the origin, <paramref name="yaw"/> degrees right of +Z and <paramref name="pitch"/> degrees up.</summary>
        private static Vector3 Polar(float yaw, float pitch, float distance) => Quaternion.Euler(-pitch, yaw, 0f) * Vector3.forward * distance;

        /// <summary>Ticks the world and returns the viewer's candidates.</summary>
        private List<VisionCandidate> Scan(VisionViewer viewer)
        {
            _world.Tick();
            Assert.That(_world.CopyCandidates(viewer, _results), Is.True, "the viewer was not scanned");
            return _results;
        }

        private VisionCone ConeOf(VisionViewer viewer, VisionTarget target)
        {
            foreach (VisionCandidate candidate in Scan(viewer))
            {
                if (_world.GetTarget(candidate.Target) == target)
                    return candidate.Cone;
            }

            return VisionCone.None;
        }

        // ---- main cone -----------------------------------------------------------------------------------------------------------------

        [Test]
        public void MainCone_TargetStraightAhead_IsMain_WithDistanceAndZeroAngle()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));

            List<VisionCandidate> candidates = Scan(viewer);

            Assert.That(candidates.Count, Is.EqualTo(1));
            VisionCandidate c = candidates[0];
            Assert.That(c.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(c.Distance, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(c.Angle, Is.EqualTo(0f).Within(1e-2f));
            Assert.That(_world.GetViewer(c.Viewer), Is.SameAs(viewer));
            Assert.That(_world.GetTarget(c.Target), Is.SameAs(target));
            Assert.That(c.Point, Is.EqualTo(0));
            Assert.That(target.PointCount, Is.EqualTo(1));
            Assert.That(target.TotalWeight, Is.EqualTo(1f));
            Assert.That((Vector3)c.Position, Is.EqualTo(new Vector3(0f, 0f, 10f)));
        }

        [Test]
        public void MainCone_InsideTheHalfAngle_IsMain_WithTheAngleReported()
        {
            VisionViewer viewer = AddViewer();
            AddTarget(Polar(35f, 0f, 12f));

            VisionCandidate c = Scan(viewer)[0];

            Assert.That(c.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(c.Angle, Is.EqualTo(35f).Within(0.01f));
            Assert.That(c.Distance, Is.EqualTo(12f).Within(1e-3f));
        }

        [Test]
        public void MainCone_AngleIsThreeDimensional()
        {
            VisionViewer viewer = AddViewer();
            AddTarget(Polar(30f, 20f, 10f));
            float expected = Mathf.Acos(Mathf.Cos(30f * Mathf.Deg2Rad) * Mathf.Cos(20f * Mathf.Deg2Rad)) * Mathf.Rad2Deg;

            VisionCandidate c = Scan(viewer)[0];

            Assert.That(c.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(c.Angle, Is.EqualTo(expected).Within(0.01f));
        }

        [Test]
        public void MainCone_FollowsTheViewersRotation()
        {
            VisionViewer viewer = AddViewer(new Vector3(5f, 0f, 5f), Quaternion.Euler(0f, 90f, 0f)); // looks along +X
            VisionTarget ahead = AddTarget(new Vector3(15f, 0f, 5f));
            VisionTarget behind = AddTarget(new Vector3(-5f, 0f, 5f));

            Assert.That(ConeOf(viewer, ahead), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(viewer, behind), Is.EqualTo(VisionCone.None));
        }

        [Test]
        public void MainCone_UsesTheEyeTransform_NotTheViewerObject()
        {
            VisionViewer viewer = AddViewer();
            Transform eye = Own(new GameObject("Eye (test)")).transform;
            eye.SetPositionAndRotation(new Vector3(0f, 0f, 30f), Quaternion.Euler(0f, 180f, 0f)); // far away, looking back at the origin
            viewer.Eye = eye;
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 20f));

            VisionCandidate c = Scan(viewer)[0];

            Assert.That(_world.GetTarget(c.Target), Is.SameAs(target));
            Assert.That(c.Distance, Is.EqualTo(10f).Within(1e-3f));
            Assert.That(c.Cone, Is.EqualTo(VisionCone.Main));
        }

        // ---- peripheral cone -----------------------------------------------------------------------------------------------------------

        [Test]
        public void Peripheral_OutsideTheMainAngle_InsideThePeripheralCone_IsPeripheral()
        {
            VisionViewer viewer = AddViewer();
            AddTarget(Polar(70f, 0f, 8f));

            VisionCandidate c = Scan(viewer)[0];

            Assert.That(c.Cone, Is.EqualTo(VisionCone.Peripheral));
            Assert.That(c.Angle, Is.EqualTo(70f).Within(0.01f));
        }

        [Test]
        public void Peripheral_BeyondThePeripheralRadius_IsNotSeen()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Polar(70f, 0f, 15f)); // inside the main radius, outside the main angle

            Assert.That(ConeOf(viewer, target), Is.EqualTo(VisionCone.None));
        }

        [Test]
        public void Peripheral_InTheMainAngleButBeyondTheMainRadius_IsPeripheral()
        {
            VisionConeProfile shortMain = Own(VisionConeProfile.Create(40f, 6f, 90f, 12f, 30f, 40f));
            VisionViewer viewer = AddViewer(profile: shortMain);
            VisionTarget near = AddTarget(Polar(0f, 0f, 5f));
            VisionTarget mid = AddTarget(Polar(0f, 0f, 9f));
            VisionTarget far = AddTarget(Polar(0f, 0f, 14f));

            Assert.That(ConeOf(viewer, near), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(viewer, mid), Is.EqualTo(VisionCone.Peripheral));
            Assert.That(ConeOf(viewer, far), Is.EqualTo(VisionCone.None));
        }

        [Test]
        public void Profile_PeripheralFactor_DefaultsToZeroPointFour()
        {
            Assert.That(VisionConeProfile.DefaultPeripheralFactor, Is.EqualTo(0.4f));
            Assert.That(Own(ScriptableObject.CreateInstance<VisionConeProfile>()).PeripheralFactor, Is.EqualTo(0.4f));
            Assert.That(VisionConeProfile.Create().PeripheralFactor, Is.EqualTo(0.4f));
        }

        // ---- not seen ------------------------------------------------------------------------------------------------------------------

        [TestCase(180f)]
        [TestCase(120f)]
        [TestCase(95f)]
        public void Behind_OutsideBothCones_IsNotSeen(float yaw)
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Polar(yaw, 0f, 5f));

            Assert.That(ConeOf(viewer, target), Is.EqualTo(VisionCone.None));
        }

        [Test]
        public void OutOfRange_BeyondTheLargerRadius_IsNotSeen()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget inside = AddTarget(new Vector3(0f, 0f, 19f));
            VisionTarget outside = AddTarget(new Vector3(0f, 0f, 21f));

            Scan(viewer);

            Assert.That(ConeOf(viewer, inside), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(viewer, outside), Is.EqualTo(VisionCone.None));
        }

        [Test]
        public void TargetAtTheEye_CountsAsStraightAhead()
        {
            VisionViewer viewer = AddViewer();
            AddTarget(Vector3.zero);

            VisionCandidate c = Scan(viewer)[0];

            Assert.That(c.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(c.Distance, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(c.Angle, Is.EqualTo(0f).Within(1e-2f));
        }

        [Test]
        public void FullCircleCone_SeesBehind()
        {
            VisionConeProfile around = Own(VisionConeProfile.Create(180f, 20f, 180f, 10f, 90f, 90f));
            VisionViewer viewer = AddViewer(profile: around);
            VisionTarget behind = AddTarget(Polar(180f, 0f, 5f));
            VisionTarget above = AddTarget(Polar(0f, 90f, 5f));
            VisionTarget below = AddTarget(Polar(0f, -90f, 5f));

            Assert.That(ConeOf(viewer, behind), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(viewer, above), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(viewer, below), Is.EqualTo(VisionCone.Main));
        }

        // ---- vertical limits -----------------------------------------------------------------------------------------------------------

        [TestCase(20f, true)]
        [TestCase(28f, true)]
        [TestCase(33f, false)]
        [TestCase(60f, false)]
        [TestCase(-30f, true)]
        [TestCase(-38f, true)]
        [TestCase(-43f, false)]
        [TestCase(-70f, false)]
        public void VerticalLimits_UpAndDown_ArePitchFromTheEyeHorizon(float pitch, bool seen)
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Polar(0f, pitch, 10f));

            Assert.That(ConeOf(viewer, target), Is.EqualTo(seen ? VisionCone.Main : VisionCone.None));
        }

        [Test]
        public void VerticalLimits_AlsoApplyToThePeripheralCone()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget level = AddTarget(Polar(70f, 0f, 8f));
            VisionTarget high = AddTarget(Polar(70f, 45f, 8f)); // 3D angle ~ 76, but 45 degrees up is above the 30 limit

            Assert.That(ConeOf(viewer, level), Is.EqualTo(VisionCone.Peripheral));
            Assert.That(ConeOf(viewer, high), Is.EqualTo(VisionCone.None));
        }

        [Test]
        public void VerticalLimits_AreRelativeToTheEye_NotToTheWorld()
        {
            // The eye looks 50 degrees up, above the 30 degree up limit measured from the world horizon.
            VisionViewer viewer = AddViewer(default, Quaternion.Euler(-50f, 0f, 0f));
            VisionTarget alongTheGaze = AddTarget(Polar(0f, 50f, 10f));
            VisionTarget worldLevel = AddTarget(Polar(0f, 0f, 10f)); // 50 degrees below the gaze: past the 40 degree down limit
            VisionTarget slightlyBelowGaze = AddTarget(Polar(0f, 30f, 10f)); // 20 degrees below the gaze

            Assert.That(ConeOf(viewer, alongTheGaze), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(viewer, worldLevel), Is.EqualTo(VisionCone.None));
            Assert.That(ConeOf(viewer, slightlyBelowGaze), Is.EqualTo(VisionCone.Main));
        }

        // ---- factions and self ---------------------------------------------------------------------------------------------------------

        [Test]
        public void IgnoredFaction_IsNotSeen_UntilItStopsBeingIgnored()
        {
            Faction guards = NewFaction();
            Faction thieves = NewFaction();
            VisionViewer viewer = AddViewer();
            VisionTarget guard = AddTarget(Polar(0f, 0f, 8f), guards);
            VisionTarget thief = AddTarget(Polar(10f, 0f, 8f), thieves);
            VisionTarget nobody = AddTarget(Polar(-10f, 0f, 8f)); // no faction: never ignored

            viewer.IgnoreFaction(guards);

            Assert.That(viewer.Ignores(guards), Is.True);
            Assert.That(viewer.Ignores(thieves), Is.False);
            Assert.That(ConeOf(viewer, guard), Is.EqualTo(VisionCone.None));
            Assert.That(ConeOf(viewer, thief), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(viewer, nobody), Is.EqualTo(VisionCone.Main));

            viewer.StopIgnoringFaction(guards);

            Assert.That(viewer.Ignores(guards), Is.False);
            Assert.That(ConeOf(viewer, guard), Is.EqualTo(VisionCone.Main));
        }

        [Test]
        public void IgnoredFaction_OnlyAffectsThatViewer()
        {
            Faction guards = NewFaction();
            VisionViewer blind = AddViewer();
            VisionViewer other = AddViewer();
            VisionTarget guard = AddTarget(Polar(0f, 0f, 8f), guards);
            blind.IgnoreFaction(guards);

            Assert.That(ConeOf(blind, guard), Is.EqualTo(VisionCone.None));
            Assert.That(ConeOf(other, guard), Is.EqualTo(VisionCone.Main));
        }

        [Test]
        public void Self_TheViewersOwnTarget_IsNeverSeen()
        {
            // An AI: the target is on the root, the eyes on a child. Both at the same spot.
            var root = Own(new GameObject("AI (test)"));
            VisionTarget own = root.AddComponent<VisionTarget>();
            own.Register();
            _targets.Add(own);
            var head = Own(new GameObject("Head (test)"));
            head.transform.SetParent(root.transform, false);
            VisionViewer viewer = head.AddComponent<VisionViewer>();
            viewer.Profile = _profile;
            viewer.ScanInterval = 0f;
            viewer.Register();
            _viewers.Add(viewer);
            VisionTarget other = AddTarget(Polar(0f, 0f, 8f));

            List<VisionCandidate> candidates = Scan(viewer);

            Assert.That(viewer.Self, Is.SameAs(own));
            Assert.That(candidates.Count, Is.EqualTo(1));
            Assert.That(_world.GetTarget(candidates[0].Target), Is.SameAs(other));
        }

        [Test]
        public void Self_CanBeOverridden()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget mine = AddTarget(Polar(0f, 0f, 5f));
            VisionTarget other = AddTarget(Polar(0f, 0f, 8f));
            Assert.That(viewer.Self, Is.Null, "no target on the viewer or its parents");
            Assert.That(Scan(viewer).Count, Is.EqualTo(2));

            viewer.Self = mine;

            List<VisionCandidate> candidates = Scan(viewer);
            Assert.That(candidates.Count, Is.EqualTo(1));
            Assert.That(_world.GetTarget(candidates[0].Target), Is.SameAs(other));
        }

        [Test]
        public void Self_OtherViewersStillSeeIt()
        {
            VisionViewer first = AddViewer(new Vector3(-5f, 0f, 0f)); // looks along +Z
            VisionViewer second = AddViewer(new Vector3(5f, 0f, 0f), Quaternion.Euler(0f, -90f, 0f)); // looks along -X, straight at first's body
            VisionTarget firstBody = AddTarget(new Vector3(-5f, 0f, 0f));
            VisionTarget secondBody = AddTarget(new Vector3(5f, 0f, 0f));
            first.Self = firstBody;
            second.Self = secondBody;
            VisionTarget ahead = AddTarget(new Vector3(0f, 0f, 8f));

            Assert.That(ConeOf(first, firstBody), Is.EqualTo(VisionCone.None));
            Assert.That(ConeOf(first, ahead), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(second, secondBody), Is.EqualTo(VisionCone.None));
            Assert.That(ConeOf(second, firstBody), Is.EqualTo(VisionCone.Main));
            Assert.That(ConeOf(second, ahead), Is.EqualTo(VisionCone.Peripheral));
        }

        // ---- points and visibility -----------------------------------------------------------------------------------------------------

        [Test]
        public void Points_EveryPointOfATargetIsTestedOnItsOwn()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Polar(0f, 0f, 8f));
            Transform head = Own(new GameObject("Head point (test)")).transform;
            Transform torso = Own(new GameObject("Torso point (test)")).transform;
            Transform behind = Own(new GameObject("Behind point (test)")).transform;
            head.position = Polar(0f, 5f, 8f);
            torso.position = Polar(5f, -5f, 8f);
            behind.position = Polar(180f, 0f, 8f);
            target.AddPoint(head, 2f);
            target.AddPoint(behind, 1f);
            target.AddPoint(torso, 3f);

            List<VisionCandidate> candidates = Scan(viewer);

            Assert.That(target.PointCount, Is.EqualTo(3));
            Assert.That(target.TotalWeight, Is.EqualTo(6f));
            Assert.That(candidates.Count, Is.EqualTo(2), "the point behind the viewer is not a candidate");
            Assert.That(candidates[0].Point, Is.EqualTo(0));
            Assert.That(candidates[1].Point, Is.EqualTo(2));
            Assert.That((Vector3)candidates[0].Position, Is.EqualTo(head.position));
            Assert.That(_world.GetTarget(candidates[0].Target), Is.SameAs(target));
            Assert.That(_world.GetTarget(candidates[1].Target), Is.SameAs(target));
            Assert.That(target.TryGetPoint(2, out Vector3 position, out float weight), Is.True);
            Assert.That(weight, Is.EqualTo(3f));
            Assert.That(position, Is.EqualTo(torso.position));
        }

        [Test]
        public void Points_ADestroyedPointTransform_IsSkipped()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Vector3.zero);
            Transform kept = Own(new GameObject("Kept point (test)")).transform;
            GameObject gone = new GameObject("Gone point (test)");
            kept.position = Polar(0f, 0f, 8f);
            gone.transform.position = Polar(0f, 0f, 9f);
            target.AddPoint(gone.transform);
            target.AddPoint(kept);
            Object.DestroyImmediate(gone);

            List<VisionCandidate> candidates = Scan(viewer);

            Assert.That(candidates.Count, Is.EqualTo(1));
            Assert.That(candidates[0].Point, Is.EqualTo(1));
            Assert.That(target.TotalWeight, Is.EqualTo(1f));
        }

        [Test]
        public void Visibility_Zero_TakesTheTargetOutOfTheScan()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Polar(0f, 0f, 8f));

            target.Visibility = 0.5f;
            Assert.That(ConeOf(viewer, target), Is.EqualTo(VisionCone.Main), "a partly visible target is still a candidate");

            target.Visibility = 0f;
            Assert.That(ConeOf(viewer, target), Is.EqualTo(VisionCone.None));
            Assert.That(_world.TargetCount, Is.EqualTo(0));

            target.Visibility = 7f;
            Assert.That(target.Visibility, Is.EqualTo(1f), "clamped to 0..1");
            Assert.That(ConeOf(viewer, target), Is.EqualTo(VisionCone.Main));
        }

        [Test]
        public void Targets_ThatAreNotRegistered_AreNotSeen()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Polar(0f, 0f, 8f));
            target.Unregister();

            Assert.That(Scan(viewer).Count, Is.EqualTo(0));
            Assert.That(_world.TargetCount, Is.EqualTo(0));

            target.Register();

            Assert.That(Scan(viewer).Count, Is.EqualTo(1));
        }

        [Test]
        public void ManyViewersAndTargets_EachViewerGetsItsOwnCandidates()
        {
            VisionViewer east = AddViewer(new Vector3(50f, 0f, 0f), Quaternion.Euler(0f, 90f, 0f));
            VisionViewer west = AddViewer(new Vector3(-50f, 0f, 0f), Quaternion.Euler(0f, -90f, 0f));
            VisionTarget inFrontOfEast = AddTarget(new Vector3(60f, 0f, 0f));
            VisionTarget inFrontOfWest = AddTarget(new Vector3(-60f, 0f, 0f));
            AddTarget(new Vector3(0f, 0f, 200f)); // far from both

            _world.Tick();

            Assert.That(_world.ViewerCount, Is.EqualTo(2));
            Assert.That(_world.TargetCount, Is.EqualTo(3));
            Assert.That(_world.PointCount, Is.EqualTo(3));
            Assert.That(_world.CopyCandidates(east, _results), Is.True);
            Assert.That(_results.Count, Is.EqualTo(1));
            Assert.That(_world.GetTarget(_results[0].Target), Is.SameAs(inFrontOfEast));
            Assert.That(_world.GetViewer(_results[0].Viewer), Is.SameAs(east));
            Assert.That(_world.CopyCandidates(west, _results), Is.True);
            Assert.That(_results.Count, Is.EqualTo(1));
            Assert.That(_world.GetTarget(_results[0].Target), Is.SameAs(inFrontOfWest));
            Assert.That(_world.GetViewer(_results[0].Viewer), Is.SameAs(west));
        }

        [Test]
        public void Candidates_CanBeReadWithoutCopying()
        {
            VisionViewer viewer = AddViewer();
            AddTarget(Polar(0f, 0f, 8f));
            AddTarget(Polar(20f, 0f, 9f));

            _world.Tick();

            Assert.That(_world.TryGetCandidates(viewer, out Unity.Collections.NativeSlice<VisionCandidate> slice), Is.True);
            Assert.That(slice.Length, Is.EqualTo(2));
            Assert.That(slice[0].Distance, Is.EqualTo(8f).Within(1e-3f));
            Assert.That(slice[1].Distance, Is.EqualTo(9f).Within(1e-3f));
        }

        [Test]
        public void ViewerWithoutProfile_IsNotScanned()
        {
            VisionViewer viewer = AddViewer();
            AddTarget(Polar(0f, 0f, 8f));
            viewer.Profile = null;

            _world.Tick();

            Assert.That(_world.ViewerCount, Is.EqualTo(0));
            Assert.That(_world.CopyCandidates(viewer, _results), Is.False);
            Assert.That(viewer.ScansTaken, Is.EqualTo(0));
        }

        [Test]
        public void NoTargets_OrNoViewers_GiveEmptyResults()
        {
            VisionViewer viewer = AddViewer();
            Assert.That(Scan(viewer).Count, Is.EqualTo(0));

            viewer.Unregister();
            _world.Tick();
            Assert.That(_world.ViewerCount, Is.EqualTo(0));
            Assert.That(_world.ResultsReady, Is.True);
        }

        [Test]
        public void Classify_OnTheProfile_GivesTheSameAnswerAsTheScan()
        {
            Assert.That(_profile.Classify(Vector3.zero, Quaternion.identity, Polar(10f, 0f, 5f), out float distance, out float angle), Is.EqualTo(VisionCone.Main));
            Assert.That(distance, Is.EqualTo(5f).Within(1e-3f));
            Assert.That(angle, Is.EqualTo(10f).Within(0.01f));
            Assert.That(_profile.Classify(Vector3.zero, Quaternion.identity, Polar(80f, 0f, 5f), out _, out _), Is.EqualTo(VisionCone.Peripheral));
            Assert.That(_profile.Classify(Vector3.zero, Quaternion.identity, Polar(150f, 0f, 5f), out _, out _), Is.EqualTo(VisionCone.None));
            Assert.That(_profile.Classify(new Vector3(0f, 0f, 3f), Quaternion.Euler(0f, 180f, 0f), Vector3.zero, out distance, out _), Is.EqualTo(VisionCone.Main));
            Assert.That(distance, Is.EqualTo(3f).Within(1e-3f));
        }

        [Test]
        public void Profile_Setters_ClampToTheirRanges()
        {
            VisionConeProfile profile = Own(ScriptableObject.CreateInstance<VisionConeProfile>());
            profile.MainHalfAngle = 400f;
            profile.UpAngle = -5f;
            profile.DownAngle = 200f;
            profile.MainRadius = -1f;
            profile.PeripheralFactor = 2f;

            Assert.That(profile.MainHalfAngle, Is.EqualTo(180f));
            Assert.That(profile.UpAngle, Is.EqualTo(0f));
            Assert.That(profile.DownAngle, Is.EqualTo(90f));
            Assert.That(profile.MainRadius, Is.EqualTo(0f));
            Assert.That(profile.PeripheralFactor, Is.EqualTo(1f));
            profile.PeripheralRadius = 50f;
            Assert.That(profile.MaxRadius, Is.EqualTo(50f));
        }

        // ---- scheduled mode ------------------------------------------------------------------------------------------------------------

        [Test]
        public void ScheduledMode_ResultsAreReadableAfterCollect()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Polar(0f, 0f, 8f));

            _world.Tick();

            Assert.That(_world.ResultsReady, Is.False, "a scheduled batch is not waited for in Tick");
            Assert.That(_world.CopyCandidates(viewer, _results), Is.False);

            _world.Collect();

            Assert.That(_world.ResultsReady, Is.True);
            Assert.That(_world.CopyCandidates(viewer, _results), Is.True);
            Assert.That(_results.Count, Is.EqualTo(1));
            Assert.That(_world.GetTarget(_results[0].Target), Is.SameAs(target));

            // A second tick without Collect finishes the first batch itself and replaces it.
            target.transform.position = Polar(0f, 0f, 30f);
            _world.Tick();
            _world.Collect();
            Assert.That(_world.CopyCandidates(viewer, _results), Is.True);
            Assert.That(_results.Count, Is.EqualTo(0));
        }

        // ---- registries ----------------------------------------------------------------------------------------------------------------

        [Test]
        public void Registry_Target_IsListedWhileEnabledAndRegistersOnce()
        {
            Faction faction = NewFaction();
            var go = Own(new GameObject("Target (test)"));
            VisionTarget target = go.AddComponent<VisionTarget>();
            _targets.Add(target);
            int version = VisionTarget.RegistryVersion;

            target.Register();
            Assert.That(VisionTarget.All, Has.Member(target));
            Assert.That(VisionTarget.RegistryVersion, Is.GreaterThan(version), "enabled");

            version = VisionTarget.RegistryVersion;
            target.Register();
            Assert.That(VisionTarget.All.Count(t => t == target), Is.EqualTo(1), "registering twice lists it once");
            Assert.That(VisionTarget.RegistryVersion, Is.EqualTo(version), "registering twice changes nothing");

            target.Faction = faction;
            target.Visibility = 0.3f;
            target.AddPoint(go.transform, 2f);
            Assert.That(target.Faction, Is.SameAs(faction));
            Assert.That(target.Visibility, Is.EqualTo(0.3f));
            Assert.That(target.PointCount, Is.EqualTo(1));
            Assert.That(VisionTarget.RegistryVersion, Is.EqualTo(version), "faction, visibility and points do not change who owns a collider");

            target.Unregister();
            Assert.That(VisionTarget.All, Has.No.Member(target));
            Assert.That(VisionTarget.RegistryVersion, Is.GreaterThan(version), "disabled");
        }

        [Test]
        public void Registry_Viewer_IsListedWhileEnabledAndKeepsItsIgnoredFactions()
        {
            Faction faction = NewFaction();
            var go = Own(new GameObject("Viewer (test)"));
            VisionViewer viewer = go.AddComponent<VisionViewer>();
            _viewers.Add(viewer);

            viewer.Register();
            viewer.Register();
            Assert.That(VisionViewer.All.Count(v => v == viewer), Is.EqualTo(1), "registering twice lists it once");

            viewer.Profile = _profile;
            Assert.That(viewer.Profile, Is.SameAs(_profile));

            viewer.IgnoreFaction(faction);
            viewer.IgnoreFaction(faction);
            Assert.That(viewer.IgnoredFactions, Has.Member(faction));
            Assert.That(viewer.IgnoredFactions.Count, Is.EqualTo(1), "ignoring twice lists it once");
            Assert.That(viewer.Ignores(faction), Is.True);

            viewer.StopIgnoringFaction(faction);
            Assert.That(viewer.IgnoredFactions, Has.No.Member(faction));
            Assert.That(viewer.Ignores(faction), Is.False);

            viewer.ScanInterval = 0.5f;
            Assert.That(viewer.ScanInterval, Is.EqualTo(0.5f));

            viewer.Unregister();
            Assert.That(VisionViewer.All, Has.No.Member(viewer));
        }

        // ---- scan interval and clock ---------------------------------------------------------------------------------------------------

        [Test]
        public void ManualClock_MovesOnlyWhenTheCallerMovesIt()
        {
            Assert.That(_world.IsManualClock, Is.True);
            Assert.That(_world.Now, Is.EqualTo(0f));
            _world.AdvanceManualTime(1.5f);
            Assert.That(_world.Now, Is.EqualTo(1.5f));
            _world.SetManualTime(10f);
            Assert.That(_world.Now, Is.EqualTo(10f));
            _world.UseRealTime();
            Assert.That(_world.IsManualClock, Is.False);
        }

        [Test]
        public void ScanInterval_ZeroScansOnEveryTick()
        {
            VisionViewer viewer = AddViewer();

            for (int i = 0; i < 5; i++)
            {
                _world.Tick();
                _world.AdvanceManualTime(0.01f);
            }

            Assert.That(viewer.ScansTaken, Is.EqualTo(5));
        }

        [Test]
        public void ScanInterval_ViewersAreStaggered_AndEachScansOncePerInterval()
        {
            const int viewerCount = 8;
            const int ticks = 40; // 4 seconds in 0.1 s steps
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < viewerCount; i++)
            {
                VisionViewer viewer = AddViewer();
                viewer.ScanInterval = 1f;
                viewers.Add(viewer);
            }

            AddTarget(Polar(0f, 0f, 8f));
            int maxPerTick = 0;
            var firstScan = new HashSet<int>();
            var seenFirst = new bool[viewerCount];
            for (int tick = 0; tick < ticks; tick++)
            {
                var before = new int[viewerCount];
                for (int i = 0; i < viewerCount; i++)
                    before[i] = viewers[i].ScansTaken;

                _world.Tick();

                int scanned = 0;
                for (int i = 0; i < viewerCount; i++)
                {
                    bool did = viewers[i].ScansTaken > before[i];
                    Assert.That(_world.CopyCandidates(viewers[i], _results), Is.EqualTo(did), "candidates exist exactly for the viewers scanned this tick");
                    if (!did)
                        continue;
                    scanned++;
                    if (!seenFirst[i])
                    {
                        seenFirst[i] = true;
                        firstScan.Add(tick);
                    }
                }

                maxPerTick = Mathf.Max(maxPerTick, scanned);
                _world.AdvanceManualTime(0.1f);
            }

            foreach (VisionViewer viewer in viewers)
                Assert.That(viewer.ScansTaken, Is.InRange(3, 4), "once per second over 4 seconds");
            Assert.That(maxPerTick, Is.LessThan(viewerCount), "the viewers do not all scan in the same tick");
            Assert.That(firstScan.Count, Is.GreaterThan(1), "their first scans are spread over different ticks");
        }

        // ---- allocations ---------------------------------------------------------------------------------------------------------------

        [TestCase(VisionWorld.ScanMode.Immediate)]
        [TestCase(VisionWorld.ScanMode.Scheduled)]
        public void Tick_AfterWarmUp_AllocatesNoManagedAndNoNativeMemory(VisionWorld.ScanMode mode)
        {
            _world.Mode = mode;
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 10; i++)
            {
                VisionViewer viewer = AddViewer(new Vector3(i * 2f, 0f, 0f), Quaternion.Euler(0f, i * 36f, 0f));
                viewer.ScanInterval = i % 2 == 0 ? 0f : 0.2f;
                viewers.Add(viewer);
            }

            Faction faction = NewFaction();
            viewers[0].IgnoreFaction(faction);
            for (int i = 0; i < 30; i++)
            {
                VisionTarget target = AddTarget(new Vector3(i * 1.5f - 10f, 0f, 6f + i % 5), i % 3 == 0 ? faction : null);
                for (int p = 0; p < 3; p++)
                {
                    Transform point = Own(new GameObject("Point (test)")).transform;
                    point.position = target.transform.position + Vector3.up * (p * 0.7f);
                    target.AddPoint(point, p + 1f);
                }
            }

            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = 0;

            void Frames(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    _world.AdvanceManualTime(0.05f);
                    long before = gc.CurrentValue;
                    _world.Tick();
                    _world.Collect();
                    allocated += gc.CurrentValue - before;
                }
            }

            Frames(40);
            int native = _world.NativeAllocations;
            int scans = viewers[0].ScansTaken + viewers[1].ScansTaken;
            Frames(200);

            Assert.That(viewers[0].ScansTaken + viewers[1].ScansTaken, Is.GreaterThan(scans + 100), "the world kept scanning");
            Assert.That(_world.NativeAllocations, Is.EqualTo(native), "ticking allocates no native memory after warm-up");

            // The counter is process-wide: now and then a few KB of the editor's other threads land in a window. A per-tick allocation shows in
            // every window (200 x 24 B at least), so the quietest of three windows is what counts.
            long quietest = long.MaxValue;
            for (int window = 0; window < 3; window++)
            {
                allocated = 0;
                Frames(200);
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(quietest, Is.LessThan(1024), "no managed allocation per tick in steady state (bytes over 200 ticks)");
        }
    }
}
