using System.Collections.Generic;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.TestTools;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Vision step 2 (design 7.0): batched line of sight. A viewer at the origin looks along +Z with wide cones (main 60 degrees / 50 m,
    /// peripheral 120 degrees / 20 m, no vertical limit); the colliders are boxes in the edit-mode scene (default physics scene, synced after
    /// every change). Everything made is destroyed after each test.
    /// </summary>
    public class VisionLineOfSightTests
    {
        private readonly List<Object> _owned = new();
        private readonly List<VisionViewer> _viewers = new();
        private readonly List<VisionTarget> _targets = new();
        private VisionWorld _world;
        private VisionConeProfile _profile;

        [SetUp]
        public void SetUp()
        {
            _profile = Own(VisionConeProfile.Create(60f, 50f, 120f, 20f, 90f, 90f));
            _world = new GameObject("Vision World (test)").AddComponent<VisionWorld>();
            _world.Mode = VisionWorld.ScanMode.Immediate;
            _world.MakeCurrent();
            _world.SetManualTime(0f);
        }

        [TearDown]
        public void DestroyAll()
        {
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
            Physics.SyncTransforms();
        }

        private T Own<T>(T obj) where T : Object
        {
            _owned.Add(obj is Component component ? component.gameObject : obj);
            return obj;
        }

        private VisionViewer AddViewer(Vector3 position = default)
        {
            var viewer = Own(new GameObject("Viewer (test)").AddComponent<VisionViewer>());
            viewer.transform.position = position;
            viewer.Profile = _profile;
            viewer.ScanInterval = 0f;
            viewer.Register();
            _viewers.Add(viewer);
            return viewer;
        }

        /// <summary>A target with one point at its own position; <paramref name="collider"/> gives it a small box collider around it.</summary>
        private VisionTarget AddTarget(Vector3 position, bool collider = false)
        {
            var target = Own(new GameObject("Target (test)").AddComponent<VisionTarget>());
            target.transform.position = position;
            target.Register();
            _targets.Add(target);
            if (collider)
            {
                target.gameObject.AddComponent<BoxCollider>().size = Vector3.one * 0.5f;
                Physics.SyncTransforms();
            }

            return target;
        }

        private BoxCollider AddBox(Vector3 center, Vector3 size, PerceptionMaterialData material = null, bool trigger = false)
        {
            var go = Own(new GameObject("Box (test)"));
            go.transform.position = center;
            var box = go.AddComponent<BoxCollider>();
            box.size = size;
            box.isTrigger = trigger;
            if (material != null)
                go.AddComponent<PerceptionMaterial>().Data = material;
            Physics.SyncTransforms();
            return box;
        }

        /// <summary>A thin pane across the view at <paramref name="z"/>.</summary>
        private BoxCollider AddPane(float z, PerceptionMaterialData material) => AddBox(new Vector3(0f, 0f, z), new Vector3(4f, 4f, 0.05f), material);

        private PerceptionMaterialData Glass(float transmission) => SightMaterial(true, transmission);

        private PerceptionMaterialData SightMaterial(bool seeThrough, float transmission)
        {
            PerceptionMaterialData data = Own(PerceptionMaterialData.Create(0.5f));
            data.SetSight(seeThrough, transmission);
            return data;
        }

        /// <summary>Adds a point child of <paramref name="target"/> at <paramref name="position"/>.</summary>
        private static void AddPoint(VisionTarget target, Vector3 position, float weight)
        {
            var point = new GameObject("Point (test)").transform;
            point.SetParent(target.transform, true);
            point.position = position;
            target.AddPoint(point, weight);
        }

        private VisionTargetLos Los(VisionViewer viewer, VisionTarget target)
        {
            _world.Tick();
            Assert.That(_world.TryGetLos(viewer, target, out VisionTargetLos los), Is.True, "no line-of-sight result");
            return los;
        }

        // ---- the hit rules -------------------------------------------------------------------------------------------------------------

        [Test]
        public void ClearView_PointIsVisible_WithFullTransmission()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));

            VisionTargetLos los = Los(viewer, target);

            Assert.That(los.IsValid, Is.True);
            Assert.That(los.Viewer, Is.SameAs(viewer));
            Assert.That(los.Target, Is.SameAs(target));
            Assert.That(los.VisibleMask, Is.EqualTo(1u));
            Assert.That(los.TestedMask, Is.EqualTo(1u));
            VisionPointResult point = los.GetPoint(0);
            Assert.That(point.Tested && point.Visible, Is.True);
            Assert.That(point.Transmission, Is.EqualTo(1f));
            Assert.That(point.Blocker, Is.Null);
            Assert.That(los.VisibleFraction, Is.EqualTo(1f));
            Assert.That(los.Pending, Is.False);
            Assert.That(viewer.TryGetLos(target, out _), Is.True);
        }

        [Test]
        public void UntestedPoint_ReadsAsNothing_EvenWhenThePooledArraysHeldAnOlderScan()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            var second = new GameObject("Second point (test)").transform;
            second.SetParent(target.transform, true);
            second.position = new Vector3(2f, 0f, 10f);
            target.AddPoint(target.transform, 1f);
            target.AddPoint(second, 1f);

            // The result arrays are pooled and swapped between scans: after two scans with point 1 in the cone, the pooled work holds its numbers.
            Los(viewer, target);
            VisionPointResult before = Los(viewer, target).GetPoint(1);
            Assert.That(before.Tested, Is.True);
            Assert.That(before.Distance, Is.GreaterThan(9f));

            second.position = new Vector3(0f, 0f, -10f); // behind the viewer: out of both cones
            for (int scan = 0; scan < 4; scan++)
            {
                VisionTargetLos los = Los(viewer, target);
                VisionPointResult point = los.GetPoint(1);
                Assert.That(los.TestedMask, Is.EqualTo(1u), $"only point 0 is tested, scan {scan}");
                Assert.That(point.Tested, Is.False);
                Assert.That(point.Distance, Is.EqualTo(0f), $"distance of an untested point, scan {scan}");
                Assert.That(point.Angle, Is.EqualTo(0f));
                Assert.That(point.Cone, Is.EqualTo(VisionCone.None));
                Assert.That(point.Transmission, Is.EqualTo(0f));
            }
        }

        [Test]
        public void Wall_BlocksThePoint_AndReportsTheBlocker()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            BoxCollider wall = AddBox(new Vector3(0f, 0f, 5f), new Vector3(4f, 4f, 0.5f));

            VisionTargetLos los = Los(viewer, target);

            Assert.That(los.VisibleMask, Is.EqualTo(0u));
            Assert.That(los.TestedMask, Is.EqualTo(1u), "the point was tested");
            VisionPointResult point = los.GetPoint(0);
            Assert.That(point.Visible, Is.False);
            Assert.That(point.Transmission, Is.EqualTo(0f));
            Assert.That(point.Blocker, Is.SameAs(wall));
            Assert.That(los.VisibleFraction, Is.EqualTo(0f));
        }

        [Test]
        public void WallBehindThePoint_DoesNotBlock()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddBox(new Vector3(0f, 0f, 12f), new Vector3(4f, 4f, 0.5f));

            Assert.That(Los(viewer, target).IsVisible(0), Is.True);
        }

        [Test]
        public void RayHittingTheTargetsOwnCollider_CountsAsVisible()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f), collider: true);

            VisionPointResult point = Los(viewer, target).GetPoint(0);

            Assert.That(point.Visible, Is.True);
            Assert.That(point.Transmission, Is.EqualTo(1f));
            Assert.That(point.Blocker, Is.Null);
        }

        [Test]
        public void OtherTargetsCollider_InBetween_Blocks()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget front = AddTarget(new Vector3(0f, 0f, 5f), collider: true);
            VisionTarget back = AddTarget(new Vector3(0f, 0f, 10f), collider: true);

            VisionTargetLos behind = Los(viewer, back);

            Assert.That(behind.IsVisible(0), Is.False);
            Assert.That(behind.GetPoint(0).Blocker, Is.SameAs(front.GetComponent<Collider>()));
            Assert.That(_world.TryGetLos(viewer, front, out VisionTargetLos infront) && infront.IsVisible(0), Is.True);
        }

        [Test]
        public void OtherTargetsCollider_OnALayerNeitherTargetNorBlocking_DoesNotBlock()
        {
            _profile.TargetLayers = 1 << 10;
            _profile.BlockingLayers = 1 << 9;
            VisionViewer viewer = AddViewer();
            VisionTarget front = AddTarget(new Vector3(0f, 0f, 5f), collider: true);
            front.gameObject.layer = 11;
            VisionTarget back = AddTarget(new Vector3(0f, 0f, 10f));

            Assert.That(Los(viewer, back).IsVisible(0), Is.True);
        }

        [Test]
        public void Wall_OnANonBlockingLayer_DoesNotBlock_OnABlockingLayer_Does()
        {
            _profile.BlockingLayers = 1 << 9;
            _profile.TargetLayers = 1 << 10;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            BoxCollider wall = AddBox(new Vector3(0f, 0f, 5f), new Vector3(4f, 4f, 0.5f));

            wall.gameObject.layer = 8;
            Physics.SyncTransforms();
            Assert.That(Los(viewer, target).IsVisible(0), Is.True, "layer 8 is neither");

            wall.gameObject.layer = 9;
            Physics.SyncTransforms();
            Assert.That(Los(viewer, target).IsVisible(0), Is.False, "layer 9 blocks");
        }

        [Test]
        public void Trigger_IsIgnored()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddBox(new Vector3(0f, 0f, 5f), new Vector3(4f, 4f, 0.5f), trigger: true);

            Assert.That(Los(viewer, target).IsVisible(0), Is.True);
        }

        [Test]
        public void ViewersOwnCollider_IsLookedThrough()
        {
            VisionViewer viewer = AddViewer();
            var own = Own(new GameObject("Own body (test)").AddComponent<VisionTarget>());
            own.Register();
            _targets.Add(own);
            viewer.Self = own;
            var visor = new GameObject("Visor (test)").AddComponent<BoxCollider>();
            visor.transform.SetParent(own.transform, false);
            visor.transform.position = new Vector3(0f, 0f, 0.4f);
            visor.size = new Vector3(1f, 1f, 0.05f);
            Physics.SyncTransforms();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));

            VisionTargetLos los = Los(viewer, target);

            Assert.That(los.IsVisible(0), Is.True);
            Assert.That(_world.TryGetLos(viewer, own, out _), Is.False, "the viewer never sees its own target");
        }

        // ---- see-through blockers ------------------------------------------------------------------------------------------------------

        [Test]
        public void Glass_PassesWithReducedTransmission()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddPane(5f, Glass(0.5f));

            VisionPointResult point = Los(viewer, target).GetPoint(0);

            Assert.That(point.Visible, Is.True);
            Assert.That(point.Transmission, Is.EqualTo(0.5f).Within(1e-5f));
            Assert.That(point.Blocker, Is.Null);
        }

        [Test]
        public void Glass_InFrontOfTheTargetsCollider_StillSeesTheTarget()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f), collider: true);
            AddPane(5f, Glass(0.25f));

            VisionPointResult point = Los(viewer, target).GetPoint(0);

            Assert.That(point.Visible, Is.True);
            Assert.That(point.Transmission, Is.EqualTo(0.25f).Within(1e-5f));
        }

        [Test]
        public void TwoPanes_MultiplyTheirTransmission()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddPane(4f, Glass(0.5f));
            AddPane(7f, Glass(0.6f));

            VisionPointResult point = Los(viewer, target).GetPoint(0);

            Assert.That(point.Visible, Is.True);
            Assert.That(point.Transmission, Is.EqualTo(0.3f).Within(1e-5f));
        }

        [Test]
        public void SolidMaterial_Blocks()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            BoxCollider wall = AddBox(new Vector3(0f, 0f, 5f), new Vector3(4f, 4f, 0.5f), SightMaterial(false, 0.9f));

            VisionPointResult point = Los(viewer, target).GetPoint(0);

            Assert.That(point.Visible, Is.False);
            Assert.That(point.Blocker, Is.SameAs(wall));
        }

        [Test]
        public void GlassBehindASolidWall_Blocks()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddPane(4f, Glass(0.5f));
            BoxCollider wall = AddBox(new Vector3(0f, 0f, 7f), new Vector3(4f, 4f, 0.5f));

            VisionPointResult point = Los(viewer, target).GetPoint(0);

            Assert.That(point.Visible, Is.False);
            Assert.That(point.Blocker, Is.SameAs(wall), "the wall behind the glass is the blocker");
        }

        [Test]
        public void SeeThroughWithZeroTransmission_Blocks()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            BoxCollider pane = AddPane(5f, Glass(0f));

            VisionPointResult point = Los(viewer, target).GetPoint(0);

            Assert.That(point.Visible, Is.False);
            Assert.That(point.Blocker, Is.SameAs(pane));
        }

        [Test]
        public void HopLimit_CountsThePanesARayMayPass()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 20f));
            for (int i = 0; i < 4; i++)
                AddPane(3f + i * 3f, Glass(0.5f));

            _world.MaxHops = 3;
            Assert.That(_world.MaxHops, Is.EqualTo(3));
            VisionPointResult four = Los(viewer, target).GetPoint(0);
            Assert.That(four.Visible, Is.False, "the fourth pane is one too many");
            Assert.That(four.Blocker, Is.Not.Null);

            _world.MaxHops = 4;
            VisionPointResult allowed = Los(viewer, target).GetPoint(0);
            Assert.That(allowed.Visible, Is.True);
            Assert.That(allowed.Transmission, Is.EqualTo(0.0625f).Within(1e-5f));

            _world.MaxHops = 0;
            Assert.That(Los(viewer, target).IsVisible(0), Is.False, "0 hops: see-through blockers block");
        }

        [Test]
        public void ThreePanes_WithTheDefaultHopLimit_ArePassed()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 20f));
            for (int i = 0; i < 3; i++)
                AddPane(3f + i * 3f, Glass(0.5f));

            Assert.That(_world.MaxHops, Is.EqualTo(3), "default");
            VisionPointResult point = Los(viewer, target).GetPoint(0);
            Assert.That(point.Visible, Is.True);
            Assert.That(point.Transmission, Is.EqualTo(0.125f).Within(1e-5f));
        }

        // ---- several points ------------------------------------------------------------------------------------------------------------

        [Test]
        public void HalfCoveredTarget_ShowsOnlyTheVisiblePoints()
        {
            VisionViewer viewer = AddViewer(new Vector3(0f, 1.6f, 0f));
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddPoint(target, new Vector3(0f, 0.1f, 10f), 1f); // feet
            AddPoint(target, new Vector3(0f, 1.0f, 10f), 2f); // torso
            AddPoint(target, new Vector3(0f, 1.7f, 10f), 3f); // head
            BoxCollider crate = AddBox(new Vector3(0f, 0.7f, 5f), new Vector3(2f, 1.4f, 0.5f)); // up to y = 1.4 at 5 m

            VisionTargetLos los = Los(viewer, target);

            Assert.That(los.PointCount, Is.EqualTo(3));
            Assert.That(los.TestedMask, Is.EqualTo(0b111u));
            Assert.That(los.VisibleMask, Is.EqualTo(0b100u), "only the head is above the crate");
            Assert.That(los.GetPoint(0).Blocker, Is.SameAs(crate));
            Assert.That(los.GetPoint(1).Blocker, Is.SameAs(crate));
            Assert.That(los.GetPoint(2).Visible, Is.True);
            Assert.That(los.VisiblePointCount, Is.EqualTo(1));
            Assert.That(los.VisibleWeight, Is.EqualTo(3f));
            Assert.That(los.VisibleFraction, Is.EqualTo(0.5f).Within(1e-5f), "3 of 6");
        }

        [Test]
        public void PointsOutsideTheCones_AreNotTested()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddPoint(target, new Vector3(0f, 0f, 10f), 1f);
            AddPoint(target, new Vector3(0f, 0f, 80f), 1f); // beyond 50 m

            VisionTargetLos los = Los(viewer, target);

            Assert.That(los.TestedMask, Is.EqualTo(0b01u));
            Assert.That(los.VisibleMask, Is.EqualTo(0b01u));
            Assert.That(los.GetPoint(1).Tested, Is.False);
            Assert.That(los.VisibleFraction, Is.EqualTo(0.5f).Within(1e-5f));
        }

        [Test]
        public void TargetWithMoreThan32Points_TestsTheFirst32_AndWarnsOnce()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            for (int i = 0; i < 34; i++)
                AddPoint(target, new Vector3(0f, i * 0.01f, 10f), 1f);

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("34 points"));
            VisionTargetLos los = Los(viewer, target);
            _world.Tick();

            Assert.That(los.VisibleMask, Is.EqualTo(uint.MaxValue));
            Assert.That(los.PointCount, Is.EqualTo(32));
            Assert.That(los.GetPoint(32).Visible, Is.False);
        }

        // ---- results come and go -------------------------------------------------------------------------------------------------------

        [Test]
        public void TargetThatLeavesTheCones_LosesItsResult()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            VisionTargetLos los = Los(viewer, target);
            Assert.That(los.IsValid, Is.True);

            target.transform.position = new Vector3(0f, 0f, -10f);
            _world.Tick();

            Assert.That(viewer.TryGetLos(target, out _), Is.False);
            Assert.That(los.IsValid, Is.False, "the old struct is invalid once its result is dropped");
            Assert.That(viewer.LosCount, Is.EqualTo(0));
        }

        [Test]
        public void GetLosResults_ListsEveryTargetOfTheLatestScan()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget a = AddTarget(new Vector3(-2f, 0f, 10f));
            VisionTarget b = AddTarget(new Vector3(2f, 0f, 10f));
            AddBox(new Vector3(1f, 0f, 5f), new Vector3(1f, 4f, 0.5f));
            _world.Tick();

            var results = new List<VisionTargetLos>();
            viewer.GetLosResults(results);

            Assert.That(results.Count, Is.EqualTo(2));
            Assert.That(viewer.LosCount, Is.EqualTo(2));
            foreach (VisionTargetLos los in results)
                Assert.That(los.IsVisible(0), Is.EqualTo(los.Target == a), los.Target == b ? "b is behind the wall" : "a is in the open");
        }

        [Test]
        public void ViewerThatIsUnregistered_DropsItsResults()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            Assert.That(Los(viewer, target).IsValid, Is.True);

            viewer.Unregister();

            Assert.That(viewer.TryGetLos(target, out _), Is.False);
        }

        [Test]
        public void PointJustInsideTheSurfaceItStandsOn_IsVisible()
        {
            VisionViewer viewer = AddViewer();
            AddBox(new Vector3(0f, 0f, 10.25f), new Vector3(4f, 4f, 0.5f)); // front face at z = 10
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10.005f));

            Assert.That(Los(viewer, target).IsVisible(0), Is.True, "a feet bone a few mm into the floor is not hidden by it");

            target.transform.position = new Vector3(0f, 0f, 10.1f);
            Assert.That(Los(viewer, target).IsVisible(0), Is.False, "10 cm inside is");
        }

        [Test]
        public void ViewersOwnCollider_IsLookedThrough_EvenWithZeroHops()
        {
            _world.MaxHops = 0;
            VisionViewer viewer = AddViewer();
            var own = Own(new GameObject("Own body (test)").AddComponent<VisionTarget>());
            own.Register();
            _targets.Add(own);
            viewer.Self = own;
            var visor = new GameObject("Visor (test)").AddComponent<BoxCollider>();
            visor.transform.SetParent(own.transform, false);
            visor.transform.position = new Vector3(0f, 0f, 0.4f);
            visor.size = new Vector3(1f, 1f, 0.05f);
            Physics.SyncTransforms();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));

            Assert.That(Los(viewer, target).IsVisible(0), Is.True, "the own collider costs no see-through hop");
        }

        [Test]
        public void Scheduled_ViewerUnregisteredWithAFollowUpWaiting_CastsNoMoreRaysForIt()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 20f));
            for (int i = 0; i < 3; i++)
                AddPane(3f + i * 3f, Glass(0.5f));
            _world.Tick();
            _world.Collect();
            Assert.That(_world.PendingHopCount, Is.EqualTo(1));

            viewer.Unregister();
            Object.DestroyImmediate(viewer.gameObject);
            _world.Tick();
            _world.Collect();

            Assert.That(_world.PendingHopCount, Is.EqualTo(0), "the follow-up of a viewer that is gone is dropped");
            Assert.That(_world.RaysLastBatch, Is.EqualTo(0), "before it costs a ray");
            Assert.That(target, Is.Not.Null);
        }

        [Test]
        public void Scheduled_WorldReleasedWithAFollowUpWaiting_LeavesNoResultPendingForever()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            _world.Tick();
            _world.Collect();
            AddPane(5f, Glass(0.5f));
            _world.Tick();
            _world.Collect();
            Assert.That(viewer.TryGetLos(target, out VisionTargetLos los) && los.Pending, Is.True);

            _world.ReleaseBuffers(); // OnDisable

            Assert.That(los.Pending, Is.False, "the abandoned scan no longer counts as in flight");
            Assert.That(_world.PendingHopCount, Is.EqualTo(0));
        }

        [Test]
        public void ColliderOwnerCache_SurvivesVisibilityChanges()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f), collider: true);
            _world.Tick();
            int lookups = _world.ColliderLookups;

            for (int i = 0; i < 10; i++)
            {
                target.Visibility = i % 2 == 0 ? 0.5f : 0.9f;
                Assert.That(Los(viewer, target).IsVisible(0), Is.True);
            }

            Assert.That(_world.ColliderLookups, Is.EqualTo(lookups), "a visibility change does not flush who owns which collider");
        }

        [Test]
        public void PointAtTheEye_IsVisible()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(Vector3.zero);
            AddBox(new Vector3(0f, 0f, 0.3f), new Vector3(1f, 1f, 0.1f));

            Assert.That(Los(viewer, target).IsVisible(0), Is.True);
        }

        // ---- frame spreading -----------------------------------------------------------------------------------------------------------

        [Test]
        public void Scheduled_ResultsArriveInCollect_NotInTick()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));

            _world.Tick();
            Assert.That(viewer.TryGetLos(target, out _), Is.False, "not collected yet");
            _world.Collect();

            Assert.That(viewer.TryGetLos(target, out VisionTargetLos los), Is.True);
            Assert.That(los.IsVisible(0), Is.True);
        }

        [Test]
        public void Scheduled_Glass_FollowUpComesInTheNextBatch_AndThePreviousResultStaysUntilThen()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            _world.Tick();
            _world.Collect();
            Assert.That(viewer.TryGetLos(target, out VisionTargetLos clear) && clear.GetPoint(0).Transmission == 1f, Is.True);

            BoxCollider pane = AddPane(5f, Glass(0.5f));

            _world.Tick();
            _world.Collect(); // the first ray hit the pane: the follow-up is waiting
            Assert.That(_world.PendingHopCount, Is.EqualTo(1));
            Assert.That(viewer.TryGetLos(target, out VisionTargetLos kept), Is.True);
            Assert.That(kept.Pending, Is.True, "a newer scan is still in flight");
            Assert.That(kept.GetPoint(0).Transmission, Is.EqualTo(1f), "the previous result is kept");

            _world.Tick(); // the follow-up goes out together with the next scan
            _world.Collect();
            Assert.That(viewer.TryGetLos(target, out VisionTargetLos done), Is.True);
            Assert.That(done.GetPoint(0).Visible, Is.True);
            Assert.That(done.GetPoint(0).Transmission, Is.EqualTo(0.5f).Within(1e-5f));
            Assert.That(_world.PendingHopCount, Is.EqualTo(1), "the new scan hit the pane again: its follow-up waits");
            Assert.That(pane, Is.Not.Null);
        }

        [Test]
        public void Scheduled_ThreePanes_TakeThreeExtraFrames_BeforeTheFirstResult()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 20f));
            for (int i = 0; i < 3; i++)
                AddPane(3f + i * 3f, Glass(0.5f));

            int frames = 0;
            VisionTargetLos los = default;
            while (frames < 8 && !viewer.TryGetLos(target, out los))
            {
                _world.AdvanceManualTime(0.016f);
                _world.Tick();
                _world.Collect();
                frames++;
            }

            Assert.That(frames, Is.EqualTo(4), "the first rays plus one batch per pane");
            Assert.That(los.GetPoint(0).Transmission, Is.EqualTo(0.125f).Within(1e-5f));
        }

        // ---- budget --------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Budget_ViewersOverIt_AreDeferred_AndServedFirstNextTick()
        {
            _world.MaxRaysPerFrame = 4;
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 4; i++)
                viewers.Add(AddViewer(new Vector3(i, 0f, 0f)));
            VisionTarget a = AddTarget(new Vector3(0f, 0f, 10f));
            VisionTarget b = AddTarget(new Vector3(3f, 0f, 10f));

            _world.Tick();

            Assert.That(CountWithResults(viewers, a), Is.EqualTo(2), "2 viewers x 2 rays fill the budget of 4");
            Assert.That(_world.RaysLastBatch, Is.EqualTo(4));
            Assert.That(_world.ViewersDeferred, Is.EqualTo(2));
            Assert.That(viewers[0].ScansTaken + viewers[1].ScansTaken, Is.EqualTo(2));
            Assert.That(viewers[2].ScansTaken + viewers[3].ScansTaken, Is.EqualTo(0), "a deferred scan does not count as taken");

            _world.Tick();

            Assert.That(CountWithResults(viewers, a), Is.EqualTo(4), "the deferred two went first");
            Assert.That(viewers[2].ScansTaken, Is.EqualTo(1));
            Assert.That(viewers[3].ScansTaken, Is.EqualTo(1));
            Assert.That(b, Is.Not.Null);
        }

        [Test]
        public void Budget_NoViewerStarves_OverManyTicks()
        {
            _world.MaxRaysPerFrame = 5;
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 7; i++)
                viewers.Add(AddViewer(new Vector3(i * 0.5f, 0f, 0f)));
            for (int i = 0; i < 3; i++)
                AddTarget(new Vector3(i, 0f, 12f));

            for (int tick = 0; tick < 30; tick++)
                _world.Tick();

            int min = int.MaxValue;
            int max = 0;
            foreach (VisionViewer viewer in viewers)
            {
                min = Mathf.Min(min, viewer.ScansTaken);
                max = Mathf.Max(max, viewer.ScansTaken);
            }

            Assert.That(min, Is.GreaterThanOrEqualTo(4), "30 ticks, one viewer served per tick: 4 or 5 each");
            Assert.That(max - min, Is.LessThanOrEqualTo(1), "served in turn");
        }

        [Test]
        public void Budget_TheFirstViewer_AlwaysFits_HoweverManyRaysItNeeds()
        {
            _world.MaxRaysPerFrame = 1;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            for (int i = 0; i < 5; i++)
                AddPoint(target, new Vector3(0f, i * 0.1f, 10f), 1f);

            VisionTargetLos los = Los(viewer, target);

            Assert.That(los.VisibleMask, Is.EqualTo(0b11111u));
            Assert.That(_world.RaysLastBatch, Is.EqualTo(5));
        }

        [Test]
        public void Budget_FollowUpRays_GoBeforeNewOnes()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            _world.MaxRaysPerFrame = 1;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            AddPane(5f, Glass(0.5f));
            _world.Tick();
            _world.Collect();
            Assert.That(_world.PendingHopCount, Is.EqualTo(1));

            _world.Tick();
            _world.Collect();

            Assert.That(viewer.TryGetLos(target, out VisionTargetLos los) && los.GetPoint(0).Visible, Is.True, "the follow-up of the first scan was cast");
            Assert.That(_world.RaysLastBatch, Is.EqualTo(1), "the follow-up took the whole budget");
            Assert.That(_world.ViewersDeferred, Is.EqualTo(1), "so the new scan waits a tick");

            _world.Tick();
            _world.Collect();

            Assert.That(_world.RaysLastBatch, Is.EqualTo(1), "the deferred scan went out");
            Assert.That(_world.PendingHopCount, Is.EqualTo(1));
        }

        [Test]
        public void Budget_SmallerThanOneViewersFollowUps_DoesNotGrowTheQueue()
        {
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            _world.MaxRaysPerFrame = 2;
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 20f));
            for (int i = 0; i < 5; i++)
                AddPoint(target, new Vector3(0f, i * 0.1f, 20f), 1f);
            for (int i = 0; i < 3; i++)
                AddPane(3f + i * 3f, Glass(0.5f));

            int maxPending = 0;
            for (int tick = 0; tick < 100; tick++)
            {
                _world.Tick();
                _world.Collect();
                maxPending = Mathf.Max(maxPending, _world.PendingHopCount);
            }

            Assert.That(maxPending, Is.LessThanOrEqualTo(6), "5 points behind 3 panes, 2 rays per tick: the queue stays bounded");
            Assert.That(viewer.TryGetLos(target, out VisionTargetLos los) && los.VisibleMask == 0b11111u, Is.True, "and results still arrive");
            Assert.That(viewer.ScansTaken, Is.GreaterThan(5));
        }

        [Test]
        public void Budget_ViewerWithoutCandidates_IsNeverDeferred()
        {
            _world.MaxRaysPerFrame = 1;
            VisionViewer busy = AddViewer();
            VisionViewer away = AddViewer();
            away.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 10f));
            for (int i = 0; i < 5; i++)
                AddPoint(target, new Vector3(0f, i * 0.1f, 10f), 1f);

            _world.Tick();

            Assert.That(_world.TryGetLos(busy, target, out _), Is.True);
            Assert.That(_world.ViewersDeferred, Is.EqualTo(0), "a viewer that needs no ray fits in any budget");
            Assert.That(away.ScansTaken, Is.EqualTo(1));
        }

        private static int TotalScans(List<VisionViewer> viewers)
        {
            int total = 0;
            foreach (VisionViewer viewer in viewers)
                total += viewer.ScansTaken;
            return total;
        }

        private int CountWithResults(List<VisionViewer> viewers, VisionTarget target)
        {
            int count = 0;
            foreach (VisionViewer viewer in viewers)
            {
                if (_world.TryGetLos(viewer, target, out _))
                    count++;
            }

            return count;
        }

        // ---- allocations ---------------------------------------------------------------------------------------------------------------

        [TestCase(VisionWorld.ScanMode.Immediate)]
        [TestCase(VisionWorld.ScanMode.Scheduled)]
        public void Tick_AfterWarmUp_AllocatesNoManagedAndNoNativeMemory(VisionWorld.ScanMode mode)
        {
            _world.Mode = mode;
            _world.MaxRaysPerFrame = 40; // tight enough that viewers are deferred now and then
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 8; i++)
            {
                VisionViewer viewer = AddViewer(new Vector3(i * 2f, 0f, 0f));
                viewer.ScanInterval = i % 2 == 0 ? 0f : 0.2f;
                viewers.Add(viewer);
            }

            PerceptionMaterialData glass = Glass(0.5f);
            for (int i = 0; i < 12; i++)
            {
                VisionTarget target = AddTarget(new Vector3(i * 2f - 4f, 0f, 8f + i % 4), collider: i % 2 == 0);
                for (int p = 0; p < 3; p++)
                    AddPoint(target, target.transform.position + Vector3.up * (p * 0.4f), p + 1f);
            }

            AddBox(new Vector3(6f, 0f, 4f), new Vector3(3f, 4f, 0.3f), glass);
            AddBox(new Vector3(14f, 0f, 4f), new Vector3(3f, 4f, 0.3f));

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

            Frames(60);
            int native = _world.NativeAllocations;
            int scans = TotalScans(viewers);
            int rays = _world.RaysCast;
            Frames(200);

            Assert.That(TotalScans(viewers), Is.GreaterThan(scans + 100), "the world kept scanning");
            Assert.That(_world.ViewersDeferred, Is.GreaterThan(0), "the budget was tight");
            Assert.That(_world.RaysCast, Is.GreaterThan(rays + 1000), "and casting rays");
            Assert.That(_world.NativeAllocations, Is.EqualTo(native), "no native memory after warm-up");

            // The counter is process-wide: now and then a few KB of the editor's other threads land in a window. A per-tick allocation shows in
            // every window, so the quietest of three windows is what counts.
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
