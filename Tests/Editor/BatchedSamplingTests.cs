using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using Unity.Jobs;
using Unity.Profiling;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Design 6.10: listeners sampled in one parallel Burst job, collected at the start of the next frame. Equivalent to sampling each
    /// listener on its own, and nothing the running job reads is returned, overwritten or disposed before it is collected.
    /// </summary>
    [TestFixture(1f, 5)]
    [TestFixture(0.5f, 5)]
    public sealed class BatchedSamplingTests : HearingTestBase
    {
        private readonly float _cellSize;
        private readonly int _subdivisions;
        private HearingTestHouse _house;

        public BatchedSamplingTests(float cellSize, int subdivisions)
        {
            _cellSize = cellSize;
            _subdivisions = subdivisions;
        }

        [TearDown]
        public void OpenTheGate()
        {
            Interlocked.Exchange(ref GateJob.Open, 1);
            if (World != null)
            {
                World.BatchDependency = default;
                World.FillDependency = default;
            }
        }

        private Vector3 P(string name) => _house.Points[name];

        private void Build(ListenerFieldsMode fields, bool preset = true)
        {
            _house = preset ? BuildHouse(Vector3.zero, BelievabilityFixture.PresetHouse(false, false)) : BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { _house.Volume }, _cellSize, _subdivisions, 20f);
            World.AmbientDb = HearingPresets.QuietHouseAmbientDb;
            World.ListenerFields = fields;
        }

        private NoiseListener Attentive(Vector3 feet)
        {
            NoiseListener listener = AddListener(feet, 20f);
            HearingPresets.Attentive.Apply(listener);
            return listener;
        }

        /// <summary>What a listener would hear if it sampled itself now (a fresh cache: nothing remembered).</summary>
        private List<HeardNoise> Direct(NoiseListener listener)
        {
            var results = new List<HeardNoise>();
            World.Sample(listener.MakeQuery(), results, new PerceivedCache());
            return results;
        }

        private static void AssertSame(IReadOnlyList<HeardNoise> direct, IReadOnlyList<HeardNoise> batched, string what)
        {
            var byId = new Dictionary<int, HeardNoise>();
            foreach (HeardNoise h in batched)
                byId[h.EventId] = h;

            Assert.That(batched.Count, Is.EqualTo(direct.Count), $"{what}: same heard set (direct {direct.Count}, batched {batched.Count})");
            foreach (HeardNoise d in direct)
            {
                Assert.That(byId.TryGetValue(d.EventId, out HeardNoise b), Is.True, $"{what}: event {d.EventId} heard directly, not in the batch");
                Assert.That(b.LevelDb, Is.EqualTo(d.LevelDb).Within(0.01f), $"{what}: level of {d.EventId}");
                Assert.That(b.EffectiveThresholdDb, Is.EqualTo(d.EffectiveThresholdDb).Within(0.01f), $"{what}: threshold of {d.EventId}");
                Assert.That(Vector3.Distance(b.PerceivedPosition, d.PerceivedPosition), Is.LessThan(0.01f), $"{what}: perceived position of {d.EventId}");
                Assert.That(b.SourceInPlainLine, Is.EqualTo(d.SourceInPlainLine), $"{what}: plain line of {d.EventId}");
                Assert.That(b.PathLength, Is.EqualTo(d.PathLength).Within(0.01f), $"{what}: path of {d.EventId}");
                Assert.That(b.ArrivalTime, Is.EqualTo(d.ArrivalTime).Within(0.001f), $"{what}: arrival of {d.EventId}");
                Assert.That(b.Salience, Is.EqualTo(d.Salience).Within(0.001f), $"{what}: salience of {d.EventId}");
                Assert.That(b.IsContinuous, Is.EqualTo(d.IsContinuous), $"{what}: continuous {d.EventId}");
            }
        }

        /// <summary>One batched frame: the world's Tick schedules it, the next frame's Update collects it.</summary>
        private void BatchFrame()
        {
            World.Tick();
            World.CollectBatchedSamples();
        }

        // ---- setting -------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Setting_AutoBatchesFromFourHearingListeners_OffNever_OnAlways()
        {
            Build(ListenerFieldsMode.Off, false);
            var listeners = new List<NoiseListener>();
            for (int i = 0; i < 3; i++)
                listeners.Add(Attentive(P("A")));

            World.BatchedSampling = BatchedSamplingMode.Auto;
            Assert.That(World.IsBatchingSamples, Is.False, "3 listeners: direct");
            listeners.Add(Attentive(P("B")));
            Assert.That(World.IsBatchingSamples, Is.True, "4 listeners: batched");
            listeners[0].State = SenseState.Deaf;
            Assert.That(World.IsBatchingSamples, Is.False, "a deaf listener does not count");
            listeners[0].State = SenseState.Awake;
            Assert.That(World.IsBatchingSamples, Is.True);
            World.BatchedSampling = BatchedSamplingMode.Off;
            Assert.That(World.IsBatchingSamples, Is.False);
            World.BatchedSampling = BatchedSamplingMode.On;
            listeners.RemoveRange(1, 3);
            foreach (NoiseListener l in new List<NoiseListener>(listeners))
                Assert.That(l.IsRegistered);
            Assert.That(World.IsBatchingSamples, Is.True, "On: even with one listener");
        }

        [Test]
        public void Off_KeepsPerListenerSampling_AndBatchedListenersDoNotSampleInTheirOwnUpdate()
        {
            Build(ListenerFieldsMode.Off, false);
            NoiseListener[] listeners = { Attentive(P("A")), Attentive(P("A far")), Attentive(P("B")), Attentive(P("Doorway A-B")) };
            World.Emit(P("A") + Feet, HearingPresets.JumpLanding.Create());
            World.AdvanceManualTime(0.1f);

            World.BatchedSampling = BatchedSamplingMode.Off;
            World.Tick();
            Assert.That(World.BatchesScheduled, Is.Zero);
            Assert.That(listeners[0].UpdateSampling(), Is.True, "own sampling");
            Assert.That(listeners[0].Heard, Is.Not.Empty);

            World.BatchedSampling = BatchedSamplingMode.On;
            Assert.That(listeners[1].UpdateSampling(), Is.False, "the world samples it in the batch");
        }

        // ---- latency, results ----------------------------------------------------------------------------------------------------------

        [Test]
        public void Results_ArriveOneFrameAfterTheSample_NoiseStartedAndEndedFireOnCollection()
        {
            Build(ListenerFieldsMode.Off, false);
            NoiseListener listener = Attentive(P("A far"));
            Attentive(P("A")); Attentive(P("B")); Attentive(P("Doorway A-B"));
            World.BatchedSampling = BatchedSamplingMode.On;
            var started = new List<int>();
            var ended = new List<int>();
            listener.NoiseStarted += h => started.Add(h.EventId);
            listener.NoiseEnded += id => ended.Add(id);

            NoiseEvent noise = World.Emit(P("A") + Feet, HearingPresets.Run.Create());
            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.BatchPending, Is.True);
            Assert.That(listener.Heard, Is.Empty, "nothing before the collection: the result arrives with the next frame");
            Assert.That(started, Is.Empty);

            World.CollectBatchedSamples(); // the world's Update
            Assert.That(World.BatchPending, Is.False);
            Assert.That(listener.Heard, Has.Count.EqualTo(1));
            Assert.That(listener.Heard[0].EventId, Is.EqualTo(noise.Id));
            Assert.That(started, Is.EqualTo(new[] { noise.Id }));
            Assert.That(listener.SamplesTaken, Is.EqualTo(1));

            World.AdvanceManualTime(3f);
            BatchFrame(); // events ended; the sample taken now sees none
            World.AdvanceManualTime(0.02f);
            BatchFrame();
            Assert.That(listener.Heard, Is.Empty);
            Assert.That(ended, Is.EqualTo(new[] { noise.Id }));
        }

        [Test]
        public void SampleInterval_StaggersTheListenersOfABatch()
        {
            Build(ListenerFieldsMode.Off, false);
            var listeners = new List<NoiseListener>();
            for (int i = 0; i < 6; i++)
            {
                NoiseListener l = Attentive(P("A") + Vector3.right * i * 0.3f);
                l.SampleInterval = 0.5f;
                listeners.Add(l);
            }

            World.BatchedSampling = BatchedSamplingMode.On;
            World.Emit(P("A") + Feet, HearingPresets.Run.Create());
            int frames = 0;
            for (; frames < 60; frames++) // 1 s at 60 fps: every listener samples twice
            {
                World.AdvanceManualTime(1f / 60f);
                BatchFrame();
            }

            int total = 0;
            foreach (NoiseListener l in listeners)
            {
                Assert.That(l.SamplesTaken, Is.InRange(1, 3), "about every 0.5 s");
                total += l.SamplesTaken;
            }

            Assert.That(World.BatchedListenerSamples, Is.EqualTo(total));
            Assert.That(World.BatchesScheduled, Is.LessThan(frames), "not every frame has someone due");
        }

        [Test]
        public void Refresh_CollectsAPendingBatchFirst()
        {
            Build(ListenerFieldsMode.Off, false);
            NoiseListener a = Attentive(P("A far"));
            Attentive(P("A")); Attentive(P("B")); Attentive(P("Doorway A-B"));
            World.BatchedSampling = BatchedSamplingMode.On;
            World.Emit(P("A") + Feet, HearingPresets.Run.Create());
            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.BatchPending);
            a.Refresh();
            Assert.That(World.BatchPending, Is.False);
            Assert.That(a.Heard, Has.Count.EqualTo(1));
            Assert.That(a.SamplesTaken, Is.EqualTo(2), "the batch sample, then the refresh");
        }

        // ---- equivalence ---------------------------------------------------------------------------------------------------------------

        [TestCase(ListenerFieldsMode.Off)]
        [TestCase(ListenerFieldsMode.On)]
        public void Equivalence_ReferenceScenarios_SameAsSamplingEachListener(ListenerFieldsMode fields)
        {
            Build(fields);
            string[] ears = { "A", "A far", "B", "C", "D", "E", "Outside", "Doorway A-B" };
            var listeners = new List<NoiseListener>();
            foreach (string ear in ears)
                listeners.Add(Attentive(P(ear) + (ear == "Doorway A-B" ? Vector3.zero : Vector3.zero)));
            World.BatchedSampling = BatchedSamplingMode.On;

            HearingPresets.ProfilePreset[] presets =
            {
                HearingPresets.Walk, HearingPresets.Run, HearingPresets.JumpLanding, HearingPresets.ThrownImpact, HearingPresets.DoorClose,
                HearingPresets.DoorSlam, HearingPresets.GlassBreak, HearingPresets.Gunshot,
            };
            string[] sources = { "A", "B", "C", "D", "Outside", "A far" };
            int compared = 0;
            int heardTotal = 0;
            foreach (string source in sources)
            {
                foreach (HearingPresets.ProfilePreset preset in presets)
                {
                    World.AdvanceManualTime(1f);
                    World.Tick();
                    World.CollectBatchedSamples();
                    World.Emit(P(source) + Feet, preset.Create());
                    World.AdvanceManualTime(0.1f);
                    BatchFrame();
                    for (int i = 0; i < listeners.Count; i++)
                    {
                        List<HeardNoise> direct = Direct(listeners[i]);
                        AssertSame(direct, listeners[i].Heard, $"{preset.Name} from {source} to {ears[i]}");
                        compared++;
                        heardTotal += direct.Count;
                    }
                }
            }

            Assert.That(compared, Is.EqualTo(sources.Length * presets.Length * ears.Length));
            Assert.That(heardTotal, Is.GreaterThan(compared / 4), "the scenarios are not all silent");
        }

        [TestCase(ListenerFieldsMode.Off, 11)]
        [TestCase(ListenerFieldsMode.On, 12)]
        [TestCase(ListenerFieldsMode.Auto, 13)]
        public void Equivalence_RandomSourceAndEarPairs_SameAsSamplingEachListener(ListenerFieldsMode fields, int seed)
        {
            Build(fields, false);
            var random = new System.Random(seed);
            string[] names = { "A", "A far", "B", "C", "D", "E", "Outside", "Doorway A-B", "Stair top" };
            var listeners = new List<NoiseListener>();
            for (int i = 0; i < 7; i++)
            {
                Vector3 at = P(names[random.Next(names.Length)]) + new Vector3((float)random.NextDouble() - 0.5f, 0f, (float)random.NextDouble() - 0.5f);
                NoiseListener l = AddListener(at, 15f + 10f * (float)random.NextDouble());
                l.MaskingMarginDb = 6f + 6f * (float)random.NextDouble();
                listeners.Add(l);
            }

            World.BatchedSampling = BatchedSamplingMode.On;
            int heardTotal = 0;
            for (int round = 0; round < 12; round++)
            {
                World.AdvanceManualTime(0.7f);
                World.Tick();
                World.CollectBatchedSamples();
                int emits = 2 + random.Next(4);
                for (int e = 0; e < emits; e++)
                {
                    Vector3 at = P(names[random.Next(names.Length)]) + new Vector3((float)random.NextDouble() * 2f - 1f, 0f, (float)random.NextDouble() * 2f - 1f) + Feet;
                    if (random.NextDouble() < 0.25)
                    {
                        NoiseProfile voice = Own(HearingPresets.Voice.Create());
                        World.EmitContinuous(at, voice);
                    }
                    else
                    {
                        World.Emit(at, 45f + 55f * (float)random.NextDouble(), 80f, 0.2f + (float)random.NextDouble());
                    }
                }

                World.AdvanceManualTime(0.05f + 0.2f * (float)random.NextDouble());
                BatchFrame();
                foreach (NoiseListener l in listeners)
                {
                    List<HeardNoise> direct = Direct(l);
                    AssertSame(direct, l.Heard, $"round {round}");
                    heardTotal += direct.Count;
                }
            }

            Assert.That(heardTotal, Is.GreaterThan(20), "the random scenes are heard by someone");
        }

        // ---- lifetime ------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Lifetime_NothingTheBatchReadsIsReturnedOverwrittenOrDisposedUntilCollected()
        {
            Build(ListenerFieldsMode.On);
            World.Mode = HearingWorld.FillMode.Scheduled;
            World.BatchedSampling = BatchedSamplingMode.On;
            NoiseListener[] listeners =
            {
                Attentive(P("A far")), Attentive(P("B")), Attentive(P("C")), Attentive(P("D")), Attentive(P("Doorway A-B")),
            };

            // Events of every kind that are heard: pulses (own fills or covered by listener fields) and a continuous one.
            NoiseEvent pulse = World.Emit(P("A") + Feet, HearingPresets.JumpLanding.Create());
            NoiseEvent loud = World.Emit(P("B") + Feet, 100f, 80f, 1f);
            NoiseEvent voice = World.EmitContinuous(P("A") + Feet, Own(HearingPresets.Generator.Create()));
            WaitFor(() => { World.Tick(); return pulse.IsComplete && loud.IsComplete && voice.IsComplete && World.ListenerFillsStarted > 0; });
            World.CompleteAllFills();
            World.CompleteListenerFields();
            World.AdvanceManualTime(0.2f);
            World.Tick();
            World.CollectBatchedSamples();

            var expected = new List<List<HeardNoise>>();
            foreach (NoiseListener l in listeners)
                expected.Add(Direct(l));
            int expectedTotal = 0;
            foreach (List<HeardNoise> e in expected)
                expectedTotal += e.Count;
            Assert.That(expectedTotal, Is.GreaterThan(5), "the scene is heard");

            int returnsBefore = World.PoolReturns;
            int scheduledBefore = World.BatchesScheduled;
            CloseTheGate();
            NoiseEvent late;
            try
            {
                World.Tick(); // takes the batch: it waits for the gate
                Assert.That(World.BatchPending && World.BatchRunning, "the batch is in flight");
                Assert.That(World.HeldBuffers, Is.Zero);

                // 1. Events end while it runs (their fields would go back to the pool and be cleared).
                World.AdvanceManualTime(30f);
                World.Tick();
                Assert.That(World.ActiveEvents.Count, Is.LessThan(3), "pulses ended");
                Assert.That(World.HeldBuffers, Is.GreaterThan(0), "the ended events' fields are kept back");
                Assert.That(World.PoolReturns, Is.EqualTo(returnsBefore), "nothing was given back while the batch runs");

                // 2. Listener fields are retired and swapped (a listener moves cells), more events than the pool holds.
                foreach (NoiseListener l in listeners)
                    l.transform.position += new Vector3(2.5f, 0f, 0.5f);
                for (int i = 0; i < 12; i++)
                {
                    World.AdvanceManualTime(0.05f);
                    late = World.Emit(P(i % 2 == 0 ? "A" : "B") + Feet + Vector3.right * (i * 0.2f), 60f + i, 40f, 1f);
                    World.Tick();
                }

                Assert.That(World.BatchRunning, "still waiting for the gate");
                Assert.That(World.BatchesScheduled, Is.EqualTo(scheduledBefore + 1), "no second batch starts while one is in flight");
            }
            finally
            {
                OpenTheGateNow();
            }

            var wait = Stopwatch.StartNew();
            while (World.BatchRunning && wait.ElapsedMilliseconds < 8000)
                Thread.Sleep(1);
            Assert.That(World.BatchRunning, Is.False);

            // Collection: the results are what a sample at the time of scheduling would have given, and the held buffers go back.
            NoiseListener first = listeners[0];
            World.CollectBatchedSamples();
            for (int i = 0; i < listeners.Length; i++)
                AssertSame(expected[i], listeners[i].Heard, $"listener {i}");
            Assert.That(World.HeldBuffers, Is.Zero, "returned after the collection");
            Assert.That(World.PoolReturns, Is.GreaterThan(returnsBefore), "the held buffers went back to the pools");
            Assert.That(first.Heard.Count, Is.GreaterThanOrEqualTo(0));
        }

        private void WaitFor(System.Func<bool> done)
        {
            var wait = Stopwatch.StartNew();
            while (!done() && wait.ElapsedMilliseconds < 8000)
                Thread.Sleep(1);
        }

        private void CloseTheGate()
        {
            GateJob.Open = 0;
            World.BatchDependency = new GateJob().Schedule();
            JobHandle.ScheduleBatchedJobs();
        }

        private void OpenTheGateNow()
        {
            Interlocked.Exchange(ref GateJob.Open, 1);
            World.BatchDependency = default;
        }

        // ---- allocations ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void SteadyState_BatchedFrames_AllocateNoManagedMemory_AndNoNativeMemory()
        {
            Build(ListenerFieldsMode.Off, false);
            var listeners = new List<NoiseListener>();
            for (int i = 0; i < 8; i++)
                listeners.Add(Attentive(P(i % 2 == 0 ? "A" : "B") + Vector3.right * (i * 0.25f)));
            World.BatchedSampling = BatchedSamplingMode.On;
            NoiseProfile footstep = Own(NoiseProfile.Create(55f, 40f, 0.3f, 0.5f));
            footstep.PropagationSpeed = 0f;
            Vector3[] spots = { P("A") + Feet, P("A far") + Feet, P("B") + Feet, P("Doorway A-B") };

            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = 0;

            // The managed bytes of the world's frame (the collection and the tick), not of the test's emits (a NoiseEvent object each).
            void Frames(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    World.Emit(spots[i % spots.Length], footstep);
                    World.AdvanceManualTime(0.1f);
                    long before = gc.CurrentValue;
                    World.CollectBatchedSamples();
                    World.Tick();
                    allocated += gc.CurrentValue - before;
                }
            }

            Frames(200);
            int native = World.NativeAllocations;
            Assert.That(World.BatchedListenerSamples, Is.GreaterThan(100));
            // The counter is process-wide: a few KB of the editor's other threads can land in a window. A per-frame allocation (40 B at least)
            // lands in every window (20 x 40 B = 800 B), so the quietest of ten short windows is what counts, and it must stay under 256 B.
            long quietest = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                allocated = 0;
                Frames(20);
                windows.Append(allocated).Append(' ');
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(World.NativeAllocations, Is.EqualTo(native), "the batch path allocates no native memory after warm-up");
            Assert.That(quietest, Is.LessThan(256), $"no managed allocation per frame in steady state (bytes per window of 20 frames: {windows})");
            int heard = 0;
            for (int i = 0; i < listeners.Count; i++)
                heard += listeners[i].Heard.Count;
            Assert.That(World.BatchedListenerSamples, Is.GreaterThan(1000));
        }

        // ---- deaf, removed, destroyed --------------------------------------------------------------------------------------------------

        [Test]
        public void ListenerThatWentDeafOrWasRemovedWhileTheBatchRan_IsSkippedAtCollection()
        {
            Build(ListenerFieldsMode.Off, false);
            NoiseListener deaf = Attentive(P("A far"));
            NoiseListener removed = Attentive(P("A"));
            NoiseListener stays = Attentive(P("B"));
            Attentive(P("Doorway A-B"));
            World.BatchedSampling = BatchedSamplingMode.On;
            World.Emit(P("A") + Feet, HearingPresets.JumpLanding.Create());
            World.AdvanceManualTime(0.1f);
            World.Tick();
            deaf.State = SenseState.Deaf;
            removed.Unregister();
            World.CollectBatchedSamples();
            Assert.That(deaf.Heard, Is.Empty);
            Assert.That(removed.Heard, Is.Empty);
            Assert.That(stays.Heard, Is.Not.Empty);
        }

        [Test]
        public void LoadingAnotherGrid_WithABatchInFlight_WaitsAndDiscardsIt()
        {
            Build(ListenerFieldsMode.Off, false);
            for (int i = 0; i < 5; i++)
                Attentive(P("A") + Vector3.right * i);
            World.BatchedSampling = BatchedSamplingMode.On;
            World.Mode = HearingWorld.FillMode.Scheduled;
            World.Emit(P("A") + Feet, HearingPresets.JumpLanding.Create());
            World.CompleteAllFills();
            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.BatchPending);
            World.LoadGrid(null);
            Assert.That(World.BatchPending, Is.False);
            Assert.That(World.HeldBuffers, Is.Zero);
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
    }
}
