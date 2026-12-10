using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Unity.Jobs;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>How sound moves through the test house (threshold 20 dB): 0.5 m cells on 0.1 m voxels, 1 m cells on 0.2 m voxels.</summary>
    [TestFixture(0.5f, 5)]
    [TestFixture(1f, 5)]
    public sealed class HearingPropagationTests : HearingTestBase
    {
        private const float Threshold = 20f;
        private readonly float _cellSize;
        private readonly int _subdivisions;
        private HearingTestHouse _house;

        public HearingPropagationTests(float cellSize, int subdivisions)
        {
            _cellSize = cellSize;
            _subdivisions = subdivisions;
        }

        [SetUp]
        public void BuildAndBake()
        {
            _house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { _house.Volume }, _cellSize, _subdivisions, Threshold);
        }

        private Vector3 P(string name) => _house.Points[name];

        [Test]
        public void SameRoom_MatchesStraightLineFalloff()
        {
            Assert.That(Hear(P("A") + Feet, 55f, P("A far") + Ear, Threshold, out HeardNoise heard), "not heard in the same room");
            Assert.That(heard.MaterialLoss, Is.LessThan(1f), "an open room should cost no material loss");
            Assert.That(heard.LevelDb, Is.EqualTo(heard.StraightLineDb).Within(2.5f), "grid path should be close to the straight line");
            Assert.That(heard.SourceInPlainLine, "the source is in plain line");
            Assert.That(Vector3.Distance(heard.PerceivedPosition, heard.ExactPosition), Is.LessThan(0.01f));
        }

        [Test]
        public void OpenDoorway_HeardInNextRoom_FromTheDoorway()
        {
            Assert.That(Hear(P("A") + Feet, 55f, P("B") + Ear, Threshold, out HeardNoise heard), "not heard through the open doorway");
            Assert.That(heard.MaterialLoss, Is.LessThan(5f), "the doorway path should be (almost) free");
            Assert.That(heard.SourceInPlainLine, Is.False);
            Vector3 doorway = P("Doorway A-B");
            Assert.That(Flat(heard.PerceivedPosition - doorway), Is.LessThan(1.5f), $"perceived {heard.PerceivedPosition}, doorway {doorway}");
        }

        [Test]
        public void ClosedDoor_MuffledButHeard()
        {
            Assert.That(Hear(P("B") + Feet, 85f, P("C") + Ear, Threshold, out HeardNoise heard), "a loud noise should get through the closed door");
            Assert.That(heard.MaterialLoss, Is.InRange(5f, 30f), "the closed door should muffle it");
        }

        [Test]
        public void Vent_ConnectsGroundRoomToUpperRoom()
        {
            Assert.That(Hear(P("A") + Feet, 55f, P("D") + Ear, Threshold, out HeardNoise heard), "not heard through the vent");
            Assert.That(heard.MaterialLoss, Is.LessThan(10f), "the vent path should beat the concrete floor");
            Assert.That(Vector3.Distance(heard.PerceivedPosition, P("Vent")), Is.LessThan(2f), $"perceived {heard.PerceivedPosition}");
        }

        [Test]
        public void Stairs_CarrySoundUpstairs()
        {
            Assert.That(Hear(P("B") + Feet, 55f, P("E") + Ear, Threshold, out HeardNoise heard), "not heard up the stairs");
            Assert.That(heard.MaterialLoss, Is.LessThan(10f), "the stair hole should beat the concrete floor");
            // The sound rises through the stair hole (x 6..8, z -5..-1), wherever it is most open; the perceived point is in or at that hole.
            Vector3 p = heard.PerceivedPosition;
            Assert.That(p.x, Is.InRange(5.25f, 8.75f), $"perceived {p}");
            Assert.That(p.z, Is.InRange(-5.75f, -0.25f), $"perceived {p}");
            Assert.That(p.y, Is.InRange(2.5f, 5f), $"perceived {p}");
        }

        [Test]
        public void OuterWalls_KeepFootstepsInside()
        {
            Assert.That(Hear(P("A") + Feet, 55f, P("Outside") + Ear, Threshold, out _), Is.False, "a footstep should not carry through concrete");
        }

        [Test]
        public void SolidUpperWall_BlocksMoreThanOpenPath()
        {
            Hear(P("D") + Feet + Vector3.up, 85f, P("D") + Ear + new Vector3(-2f, 0f, 2f), Threshold, out HeardNoise sameRoom);
            bool heardAcross = Hear(P("D") + Feet + Vector3.up, 85f, P("E") + Ear, Threshold, out HeardNoise across);
            Assert.That(!heardAcross || across.LevelDb < sameRoom.LevelDb - 15f, "the wall between D and E should muffle a lot");
        }

        [Test]
        public void StopAtListeners_GivesTheSameLevel_WithFewerCells()
        {
            World.StopAtListeners = false;
            Assert.That(Hear(P("A") + Feet, 55f, P("B") + Ear, Threshold, out HeardNoise full), "not heard with the full fill");
            int fullCells = World.LastEvent.CellsSettled;

            NoiseListener listener = AddListener(P("B"), Threshold);
            World.StopAtListeners = true;
            Assert.That(Hear(P("A") + Feet, 55f, listener.EarPosition, Threshold, out HeardNoise early), "not heard with the early stop");
            Assert.That(early.LevelDb, Is.EqualTo(full.LevelDb).Within(0.01f));
            Assert.That(World.LastEvent.CellsSettled, Is.LessThan(fullCells));
        }

        [Test]
        public void StopAtListeners_NobodyInReach_NoEvent()
        {
            AddListener(P("Outside") + new Vector3(0f, 0f, 200f), Threshold);
            World.StopAtListeners = true;
            Assert.That(World.Emit(P("A") + Feet, 55f, 40f, 1f), Is.Null);
        }

        [Test]
        public void DoorSlam_DoesNotLeakPastRoofOrWalls()
        {
            // 85 dB with a 20 dB threshold has 65 dB to spend; every way out crosses 0.3 m of concrete (67 dB). Regression: a roof running
            // through a cell row used to let sound out sideways above it.
            World.StopAtListeners = false;
            Assert.That(Hear(P("B") + Feet, 85f, P("Outside") + Ear, Threshold, out _), Is.False, "heard outside");
            Assert.That(Hear(P("B") + Feet, 85f, P("E") + Ear, Threshold, out _), Is.True, "not heard upstairs");
        }

        [Test]
        public void ScheduledFill_EmitAndSampleInOneFrame_NeverWaits()
        {
            // Emitting a noise and sampling in the same frame must not wait for its fill: the sample skips the running fill, and the
            // noise is heard once the job is done. A gate job holds the fill back so it is surely still running when sampled.
            World.StopAtListeners = false;
            World.Mode = HearingWorld.FillMode.Scheduled;
            var results = new List<HeardNoise>();

            // Warm up: the first scheduled emit and sample of a domain pay one-time JIT / Burst setup (about 1.5 ms each in the Editor).
            World.Emit(P("A") + Feet, 55f, 40f, 1f);
            World.Sample(P("E") + Ear, Threshold, results);
            World.CompleteAllFills();
            World.ClearEvents();

            GateJob.Open = 0;
            World.FillDependency = new GateJob().Schedule();
            JobHandle.ScheduleBatchedJobs();
            try
            {
                var timer = Stopwatch.StartNew();
                NoiseEvent noise = World.Emit(P("B") + Feet, 120f, 60f, 1f);
                World.Sample(P("E") + Ear, Threshold, results);
                double mainThreadMs = timer.Elapsed.TotalMilliseconds;

                Assert.That(noise, Is.Not.Null);
                Assert.That(noise.IsComplete, Is.False, "the sample waited for the fill");
                Assert.That(results, Is.Empty, "a fill still running must not be heard yet");
                Assert.That(mainThreadMs, Is.LessThan(1.0), "emit + sample on the main thread (about 0.1 ms measured)");
            }
            finally
            {
                Interlocked.Exchange(ref GateJob.Open, 1);
                World.FillDependency = default;
            }

            World.CompleteAllFills();
            World.Sample(P("E") + Ear, Threshold, results);
            Assert.That(results, Has.Count.EqualTo(1), "heard once the fill is done");
        }

        [Test]
        public void QuieterThanThreshold_NotReleasedAtAll()
        {
            Assert.That(World.Emit(P("A") + Feet, 10f, 40f, 1f), Is.Null, "a noise below every threshold makes no event");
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

        private static float Flat(Vector3 v) => new Vector2(v.x, v.z).magnitude;
    }
}
