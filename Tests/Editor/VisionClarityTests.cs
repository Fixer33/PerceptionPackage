using System.Collections.Generic;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Vision step 3 (design 7.0): clarity, results, events, sink and the synchronous queries. A viewer at the origin looks along +Z with
    /// wide cones (main 60 degrees / 50 m, peripheral 120 degrees / 20 m, no vertical limit, full clarity up to 2 m).
    /// </summary>
    public class VisionClarityTests
    {
        private sealed class CountingSink : IStimulusSink
        {
            public int Count;
            public Stimulus Last;

            public void Receive(in Stimulus stimulus)
            {
                Count++;
                Last = stimulus;
            }
        }

        private sealed class FixedModel : IClarityModel
        {
            public ClarityFactors Compute(in ClarityInput input)
            {
                ClarityFactors factors = ClarityFactors.One;
                factors.Total = 0.25f;
                return factors;
            }
        }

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

        private VisionViewer AddViewer(Vector3 position = default, Quaternion rotation = default)
        {
            var viewer = Own(new GameObject("Viewer (test)").AddComponent<VisionViewer>());
            viewer.transform.SetPositionAndRotation(position, rotation.w == 0f ? Quaternion.identity : rotation);
            viewer.Profile = _profile;
            viewer.ScanInterval = 0f;
            viewer.Register();
            _viewers.Add(viewer);
            return viewer;
        }

        private VisionTarget AddTarget(Vector3 position)
        {
            var target = Own(new GameObject("Target (test)").AddComponent<VisionTarget>());
            target.transform.position = position;
            target.Register();
            _targets.Add(target);
            return target;
        }

        private BoxCollider AddBox(Vector3 center, Vector3 size, PerceptionMaterialData material = null)
        {
            var go = Own(new GameObject("Box (test)"));
            go.transform.position = center;
            go.AddComponent<BoxCollider>().size = size;
            if (material != null)
                go.AddComponent<PerceptionMaterial>().Data = material;
            Physics.SyncTransforms();
            return go.GetComponent<BoxCollider>();
        }

        private BoxCollider AddGlassPane(float z, float transmission)
        {
            PerceptionMaterialData data = Own(PerceptionMaterialData.Create(0.5f));
            data.SetSight(true, transmission);
            return AddBox(new Vector3(0f, 0f, z), new Vector3(4f, 4f, 0.05f), data);
        }

        private static void AddPoint(VisionTarget target, Vector3 position, float weight)
        {
            var point = new GameObject("Point (test)").transform;
            point.SetParent(target.transform, true);
            point.position = position;
            target.AddPoint(point, weight);
        }

        private VisibleTarget SeenBy(VisionViewer viewer, VisionTarget target)
        {
            _world.Tick();
            Assert.That(viewer.TryGetVisible(target, out VisibleTarget seen), Is.True, "the viewer does not see the target");
            return seen;
        }

        // ---- the factors ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void InFrontNear_ClarityIsOne()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 2f));

            VisibleTarget seen = SeenBy(viewer, target);

            Assert.That(seen.Visible, Is.True);
            Assert.That(seen.Clarity, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(seen.Cone, Is.EqualTo(VisionCone.Main));
            Assert.That(seen.Distance, Is.EqualTo(2f).Within(1e-3f));
            Assert.That(seen.Angle, Is.EqualTo(0f).Within(0.1f));
            Assert.That(seen.VisibleMask, Is.EqualTo(1u));
            Assert.That(seen.Factors.Light, Is.EqualTo(1f));
            Assert.That(seen.Factors.StealthZone, Is.EqualTo(1f));
        }

        [Test]
        public void Far_ClarityFallsLinearlyToTheRadius()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 26f)); // 24 of the 48 m between full clarity (2) and the radius (50)

            VisibleTarget seen = SeenBy(viewer, target);

            Assert.That(seen.Factors.Distance, Is.EqualTo(0.5f).Within(1e-3f));
            Assert.That(seen.Clarity, Is.EqualTo(0.5f).Within(1e-3f));
        }

        [Test]
        public void HalfCovered_PartsIsTheWeightShareOfTheVisiblePoints()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 5f));
            AddPoint(target, new Vector3(-1f, 0f, 5f), 1f);
            AddPoint(target, new Vector3(1f, 0f, 5f), 3f);
            AddBox(new Vector3(-0.6f, 0f, 3f), new Vector3(0.5f, 2f, 0.2f)); // hides the weight 1 point only

            VisibleTarget seen = SeenBy(viewer, target);

            Assert.That(seen.Factors.Parts, Is.EqualTo(0.75f).Within(1e-4f));
            Assert.That(seen.VisibleMask, Is.EqualTo(2u));
            Assert.That(seen.Clarity, Is.EqualTo(seen.Factors.Product()).Within(1e-4f));
        }

        [Test]
        public void OnlyTheHeadOverACrate_ClarityIsLow()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 6f));
            AddPoint(target, new Vector3(0f, 1.7f, 6f), 1f);
            AddPoint(target, new Vector3(0f, 1.2f, 6f), 3f);
            AddPoint(target, new Vector3(0f, 0.4f, 6f), 2f);
            AddBox(new Vector3(0f, 0.1f, 3f), new Vector3(3f, 1.2f, 0.5f)); // hides the rays to the two lower points, not the head's

            VisibleTarget seen = SeenBy(viewer, target);

            Assert.That(seen.Factors.Parts, Is.EqualTo(1f / 6f).Within(1e-4f));
            Assert.That(seen.Clarity, Is.LessThan(0.2f));
        }

        [Test]
        public void BehindGlass_TransmissionLowersClarity()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 2f));
            float clear = SeenBy(viewer, target).Clarity;
            AddGlassPane(1f, 0.5f);

            VisibleTarget seen = SeenBy(viewer, target);

            Assert.That(seen.Factors.Parts, Is.EqualTo(1f).Within(1e-4f));
            Assert.That(seen.Factors.Transmission, Is.EqualTo(0.5f).Within(1e-4f));
            Assert.That(seen.Clarity, Is.EqualTo(clear * 0.5f).Within(1e-3f));
        }

        [Test]
        public void Peripheral_ClarityIsMultipliedByThePeripheralFactor()
        {
            VisionViewer viewer = AddViewer();
            float angle = 80f * Mathf.Deg2Rad; // outside the main cone (60), inside the peripheral one (120)
            VisionTarget target = AddTarget(new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle)) * 2f);

            VisibleTarget seen = SeenBy(viewer, target);

            Assert.That(seen.Cone, Is.EqualTo(VisionCone.Peripheral));
            Assert.That(seen.Angle, Is.EqualTo(80f).Within(0.1f));
            Assert.That(seen.Factors.Cone, Is.EqualTo(0.4f).Within(1e-4f));
            Assert.That(seen.Clarity, Is.EqualTo(0.4f).Within(1e-3f));
        }

        [Test]
        public void Visibility_ScalesClarityAndZeroHidesTheTarget()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 2f));

            target.Visibility = 0.5f;
            Assert.That(SeenBy(viewer, target).Clarity, Is.EqualTo(0.5f).Within(1e-4f));

            target.Visibility = 0f;
            _world.Tick();
            Assert.That(viewer.TryGetVisible(target, out _), Is.False);
            Assert.That(viewer.Visible, Is.Empty);
        }

        [Test]
        public void CustomModel_DecidesTheClarity()
        {
            VisionViewer viewer = AddViewer();
            viewer.ClarityModel = new FixedModel();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 20f));

            Assert.That(SeenBy(viewer, target).Clarity, Is.EqualTo(0.25f));
        }

        [Test]
        public void Clearest_IsTheHighestClarity()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget far = AddTarget(new Vector3(0f, 0f, 30f));
            VisionTarget near = AddTarget(new Vector3(1f, 0f, 3f));
            _world.Tick();

            Assert.That(viewer.Visible.Count, Is.EqualTo(2));
            Assert.That(viewer.TryGetClearest(out VisibleTarget clearest), Is.True);
            Assert.That(clearest.Target, Is.SameAs(near));
            Assert.That(viewer.TryGetVisible(far, out VisibleTarget farSeen), Is.True);
            Assert.That(farSeen.Clarity, Is.LessThan(clearest.Clarity));
        }

        // ---- events and the sink -------------------------------------------------------------------------------------------------------

        [Test]
        public void Events_FireOnceOnSeenAndOnceOnLost()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 5f));
            var seen = new List<VisibleTarget>();
            var lost = new List<VisionTarget>();
            viewer.TargetSeen += seen.Add;
            viewer.TargetLost += lost.Add;

            _world.Tick();
            _world.Tick();
            _world.Tick();
            Assert.That(seen.Count, Is.EqualTo(1));
            Assert.That(seen[0].Target, Is.SameAs(target));
            Assert.That(lost, Is.Empty);

            target.transform.position = new Vector3(0f, 0f, -5f); // behind the viewer
            _world.Tick();
            _world.Tick();
            Assert.That(lost, Is.EqualTo(new[] { target }));
            Assert.That(seen.Count, Is.EqualTo(1));
            Assert.That(viewer.Visible, Is.Empty);

            target.transform.position = new Vector3(0f, 0f, 5f);
            _world.Tick();
            Assert.That(seen.Count, Is.EqualTo(2), "seen again after it was lost");
        }

        [Test]
        public void Events_SeveralTargetsComingAndGoing_EachIsSeenAndLostInTurn_VisibleStaysTheTruth()
        {
            VisionViewer viewer = AddViewer();
            var targets = new List<VisionTarget>();
            for (int i = 0; i < 6; i++)
                targets.Add(AddTarget(new Vector3(i - 2.5f, 0f, 6f)));
            var inView = new HashSet<VisionTarget>();
            int events = 0;
            viewer.TargetSeen += seen =>
            {
                Assert.That(inView.Add(seen.Target), Is.True, "seen twice without being lost in between");
                events++;
            };
            viewer.TargetLost += lost =>
            {
                Assert.That(inView.Remove(lost), Is.True, "lost without having been seen");
                events++;
            };

            // Every frame a different subset sits behind the viewer (out of both cones, so its pairs are dropped and come back).
            for (int frame = 0; frame < 40; frame++)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    bool away = ((frame / (i + 1)) & 1) == 1;
                    targets[i].transform.position = new Vector3(i - 2.5f, 0f, away ? -6f : 6f);
                }

                _world.Tick();
                var expected = new HashSet<VisionTarget>();
                for (int i = 0; i < targets.Count; i++)
                {
                    if (targets[i].transform.position.z > 0f)
                        expected.Add(targets[i]);
                }

                Assert.That(new HashSet<VisionTarget>(inView), Is.EquivalentTo(expected), $"events match who is in front, frame {frame}");
                Assert.That(viewer.Visible.Count, Is.EqualTo(expected.Count), $"Visible matches, frame {frame}");
                for (int v = 0; v < viewer.Visible.Count; v++)
                    Assert.That(expected, Does.Contain(viewer.Visible[v].Target));
            }

            Assert.That(events, Is.GreaterThan(20), "targets kept coming and going");
        }

        [Test]
        public void Lost_FiresWhenACoverAppears()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 5f));
            int lost = 0;
            viewer.TargetLost += _ => lost++;
            _world.Tick();

            AddBox(new Vector3(0f, 0f, 3f), new Vector3(3f, 3f, 0.3f));
            _world.Tick();

            Assert.That(lost, Is.EqualTo(1));
            Assert.That(viewer.TryGetVisible(target, out _), Is.False);
        }

        [Test]
        public void DisablingTheViewer_LosesWhatItSaw()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 5f));
            var lost = new List<VisionTarget>();
            viewer.TargetLost += lost.Add;
            _world.Tick();

            viewer.Unregister();

            Assert.That(lost, Is.EqualTo(new[] { target }));
            Assert.That(viewer.Visible, Is.Empty);
        }

        [Test]
        public void Sink_ReceivesEveryVisibleTargetOnEveryCompletedScan()
        {
            VisionViewer viewer = AddViewer();
            var sink = new CountingSink();
            viewer.Sink = sink;
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 2f));
            target.Faction = Own(ScriptableObject.CreateInstance<Faction>());
            AddTarget(new Vector3(1f, 0f, 4f));

            _world.Tick();
            Assert.That(sink.Count, Is.EqualTo(2));
            _world.Tick();
            Assert.That(sink.Count, Is.EqualTo(4), "also targets that were seen before");
        }

        [Test]
        public void ToStimulus_IsVisionWithClarityAsStrength()
        {
            VisionViewer viewer = AddViewer();
            var sink = new CountingSink();
            viewer.Sink = sink;
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 26f));
            Faction faction = Own(ScriptableObject.CreateInstance<Faction>());
            target.Faction = faction;

            VisibleTarget seen = SeenBy(viewer, target);
            Stimulus stimulus = seen.ToStimulus();

            Assert.That(stimulus.Sense, Is.EqualTo(StimulusSense.Vision));
            Assert.That(stimulus.Source, Is.SameAs(target));
            Assert.That(stimulus.Faction, Is.SameAs(faction));
            Assert.That(stimulus.Strength, Is.EqualTo(seen.Clarity));
            Assert.That(stimulus.Position, Is.EqualTo(target.transform.position));
            Assert.That(sink.Last.Strength, Is.EqualTo(seen.Clarity));
        }

        // ---- synchronous queries -------------------------------------------------------------------------------------------------------

        [Test]
        public void Evaluate_MatchesTheScannedResult()
        {
            VisionViewer viewer = AddViewer();
            VisionTarget target = AddTarget(new Vector3(0.5f, 0f, 9f));
            AddPoint(target, new Vector3(-1f, 0f, 9f), 1f);
            AddPoint(target, new Vector3(0f, 1f, 9f), 2f);
            AddPoint(target, new Vector3(1.5f, 0f, 9f), 3f);
            AddBox(new Vector3(-0.55f, 0f, 5f), new Vector3(0.5f, 2f, 0.2f));
            AddGlassPane(3f, 0.6f);

            VisibleTarget scanned = SeenBy(viewer, target);
            bool visible = _world.Evaluate(viewer.EyePosition, viewer.EyeRotation, _profile, target, out VisibleTarget evaluated);

            Assert.That(visible, Is.True);
            Assert.That(evaluated.Clarity, Is.EqualTo(scanned.Clarity).Within(1e-5f));
            Assert.That(evaluated.VisibleMask, Is.EqualTo(scanned.VisibleMask));
            Assert.That(evaluated.Distance, Is.EqualTo(scanned.Distance).Within(1e-4f));
            Assert.That(evaluated.Cone, Is.EqualTo(scanned.Cone));
            Assert.That(evaluated.Factors.Parts, Is.EqualTo(scanned.Factors.Parts).Within(1e-5f));
        }

        [Test]
        public void Evaluate_NotSeen_ReturnsFalse()
        {
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 5f));
            AddBox(new Vector3(0f, 0f, 3f), new Vector3(3f, 3f, 0.3f));

            Assert.That(_world.Evaluate(Vector3.zero, Quaternion.identity, _profile, target, out VisibleTarget behindWall), Is.False);
            Assert.That(behindWall.Clarity, Is.EqualTo(0f));
            Assert.That(_world.Evaluate(Vector3.zero, Quaternion.Euler(0f, 180f, 0f), _profile, AddTarget(new Vector3(0f, 0f, 5f)),
                out VisibleTarget behind), Is.False);
            Assert.That(behind.Cone, Is.EqualTo(VisionCone.None));
        }

        [Test]
        public void Evaluate_UsesTheGivenModel()
        {
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 5f));

            _world.Evaluate(Vector3.zero, Quaternion.identity, _profile, target, out VisibleTarget result, new FixedModel());

            Assert.That(result.Clarity, Is.EqualTo(0.25f));
        }

        [Test]
        public void WhoSees_ListsOnlyTheViewersThatSee()
        {
            VisionViewer facing = AddViewer(new Vector3(0f, 0f, 0f));
            VisionViewer away = AddViewer(new Vector3(1f, 0f, 0f), Quaternion.Euler(0f, 180f, 0f));
            VisionViewer blocked = AddViewer(new Vector3(-3f, 0f, 0f));
            VisionTarget target = AddTarget(new Vector3(0f, 0f, 8f));
            AddBox(new Vector3(-1.5f, 0f, 4f), new Vector3(1f, 3f, 0.3f));
            _world.Tick();

            var results = new List<VisionViewer> { away };
            int count = _world.WhoSees(target, results);

            Assert.That(count, Is.EqualTo(1));
            Assert.That(results, Is.EqualTo(new[] { facing }));
            Assert.That(results.Contains(away), Is.False);
            Assert.That(results.Contains(blocked), Is.False);
        }

        // ---- allocations ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void Results_AfterWarmUp_AllocateNoManagedMemory()
        {
            var sink = new CountingSink();
            int events = 0;
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 6; i++)
            {
                VisionViewer viewer = AddViewer(new Vector3(i * 2f, 0f, 0f));
                viewer.ScanInterval = i % 2 == 0 ? 0f : 0.2f;
                viewer.Sink = sink;
                viewer.TargetSeen += _ => events++;
                viewer.TargetLost += _ => events++;
                viewers.Add(viewer);
            }

            var targets = new List<VisionTarget>();
            for (int i = 0; i < 10; i++)
            {
                VisionTarget target = AddTarget(new Vector3(i * 2f - 2f, 0f, 8f + i % 4));
                for (int p = 0; p < 3; p++)
                    AddPoint(target, target.transform.position + Vector3.up * (p * 0.4f), p + 1f);
                targets.Add(target);
            }

            AddGlassPane(4f, 0.5f);
            AddBox(new Vector3(8f, 0f, 4f), new Vector3(3f, 4f, 0.3f));
            var witnesses = new List<VisionViewer>();

            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = 0;
            int frame = 0;

            void Frames(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    // Targets drift in and out of the cones so seen / lost events keep firing.
                    float shift = Mathf.Sin(++frame * 0.2f) * 6f;
                    for (int t = 0; t < targets.Count; t += 2)
                        targets[t].transform.position = new Vector3(t * 2f - 2f + shift, 0f, 8f + t % 4);

                    _world.AdvanceManualTime(0.05f);
                    long before = gc.CurrentValue;
                    _world.Tick();
                    _world.Collect();
                    _world.WhoSees(targets[1], witnesses);
                    viewers[0].TryGetClearest(out _);
                    _world.Evaluate(Vector3.zero, Quaternion.identity, _profile, targets[2], out _);
                    allocated += gc.CurrentValue - before;
                }
            }

            Frames(80);
            int warmEvents = events;
            Frames(200);
            Assert.That(events, Is.GreaterThan(warmEvents), "targets kept coming and going");
            Assert.That(sink.Count, Is.GreaterThan(100), "the sink kept receiving");

            long quietest = long.MaxValue;
            for (int window = 0; window < 3; window++)
            {
                allocated = 0;
                Frames(200);
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(quietest, Is.LessThan(1024), "no managed allocation per tick in steady state (bytes over 200 ticks)");
        }

        /// <summary>
        /// Churn: every frame some pairs enter a cone and some leave (new pooled records, dropped records, seen and lost events, sink,
        /// results rebuilt, see-through follow-ups), the way a crowd walking past guards would. After warm-up (the pools, lists and
        /// dictionaries have reached the size of the scene) it must allocate nothing.
        /// </summary>
        [Test]
        public void Churn_PairsEnteringAndLeavingCones_AllocateNoManagedMemory_AfterWarmUp()
        {
            var sink = new CountingSink();
            int seenEvents = 0;
            int lostEvents = 0;
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 8; i++)
            {
                VisionViewer viewer = AddViewer(new Vector3(i * 3f, 0f, 0f), Quaternion.Euler(0f, (i % 3 - 1) * 20f, 0f));
                viewer.ScanInterval = i % 3 == 0 ? 0f : 0.1f;
                viewer.Sink = i % 2 == 0 ? sink : null;
                viewer.TargetSeen += _ => seenEvents++;
                viewer.TargetLost += _ => lostEvents++;
                viewers.Add(viewer);
            }

            var targets = new List<VisionTarget>();
            for (int i = 0; i < 14; i++)
            {
                VisionTarget target = AddTarget(new Vector3(i * 2f, 0f, 10f));
                for (int p = 0; p < 4; p++)
                    AddPoint(target, target.transform.position + Vector3.up * (p * 0.5f), p + 1f);
                targets.Add(target);
            }

            AddGlassPane(5f, 0.5f);
            // The wall has a material: in edit mode PerceptionMaterial.Find is not cached (it is while playing), and a collider without one
            // makes the editor allocate a "missing component" object on every lookup. That is the editor's, not vision's.
            AddBox(new Vector3(12f, 0f, 6f), new Vector3(4f, 4f, 0.3f), Own(PerceptionMaterialData.Create(0.9f)));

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
                        // Each target swings through the cones on its own period, in and out of range, in front of and behind the cover.
                        float phase = frame * (0.05f + t * 0.011f) + t;
                        targets[t].transform.position = new Vector3(t * 2f - 4f + Mathf.Sin(phase) * 12f, 0f, Mathf.Cos(phase * 0.7f) * 30f);
                    }

                    _world.AdvanceManualTime(0.05f);
                    long before = gc.CurrentValue;
                    _world.Tick();
                    _world.Collect();
                    allocated += gc.CurrentValue - before;
                }
            }

            // Warm-up: bring the scene to its largest. Every target in front of all viewers at once and behind the pane (the most pairs and
            // follow-up rays: the pooled records and works reach the scene's size), then every target in front of each viewer in turn (each
            // viewer's lists reach the most targets it can see at once). Pools, lists and dictionaries only ever grow to that high-water mark.
            void Gather(Vector3 center)
            {
                for (int t = 0; t < targets.Count; t++)
                    targets[t].transform.position = center + new Vector3((t - 7) * 0.2f, 0f, t * 0.1f);
                for (int i = 0; i < 3; i++)
                {
                    _world.AdvanceManualTime(0.2f);
                    _world.Tick();
                    _world.Collect();
                }
            }

            Gather(new Vector3(1f, 0f, 8f));
            Gather(new Vector3(8f, 0f, 7f));
            foreach (VisionViewer viewer in viewers)
                Gather(viewer.transform.position + viewer.transform.forward * 6f);

            Frames(150);
            int native = _world.NativeAllocations;
            int seen0 = seenEvents;
            int lost0 = lostEvents;
            int sunk0 = sink.Count;

            // The counter is process-wide: a few hundred bytes of the editor's other threads land in some windows. A per-tick or per-event
            // allocation lands in every one of them, so the quietest of many short windows is what counts.
            long quietest = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                allocated = 0;
                Frames(60);
                windows.Append(allocated).Append(' ');
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(seenEvents - seen0, Is.GreaterThan(30), "targets kept entering the cones");
            Assert.That(lostEvents - lost0, Is.GreaterThan(30), "and leaving them");
            Assert.That(sink.Count - sunk0, Is.GreaterThan(100), "the sink kept receiving");
            Assert.That(_world.NativeAllocations, Is.EqualTo(native), "no native memory after warm-up");
            Assert.That(quietest, Is.LessThan(128), $"no managed allocation while pairs enter and leave (bytes per window of 60 ticks: {windows})");
        }
    }
}
