using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using Unity.Jobs;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Phase 4 of the hearing module (design 6.8): listener fields. Sound paths are symmetric, so one fill from a listener's ear answers
    /// every noise near it with a cell lookup; a pulse every listener has covered needs no fill of its own.
    /// </summary>
    [TestFixture(0.5f, 5)]
    [TestFixture(1f, 5)]
    public sealed class ListenerFieldTests : HearingTestBase
    {
        private const float Threshold = 20f;
        private const float HutHalf = 2.5f;
        private static readonly Dictionary<string, (float level, float path, float perceived, float angle, int pairs)> MaxDiff = new();

        private readonly float _cellSize;
        private readonly int _subdivisions;

        public ListenerFieldTests(float cellSize, int subdivisions)
        {
            _cellSize = cellSize;
            _subdivisions = subdivisions;
        }

        [TearDown]
        public void OpenTheGate()
        {
            Interlocked.Exchange(ref GateJob.Open, 1);
            if (World != null)
                World.FillDependency = default;
        }

        [OneTimeTearDown]
        public void WriteSymmetryReport()
        {
            if (MaxDiff.Count == 0)
                return;
            var report = new StringBuilder();
            report.AppendLine("# Listener field vs emitter fill (max difference per fixture)");
            report.AppendLine();
            report.AppendLine("| Fixture | Pairs | Level dB | Path m | Perceived m | Perceived direction deg |");
            report.AppendLine("|---|---|---|---|---|---|");
            foreach (KeyValuePair<string, (float level, float path, float perceived, float angle, int pairs)> pair in MaxDiff)
                report.AppendLine($"| {pair.Key} | {pair.Value.pairs} | {pair.Value.level:F3} | {pair.Value.path:F3} | {pair.Value.perceived:F3} | {pair.Value.angle:F1} |");
            report.AppendLine();
            report.AppendLine("Known asymmetric pairs (emitter model, 6.3a):");
            report.AppendLine(Asymmetric.ToString());
            Asymmetric.Clear();
            string path = Path.Combine(Application.dataPath, "..", "Logs", "Perception Listener Fields.md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, report.ToString());
            UnityEngine.Debug.Log(report.ToString());
            MaxDiff.Clear();
        }

        // ---- symmetry ----------------------------------------------------------------------------------------------------------------

        [Test]
        public void Symmetry_TestHouse_ListenerFieldMatchesEmitterFill()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            Vector3 P(string name) => house.Points[name];

            var pairs = new List<(string name, Vector3 source, Vector3 ear, float db, float radius)>();
            void Both(string name, string a, string b, float db, float radius = 40f)
            {
                pairs.Add(($"{name} {a}->{b}", P(a) + Feet, P(b), db, radius));
                pairs.Add(($"{name} {b}->{a}", P(b) + Feet, P(a), db, radius));
            }

            Both("same room", "A", "A far", 55f);
            Both("doorway", "A", "B", 55f);
            Both("doorway", "A far", "B", 70f);
            Both("closed door", "B", "C", 75f);
            Both("vent", "A", "D", 70f);
            Both("stairs", "B", "E", 70f);
            Both("solid wall", "D", "E", 85f);
            Both("two rooms", "C", "A", 85f);
            Both("street", "Outside", "B", 120f, 60f);
            Both("street", "Outside", "A", 110f, 60f);
            pairs.Add(("street->street", P("Outside") + Feet, P("Outside") + new Vector3(6f, 0f, 0f), 55f, 40f));
            pairs.Add(("doorway (ear at the doorway)", P("A") + Feet, P("Doorway A-B") + new Vector3(0.6f, -1f, 0.4f), 55f, 40f));
            pairs.Add(("room off-axis", P("B") + new Vector3(2f, 0f, 1f) + Feet, P("A") + new Vector3(-1f, 0f, -2f), 65f, 40f));

            CheckPairs($"test house {_cellSize} m", pairs);
        }

        [Test]
        public void Symmetry_Huts_ListenerFieldMatchesEmitterFill()
        {
            Bounds a = BuildHut(new Vector3(0f, 0f, 0f), doorOnPlusX: true);
            Bounds b = BuildHut(new Vector3(12f, 0f, 0f), doorOnPlusX: false);
            BakeAndLoad(new[] { a, b }, _cellSize, _subdivisions, Threshold);

            Vector3 inA = Vector3.zero;
            Vector3 inB = new(12f, 0f, 0.5f);
            Vector3 front = new(HutHalf + 4f, 0f, 0f);
            Vector3 behind = new(-HutHalf - 3f, 0f, 1f);
            var pairs = new List<(string name, Vector3 source, Vector3 ear, float db, float radius)>
            {
                ("hut A -> hut B", inA + Feet, inB, 70f, 60f),
                ("hut B -> hut A", inB + Feet, inA, 70f, 60f),
                ("hut A -> in front", inA + Feet, front, 70f, 60f),
                ("in front -> hut A", front + Feet, inA, 70f, 60f),
                // Known asymmetry of the emitter model (6.3a): a fill that starts indoors gets a second open-air leg (out of A's door,
                // into hut B, out of B's door toward the ear, straight through hut A), a fill that starts outdoors gets one. These two are
                // checked against the emitter fill of the mirrored pair (the same fill), and the gap is reported.
                ("~hut A -> behind (wall)", inA + Feet, behind, 110f, 60f),
                ("~behind -> hut A (wall)", behind + Feet, inA, 110f, 60f),
                ("hut A corner -> hut B corner", new Vector3(1.5f, 0f, 1.5f) + Feet, new Vector3(10.5f, 0f, -1.5f), 75f, 60f),
                ("hut B corner -> hut A corner", new Vector3(10.5f, 0f, -1.5f) + Feet, new Vector3(1.5f, 0f, 1.5f), 75f, 60f),
            };

            CheckPairs($"huts {_cellSize} m", pairs);
        }

        /// <summary>
        /// For each pair: the emitter fill's result (listener fields off) and the listener field's (on, the event has no fill of its own)
        /// must agree: heard or not, level within 0.5 dB, path within a cell, perceived position on the same cell or a neighbour.
        /// </summary>
        private void CheckPairs(string fixture, List<(string name, Vector3 source, Vector3 ear, float db, float radius)> pairs)
        {
            World.ListenerFieldBudgetDb = 110f; // big enough to cover the street gunshots too
            World.ListenerFieldRadius = 60f;
            float maxLevel = 0f, maxPath = 0f, maxPerceived = 0f, maxAngle = 0f;
            var failures = new StringBuilder();
            int heardPairs = 0;
            foreach ((string name, Vector3 source, Vector3 ear, float db, float radius) in pairs)
            {
                bool heardEmitter = HearWith(ListenerFieldsMode.Off, source, ear, db, radius, out HeardNoise emitter, out bool ownField);
                Assert.That(ownField, $"{name}: listener fields off must fill");
                bool heardListener = HearWith(ListenerFieldsMode.On, source, ear, db, radius, out HeardNoise listener, out ownField);
                Assert.That(ownField, Is.False, $"{name}: the listener field should cover it (no fill of its own)");

                if (name.StartsWith("~"))
                {
                    // The listener field is the emitter fill of the mirrored pair: a source at the ear, an ear at the source.
                    float sameDirection = heardEmitter && heardListener ? Mathf.Abs(emitter.LevelDb - listener.LevelDb) : float.NaN;
                    Vector3 earOffset = Ear; // a listener's ear is 1.5 m above its feet
                    bool heardMirror = HearWith(ListenerFieldsMode.Off, ear + earOffset, source - earOffset, db, radius, out HeardNoise mirror, out _);
                    Asymmetric.AppendLine($"{fixture} {name}: emitter {Describe(heardEmitter, emitter)}, listener field {Describe(heardListener, listener)}, " +
                                          $"emitter of the mirrored pair {Describe(heardMirror, mirror)} (same-direction gap {sameDirection:F2} dB)");
                    if (heardMirror != heardListener || (heardMirror && Mathf.Abs(mirror.LevelDb - listener.LevelDb) > 0.5f))
                        failures.AppendLine($"{name}: listener field {Describe(heardListener, listener)} vs mirrored emitter {Describe(heardMirror, mirror)}");
                    continue;
                }

                if (heardEmitter != heardListener)
                {
                    failures.AppendLine($"{name}: emitter {(heardEmitter ? $"{emitter.LevelDb:F2} dB" : "not heard")}, " +
                                        $"listener field {(heardListener ? $"{listener.LevelDb:F2} dB" : "not heard")}");
                    continue;
                }

                if (!heardEmitter)
                    continue;
                heardPairs++;
                float level = Mathf.Abs(emitter.LevelDb - listener.LevelDb);
                float path = Mathf.Abs(emitter.PathLength - listener.PathLength);
                float perceived = Vector3.Distance(emitter.PerceivedPosition, listener.PerceivedPosition);
                // Equal-cost routes break ties differently in the two fills, so the walk can stop a cell or two apart along the same
                // opening (e.g. another height in a doorway): the same cell or a neighbour, or the same direction from the ear.
                Vector3 earPosition = ear + Ear;
                float angle = Vector3.Angle(emitter.PerceivedPosition - earPosition, listener.PerceivedPosition - earPosition);
                if (perceived <= 1.75f * _cellSize)
                    angle = 0f;
                maxLevel = Mathf.Max(maxLevel, level);
                maxPath = Mathf.Max(maxPath, path);
                maxPerceived = Mathf.Max(maxPerceived, perceived);
                maxAngle = Mathf.Max(maxAngle, angle);
                if (level > 0.5f || path > _cellSize + 0.01f || angle > 20f)
                {
                    failures.AppendLine($"{name}: level {emitter.LevelDb:F2} vs {listener.LevelDb:F2} dB, path {emitter.PathLength:F2} vs " +
                                        $"{listener.PathLength:F2} m, material {emitter.MaterialLoss:F2} vs {listener.MaterialLoss:F2} dB, perceived " +
                                        $"{emitter.PerceivedPosition} vs {listener.PerceivedPosition}");
                }
            }

            MaxDiff[fixture] = (maxLevel, maxPath, maxPerceived, maxAngle, pairs.Count);
            UnityEngine.Debug.Log($"[Listener fields] {fixture}: {pairs.Count} pairs ({heardPairs} heard), max level {maxLevel:F3} dB, " +
                                  $"path {maxPath:F3} m, perceived {maxPerceived:F3} m / {maxAngle:F1} deg\n{failures}");
            Assert.That(heardPairs, Is.GreaterThan(pairs.Count / 2), "most pairs should be heard");
            Assert.That(failures.Length, Is.Zero, failures.ToString());
        }

        private static readonly StringBuilder Asymmetric = new();

        private static string Describe(bool heard, HeardNoise noise) =>
            heard ? $"{noise.LevelDb:F2} dB (path {noise.PathLength:F2} m, material {noise.MaterialLoss:F2} dB)" : "not heard";

        private bool HearWith(ListenerFieldsMode mode, Vector3 source, Vector3 earFeet, float db, float radius, out HeardNoise heard, out bool ownField)
        {
            RemoveListeners();
            World.ClearEvents();
            World.ListenerFields = mode;
            NoiseListener listener = AddListener(earFeet, Threshold);
            NoiseEvent noise = World.Emit(source, db, radius, 1f);
            Assert.That(noise, Is.Not.Null, "not released");
            ownField = noise.HasOwnField;
            listener.Refresh();
            heard = listener.Heard.Count > 0 ? listener.Heard[0] : default;
            return listener.Heard.Count > 0;
        }

        // ---- coverage at emit --------------------------------------------------------------------------------------------------------

        [Test]
        public void CoveredFootstep_StartsNoFill_AndIsHeardTheSameFrame()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            Assert.That(World.HasListenerField(listener));

            int fills = World.EmitterFillsStarted;
            var timer = Stopwatch.StartNew();
            NoiseEvent step = World.Emit(house.Points["A"] + Feet, 55f, 40f, 0.3f);
            listener.Refresh();
            double mainMs = timer.Elapsed.TotalMilliseconds;

            Assert.That(step, Is.Not.Null);
            Assert.That(step.HasOwnField, Is.False);
            Assert.That(step.IsComplete, "a covered pulse is complete at once");
            Assert.That(World.EmitterFillsStarted, Is.EqualTo(fills), "no emitter fill");
            Assert.That(World.PooledFieldsInUse, Is.Zero);
            Assert.That(listener.Heard, Has.Count.EqualTo(1), "heard the same frame, without a Tick");
            Assert.That(listener.Heard[0].EventId, Is.EqualTo(step.Id));
            Assert.That(mainMs, Is.LessThan(10.0), "emit + sample on the main thread (no fill to schedule)");

            // The event ends like any pulse.
            World.AdvanceManualTime(1f);
            World.Tick();
            Assert.That(World.IsActive(step.Id), Is.False);
        }

        [Test]
        public void LoudNoiseBeyondBudget_StillFills_ForTheUncoveredListenersOnly()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            NoiseListener withField = AddListener(house.Points["B"], Threshold);
            NoiseListener without = AddListener(house.Points["A far"], Threshold);
            without.ListenerField = ListenerFieldOverride.Never;
            World.Tick();
            Assert.That(World.HasListenerField(withField));
            Assert.That(World.HasListenerField(without), Is.False);

            // A footstep: covered for one listener, so the fill targets only the other one.
            int fills = World.EmitterFillsStarted;
            NoiseEvent step = World.Emit(house.Points["A"] + Feet, 55f, 40f, 0.3f);
            Assert.That(World.EmitterFillsStarted, Is.EqualTo(fills + 1));
            Assert.That(step.HasOwnField);
            Assert.That(World.TargetScratch, Has.Count.EqualTo(1), "only the uncovered listener is a stop target");
            Assert.That(World.TargetScratch[0].cell, Is.EqualTo(World.View.WorldToCell(without.EarPosition)));
            withField.Refresh();
            without.Refresh();
            Assert.That(withField.Heard, Has.Count.EqualTo(1), "heard through its field");
            Assert.That(without.Heard, Has.Count.EqualTo(1), "heard through the event's fill");

            // A gunshot needs more than the 70 dB budget: nobody is covered, it fills for both.
            World.ClearEvents();
            fills = World.EmitterFillsStarted;
            NoiseEvent shot = World.Emit(house.Points["A"] + Feet, 120f, 60f, 0.3f);
            Assert.That(World.EmitterFillsStarted, Is.EqualTo(fills + 1));
            Assert.That(shot.HasOwnField);
            Assert.That(World.TargetScratch, Has.Count.EqualTo(2));
            withField.Refresh();
            Assert.That(withField.Heard, Has.Count.EqualTo(1));

            // Both covered: no fill.
            without.ListenerField = ListenerFieldOverride.Auto;
            World.Tick();
            World.ClearEvents();
            fills = World.EmitterFillsStarted;
            Assert.That(World.Emit(house.Points["A"] + Feet, 55f, 40f, 0.3f).HasOwnField, Is.False);
            Assert.That(World.EmitterFillsStarted, Is.EqualTo(fills));
            without.Refresh();
            Assert.That(without.Heard, Has.Count.EqualTo(1));
        }

        [Test]
        public void MixedEvent_CoveredListenerHearsIt_WhileTheFillForTheOtherRuns()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseListener withField = AddListener(house.Points["B"], Threshold);
            NoiseListener without = AddListener(house.Points["A far"], Threshold);
            without.ListenerField = ListenerFieldOverride.Never;
            World.Tick();
            World.CompleteListenerFields();

            CloseTheGate();
            NoiseEvent step = World.Emit(house.Points["A"] + Feet, 55f, 40f, 0.3f);
            Assert.That(step.HasOwnField);
            Assert.That(step.IsComplete, Is.False, "its own fill is held back");
            withField.Refresh();
            without.Refresh();
            Assert.That(withField.Heard, Has.Count.EqualTo(1), "the covered listener does not wait for the fill");
            Assert.That(without.Heard, Is.Empty, "the other one hears it once the fill is done");

            OpenTheGateNow();
            World.CompleteAllFills();
            without.Refresh();
            Assert.That(without.Heard, Has.Count.EqualTo(1));
        }

        // ---- refills -----------------------------------------------------------------------------------------------------------------

        [Test]
        public void ListenerMovesACell_Refills_OldFieldUsedMeanwhile_NeverBlocks()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            ListenerField field = World.ListenerFieldOf(listener);
            int version = field.Slot.Version;
            int fills = World.ListenerFillsStarted;
            Vector3 source = house.Points["A"] + Feet;
            float before = HeardLevel(listener, source);

            CloseTheGate();
            listener.transform.position += new Vector3(_cellSize, 0f, 0f); // one cell: the old field answers meanwhile (farther: see the stale-field tests)
            var timer = Stopwatch.StartNew();
            World.Tick();
            double tickMs = timer.Elapsed.TotalMilliseconds;
            Assert.That(World.ListenerFillsStarted, Is.EqualTo(fills + 1), "the ear changed cell: refill");
            Assert.That(field.Slot.HasPending);
            Assert.That(tickMs, Is.LessThan(5.0), "Tick never waits for the gated fill");

            World.Tick(); // one in flight at most: nothing new while it runs
            Assert.That(World.ListenerFillsStarted, Is.EqualTo(fills + 1));
            float meanwhile = HeardLevel(listener, source);
            Assert.That(meanwhile, Is.EqualTo(before).Within(0.001f), "the old field is used until the new one is in");
            Assert.That(field.Slot.Version, Is.EqualTo(version));

            OpenTheGateNow();
            var wait = Stopwatch.StartNew();
            while (field.Slot.Version == version && wait.ElapsedMilliseconds < 8000)
            {
                World.Tick();
                Thread.Sleep(1);
            }

            Assert.That(field.Slot.Version, Is.EqualTo(version + 1), "swapped in after the job");

            listener.transform.position += new Vector3(3f - _cellSize, 0f, 1.5f); // the rest of the way
            Assert.That(TickUntil(() => field.Slot.Version == version + 2), "refilled again");
            float after = HeardLevel(listener, source);
            Assert.That(after, Is.Not.EqualTo(before).Within(0.1f), "heard from the new ear position");

            // Same as the emitter fill from the new position.
            World.ListenerFields = ListenerFieldsMode.Off;
            World.Mode = HearingWorld.FillMode.Immediate;
            Assert.That(HeardLevel(listener, source), Is.EqualTo(after).Within(0.5f));
        }

        [Test]
        public void DoorChange_RefillsTheListenerField_AndTheLevelChanges()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            Transform door = house.Root.Find("Door C (closed)");
            var hinge = new GameObject("Hinge C").transform;
            hinge.SetParent(house.Root, false);
            hinge.localPosition = new Vector3(6f, 1.05f, 2f);
            door.SetParent(hinge, true);
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f); // open
            var material = door.GetComponent<PerceptionMaterial>();
            material.Dynamic = true;
            material.StationaryTime = 0f;
            material.Register();
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);

            NoiseListener listener = AddListener(house.Points["C"], Threshold);
            World.Tick();
            ListenerField field = World.ListenerFieldOf(listener);
            Assert.That(field.IsReady);
            int version = field.Slot.Version;
            int fills = World.ListenerFillsStarted;
            Vector3 source = house.Points["B"] + Feet;
            float open = HeardLevel(listener, source);

            hinge.localRotation = Quaternion.identity; // closes
            World.Tick();
            World.AdvanceManualTime(0.05f);
            World.Tick();
            Assert.That(World.ListenerFillsStarted, Is.GreaterThan(fills), "the stamp touched the field: refill");
            Assert.That(field.Slot.Version, Is.GreaterThan(version));
            float closed = HeardLevel(listener, source);
            Assert.That(closed, Is.LessThan(open - 5f), $"open {open:F1} dB, closed {closed:F1} dB");

            World.ListenerFields = ListenerFieldsMode.Off;
            Assert.That(HeardLevel(listener, source), Is.EqualTo(closed).Within(0.5f), "same as the emitter fill through the closed door");
        }


        // ---- fieldless pulses when the covering field goes away (design 6.8) ----------------------------------------------------------
        [TestCase("listener never")]
        [TestCase("world off")]
        [TestCase("auto over the limit")]
        [TestCase("budget lowered")]
        [TestCase("radius lowered")]
        public void CoveredPulse_IsStillHeard_WhenItsListenerFieldGoesAway(string how)
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            Assert.That(World.HasListenerField(listener));

            NoiseEvent pulse = World.Emit(house.Points["A"] + Feet, 55f, 40f, 30f);
            Assert.That(pulse.HasOwnField, Is.False, "covered");
            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(1));
            float level = listener.Heard[0].LevelDb;
            int fills = World.EmitterFillsStarted;

            CloseTheGate(); // the pulse's own fill is held back, so the frames in between are visible
            try
            {
                switch (how)
                {
                    case "listener never": listener.ListenerField = ListenerFieldOverride.Never; break;
                    case "world off": World.ListenerFields = ListenerFieldsMode.Off; break;
                    case "auto over the limit":
                        World.ListenerFieldMaxListeners = 1;
                        AddListener(house.Points["A far"], Threshold);
                        break;
                    case "budget lowered": World.ListenerFieldBudgetDb = 30f; break; // the pulse needs 55 - 20 = 35 dB
                    case "radius lowered": World.ListenerFieldRadius = 3f; break;
                }

                World.Tick();
                Assert.That(World.EmitterFillsStarted, Is.EqualTo(fills + 1), "the pulse got a fill of its own");
                Assert.That(pulse.HasOwnField);
                Assert.That(World.IsActive(pulse.Id), "not dropped");
            }
            finally
            {
                OpenTheGateNow();
            }

            Assert.That(TickUntil(() => pulse.IsComplete), "the fill ran");
            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(1), "heard within a frame or two of the field going away");
            Assert.That(listener.Heard[0].EventId, Is.EqualTo(pulse.Id));
            Assert.That(listener.Heard[0].LevelDb, Is.EqualTo(level).Within(0.5f));
        }

        [Test]
        public void CoveredPulse_WhenItsListenerGoesDeaf_StartsNoFill()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            NoiseEvent pulse = World.Emit(house.Points["A"] + Feet, 55f, 40f, 30f);
            Assert.That(pulse.HasOwnField, Is.False);
            int fills = World.EmitterFillsStarted;

            listener.State = SenseState.Deaf;
            World.Tick();
            Assert.That(World.HasListenerField(listener), Is.False);
            Assert.That(World.EmitterFillsStarted, Is.EqualTo(fills), "nobody can hear it: no fill");
            Assert.That(pulse.HasOwnField, Is.False);
        }

        [Test]
        public void ManyListeners_FieldsComeAndGo()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.ListenerFields = ListenerFieldsMode.On;
            for (int i = 0; i < 40; i++)
                AddListener(house.Points["A"] + new Vector3(i % 5 * 0.7f, 0f, i / 5 * 0.4f), Threshold);
            World.Tick();
            World.CompleteListenerFields();
            Assert.That(World.ListenerFieldCount, Is.EqualTo(40));

            World.ListenerFields = ListenerFieldsMode.Off;
            World.Tick();
            Assert.That(World.ListenerFieldCount, Is.Zero);
            Assert.That(World.ListenerPooledFieldsInUse, Is.Zero);
        }

        // ---- a field that is behind the listener (design 6.8) --------------------------------------------------------------------------
        [Test]
        public void StaleListenerField_IsUsedWithinOneCell_NotBeyond_AndCoveredPulsesWaitForTheRefill()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            ListenerField field = World.ListenerFieldOf(listener);
            int version = field.Slot.Version;
            Vector3 earBefore = listener.EarPosition;
            NoiseEvent pulse = World.Emit(house.Points["A"] + Feet, 55f, 40f, 30f);
            Assert.That(pulse.HasOwnField, Is.False);
            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(1));
            float level = listener.Heard[0].LevelDb;

            CloseTheGate();
            try
            {
                // One cell: the refill is pending and the old field is still good enough.
                listener.transform.position += new Vector3(_cellSize, 0f, 0f);
                World.Tick();
                Assert.That(field.Slot.HasPending, "refill in flight");
                listener.Refresh();
                Assert.That(listener.Heard, Has.Count.EqualTo(1), "used while the refill is pending");
                NoiseEvent near = World.Emit(house.Points["A far"] + Feet, 55f, 40f, 30f);
                Assert.That(near.HasOwnField, Is.False, "still covered by it");

                // A plain sample (no listener) follows the same rule: the field's own cell, or one cell off.
                var results = new List<HeardNoise>();
                World.Sample(earBefore, Threshold, results);
                Assert.That(results.Count, Is.EqualTo(2), "an ear in the cell the field was filled in uses it, refill pending or not");

                // Four cells: the field answers for the wrong place.
                listener.transform.position += new Vector3(3f * _cellSize, 0f, 0f);
                listener.Refresh();
                Assert.That(listener.Heard, Is.Empty, "not used: the covered pulses wait for the refill");
                Assert.That(World.IsActive(pulse.Id) && World.IsActive(near.Id), "and are not dropped");
                World.Sample(listener.EarPosition, Threshold, results);
                Assert.That(results, Is.Empty, "the plain overload follows the same rule");
                NoiseEvent fresh = World.Emit(house.Points["A"] + Feet + Vector3.forward, 55f, 40f, 30f);
                Assert.That(fresh.HasOwnField, "a stale field covers nothing new: it fills");
                Assert.That(World.TargetScratch, Has.Count.EqualTo(1), "its listener is the stop target");
            }
            finally
            {
                OpenTheGateNow();
            }

            Assert.That(TickUntil(() =>
            {
                listener.Refresh();
                return listener.Heard.Count == 3;
            }), "the covered pulses are heard once the refill has landed (and the new noise once its own fill is in)");
            Assert.That(field.Slot.Version, Is.GreaterThan(version));
            bool heardPulse = false;
            foreach (HeardNoise heard in listener.Heard)
                heardPulse |= heard.EventId == pulse.Id;
            Assert.That(heardPulse, "the pulse that waited");
            Assert.That(level, Is.GreaterThan(0f));
        }

        // ---- job chains (Scheduled mode, gate-based) -------------------------------------------------------------------------------------
        private (HearingTestHouse house, Transform hinge) HouseWithHingedDoorC()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            Transform door = house.Root.Find("Door C (closed)");
            var hinge = new GameObject("Hinge C").transform;
            hinge.SetParent(house.Root, false);
            hinge.localPosition = new Vector3(6f, 1.05f, 2f);
            door.SetParent(hinge, true);
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f); // open
            var material = door.GetComponent<PerceptionMaterial>();
            material.Dynamic = true;
            material.StationaryTime = 0f;
            material.Register();
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            return (house, hinge);
        }

        private bool TickUntil(System.Func<bool> done, int timeoutMs = 8000)
        {
            var wait = Stopwatch.StartNew();
            while (!done() && wait.ElapsedMilliseconds < timeoutMs)
            {
                World.Tick();
                Thread.Sleep(1);
            }

            return done();
        }

        [Test]
        public void StampScheduledWhileAListenerFillIsInFlight_WaitsForIt_AndTheFieldRefillsAfterwards()
        {
            (HearingTestHouse house, Transform hinge) = HouseWithHingedDoorC();
            NoiseListener listener = AddListener(house.Points["C"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            ListenerField field = World.ListenerFieldOf(listener);
            int version = field.Slot.Version;
            Vector3 source = house.Points["B"] + Feet;
            float open = HeardLevel(listener, source);

            CloseTheGate();
            try
            {
                listener.transform.position += new Vector3(_cellSize, 0f, 0f); // a refill, held by the gate
                World.Tick();
                Assert.That(field.Slot.HasPending);
                hinge.localRotation = Quaternion.identity; // the door closes
                var timer = Stopwatch.StartNew();
                World.Tick();
                Assert.That(timer.Elapsed.TotalMilliseconds, Is.LessThan(500.0), "never waits for the held fill");
                Assert.That(World.IsStamping, "the stamp waits for the listener fill in flight");
                Assert.That(field.Slot.HasPending);
            }
            finally
            {
                OpenTheGateNow();
            }

            Assert.That(TickUntil(() => !World.IsStamping && !field.Slot.HasPending && field.Slot.Version >= version + 2),
                "the first refill landed, the stamp touched it, so a second one followed");
            float closed = HeardLevel(listener, source);
            Assert.That(closed, Is.LessThan(open - 5f), $"open {open:F1} dB, closed {closed:F1} dB");
            World.ListenerFields = ListenerFieldsMode.Off;
            World.Mode = HearingWorld.FillMode.Immediate;
            Assert.That(HeardLevel(listener, source), Is.EqualTo(closed).Within(0.5f), "same as the emitter fill through the closed door");
        }

        [Test]
        public void FieldRetiredWhileItsFillIsPending_GivesItsBuffersBackWhenTheJobIsDone()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            Assert.That(World.ListenerPooledFieldsInUse, Is.EqualTo(1));

            CloseTheGate();
            try
            {
                listener.transform.position += new Vector3(_cellSize, 0f, 0f);
                World.Tick();
                Assert.That(World.ListenerPooledFieldsInUse, Is.EqualTo(2), "current and pending");
                listener.ListenerField = ListenerFieldOverride.Never;
                World.Tick();
                Assert.That(World.HasListenerField(listener), Is.False);
                Assert.That(World.ListenerFieldCount, Is.Zero);
                Assert.That(World.ListenerPooledFieldsInUse, Is.EqualTo(2), "the running job holds its buffers");
            }
            finally
            {
                OpenTheGateNow();
            }

            Assert.That(TickUntil(() => World.ListenerPooledFieldsInUse == 0), "given back once the job is done");
            listener.ListenerField = ListenerFieldOverride.Auto;
            Assert.That(TickUntil(() => World.HasListenerField(listener)), "and a new field can be made");
        }

        [Test]
        public void SettingsChangedWhileAFillIsPending_RefillsAfterThePendingOneLands()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            ListenerField field = World.ListenerFieldOf(listener);
            int version = field.Slot.Version;
            int fills = World.ListenerFillsStarted;
            Assert.That(field.BudgetDb, Is.EqualTo(70f));

            CloseTheGate();
            try
            {
                listener.transform.position += new Vector3(_cellSize, 0f, 0f);
                World.Tick();
                Assert.That(World.ListenerFillsStarted, Is.EqualTo(fills + 1));
                World.ListenerFieldBudgetDb = 50f;
                World.Tick();
                Assert.That(World.ListenerFillsStarted, Is.EqualTo(fills + 1), "one in flight at most");
                Assert.That(field.BudgetDb, Is.EqualTo(70f), "the old field is used until the new one lands");
            }
            finally
            {
                OpenTheGateNow();
            }

            Assert.That(TickUntil(() => field.Slot.Version >= version + 2 && !field.Slot.HasPending), "the changed settings got their own fill");
            Assert.That(World.ListenerFillsStarted, Is.EqualTo(fills + 2));
            Assert.That(field.BudgetDb, Is.EqualTo(50f));
        }

        [Test]
        public void DoorChange_Scheduled_RefillsTheListenerField_AndTheLevelChanges()
        {
            (HearingTestHouse house, Transform hinge) = HouseWithHingedDoorC();
            NoiseListener listener = AddListener(house.Points["C"], Threshold);
            World.Tick();
            World.CompleteListenerFields();
            ListenerField field = World.ListenerFieldOf(listener);
            Assert.That(field.IsReady);
            int version = field.Slot.Version;
            int fills = World.ListenerFillsStarted;
            Vector3 source = house.Points["B"] + Feet;
            float open = HeardLevel(listener, source);

            hinge.localRotation = Quaternion.identity; // closes
            World.Tick();
            World.AdvanceManualTime(0.05f);
            Assert.That(TickUntil(() => !World.IsStamping && !field.Slot.HasPending && field.Slot.Version > version), "stamped and refilled");
            Assert.That(World.ListenerFillsStarted, Is.GreaterThan(fills), "the stamp touched the field: refill");
            float closed = HeardLevel(listener, source);
            Assert.That(closed, Is.LessThan(open - 5f), $"open {open:F1} dB, closed {closed:F1} dB");

            World.ListenerFields = ListenerFieldsMode.Off;
            World.Mode = HearingWorld.FillMode.Immediate;
            Assert.That(HeardLevel(listener, source), Is.EqualTo(closed).Within(0.5f), "same as the emitter fill through the closed door");
        }

        /// <summary>Releases a 70 dB pulse and returns the level the listener hears (NaN = not heard).</summary>
        private float HeardLevel(NoiseListener listener, Vector3 source)
        {
            World.ClearEvents();
            NoiseEvent noise = World.Emit(source, 70f, 40f, 0.3f);
            Assert.That(noise, Is.Not.Null);
            if (World.ListenerFields != ListenerFieldsMode.Off)
                Assert.That(noise.HasOwnField, Is.False, "covered by the listener field");
            listener.Refresh();
            float level = listener.Heard.Count > 0 ? listener.Heard[0].LevelDb : float.NaN;
            World.ClearEvents();
            return level;
        }

        // ---- who keeps a field -------------------------------------------------------------------------------------------------------

        [Test]
        public void Auto_TurnsFieldsOffAboveTheLimit_AndBackOn_OverridesAndDeafness()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            World.ListenerFieldMaxListeners = 2;
            NoiseListener a = AddListener(house.Points["A"], Threshold);
            NoiseListener b = AddListener(house.Points["B"], Threshold);
            World.Tick();
            Assert.That(World.HasListenerField(a) && World.HasListenerField(b), "two listeners: within the limit");

            NoiseListener c = AddListener(house.Points["C"], Threshold);
            World.Tick();
            Assert.That(World.ListenerFieldCount, Is.Zero, "three listeners: above the limit, Auto turns them off");
            Assert.That(World.ListenerPooledFieldsInUse, Is.Zero, "dropped fields go back to the pool");
            NoiseEvent step = World.Emit(house.Points["A far"] + Feet, 55f, 40f, 0.3f);
            Assert.That(step.HasOwnField, "nobody is covered");

            c.ListenerField = ListenerFieldOverride.Always;
            World.Tick();
            Assert.That(World.HasListenerField(c), "Always ignores the limit");
            Assert.That(World.HasListenerField(a), Is.False);

            c.State = SenseState.Deaf;
            World.Tick();
            Assert.That(World.HasListenerField(c), Is.False, "deaf drops its field");
            Assert.That(World.HasListenerField(a) && World.HasListenerField(b), "a deaf listener does not count: back within the limit");

            c.State = SenseState.Awake;
            c.ListenerField = ListenerFieldOverride.Auto;
            World.Tick();
            Assert.That(World.ListenerFieldCount, Is.Zero, "above the limit again");

            b.ListenerField = ListenerFieldOverride.Never;
            World.ListenerFields = ListenerFieldsMode.On;
            World.Tick();
            Assert.That(World.HasListenerField(a) && World.HasListenerField(c), "On: everyone");
            Assert.That(World.HasListenerField(b), Is.False, "Never opts out");

            World.ListenerFields = ListenerFieldsMode.Off;
            c.ListenerField = ListenerFieldOverride.Always;
            World.Tick();
            Assert.That(World.ListenerFieldCount, Is.Zero, "Off: nobody, not even Always");
        }

        [Test]
        public void Pool_200CoveredFootsteps_AllocateNothing_AndStartNoFill()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            NoiseProfile footstep = Own(NoiseProfile.Create(55f, 40f, 0.3f, 0.5f));
            footstep.PropagationSpeed = 0f;
            Vector3[] spots = { house.Points["A"] + Feet, house.Points["A far"] + Feet, house.Points["B"] + Feet, house.Points["Doorway A-B"] };

            void Run(int emits)
            {
                for (int i = 0; i < emits; i++)
                {
                    Assert.That(World.Emit(spots[i % spots.Length], footstep), Is.Not.Null);
                    listener.Refresh();
                    World.AdvanceManualTime(0.1f);
                    World.Tick();
                }
            }

            Run(50);
            int allocations = World.NativeAllocations;
            int fills = World.EmitterFillsStarted;
            int listenerFills = World.ListenerFillsStarted;
            Run(200);
            Assert.That(World.NativeAllocations, Is.EqualTo(allocations));
            Assert.That(World.EmitterFillsStarted, Is.EqualTo(fills), "every footstep is covered");
            Assert.That(World.ListenerFillsStarted, Is.EqualTo(listenerFills), "the listener did not move");
            Assert.That(World.PooledFieldsInUse, Is.Zero);
            Assert.That(World.ListenerPooledFieldsInUse, Is.EqualTo(1));
        }

        [Test]
        public void ContinuousNoise_KeepsItsOwnFill()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            NoiseListener listener = AddListener(house.Points["B"], Threshold);
            World.Tick();
            NoiseProfile generator = Own(NoiseProfile.Create(60f, 40f, 1f, 0f));
            generator.Mode = NoiseMode.Continuous;
            generator.PropagationSpeed = 0f;
            NoiseEvent noise = World.EmitContinuous(house.Points["A"] + Feet, generator);
            Assert.That(noise.HasOwnField);
            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(1));
        }

        // ---- helpers -----------------------------------------------------------------------------------------------------------------

        private void CloseTheGate()
        {
            GateJob.Open = 0;
            World.FillDependency = new GateJob().Schedule();
            JobHandle.ScheduleBatchedJobs();
        }

        private void OpenTheGateNow()
        {
            Interlocked.Exchange(ref GateJob.Open, 1);
            World.FillDependency = default;
        }

        /// <summary>A worker job that waits until <see cref="Open"/> is set (managed, not Burst: it reads a static).</summary>
        private struct GateJob : IJob
        {
            public static int Open;

            public void Execute()
            {
                var wait = Stopwatch.StartNew();
                while (Volatile.Read(ref Open) == 0 && wait.ElapsedMilliseconds < 5000)
                    Thread.Yield();
            }
        }

        /// <summary>A 5 x 3 x 5 m concrete hut centred on <paramref name="center"/> (floor at its y), with a 1.2 x 2.2 m doorway on one x side.</summary>
        private Bounds BuildHut(Vector3 center, bool doorOnPlusX)
        {
            var concrete = Own(PerceptionMaterialData.Create(0.9f, "Concrete"));
            var root = Own(new GameObject("Hut (test)")).transform;
            const float h = 3f;
            const float t = 0.3f;
            const float size = HutHalf * 2f;

            void Box(Vector3 localCenter, Vector3 boxSize)
            {
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                go.transform.SetParent(root, false);
                go.transform.position = center + localCenter;
                go.transform.localScale = boxSize;
                go.AddComponent<PerceptionMaterial>().Data = concrete;
            }

            Box(new Vector3(0f, -t * 0.5f, 0f), new Vector3(size, t, size));
            Box(new Vector3(0f, h + t * 0.5f, 0f), new Vector3(size, t, size));
            Box(new Vector3(0f, h * 0.5f, HutHalf - t * 0.5f), new Vector3(size, h, t));
            Box(new Vector3(0f, h * 0.5f, -HutHalf + t * 0.5f), new Vector3(size, h, t));

            float doorX = doorOnPlusX ? HutHalf - t * 0.5f : -HutHalf + t * 0.5f;
            Box(new Vector3(-doorX, h * 0.5f, 0f), new Vector3(t, h, size));

            const float door = 1.2f;
            const float doorHeight = 2.2f;
            float side = (size - door) * 0.5f;
            Box(new Vector3(doorX, h * 0.5f, door * 0.5f + side * 0.5f), new Vector3(t, h, side));
            Box(new Vector3(doorX, h * 0.5f, -door * 0.5f - side * 0.5f), new Vector3(t, h, side));
            Box(new Vector3(doorX, (doorHeight + h) * 0.5f, 0f), new Vector3(t, h - doorHeight, door));

            return new Bounds(center + new Vector3(0f, h * 0.5f, 0f), new Vector3(size, h + 2f * t, size));
        }
    }
}
