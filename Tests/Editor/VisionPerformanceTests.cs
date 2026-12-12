using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;
using Random = System.Random;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Vision scenarios at game scale (design 7.0, 12.4): a block of 3 x 2 test rooms (walls with doorways, crates, glass panes), humanoid
    /// targets with 6 weighted points walking every frame, viewers with the default cone profile, <see cref="VisionWorld.ScanMode.Scheduled"/>.
    /// 60 warm-up + 600 measured frames at 60 fps, manual clock, seeded. Results are written to Logs/Perception Vision Perf.md in the project folder and to the console.
    /// </summary>
    [Category("Performance")]
    public sealed class VisionPerformanceTests
    {
        private const int WarmUpFrames = 60;
        private const int MeasuredFrames = 600;
        private const float FrameSeconds = 1f / 60f;
        private const int Seed = 20261212;
        private const int RoomsX = 3;
        private const int RoomsZ = 2;

        private static readonly StringBuilder Report = new();
        private static readonly StringBuilder WorstReport = new();

        private struct FrameStats
        {
            public float Total, Collect, Tick, Gc, Rays, Deferred, Pending, Worker;
        }

        private sealed class RunResult
        {
            public readonly FrameStats[] Frames = new FrameStats[MeasuredFrames];

            public float Avg(Func<FrameStats, float> f)
            {
                double sum = 0;
                foreach (FrameStats s in Frames)
                    sum += f(s);
                return (float)(sum / Frames.Length);
            }

            public float Max(Func<FrameStats, float> f)
            {
                float max = float.MinValue;
                foreach (FrameStats s in Frames)
                    max = Mathf.Max(max, f(s));
                return max;
            }

            public float P99(Func<FrameStats, float> f)
            {
                var values = new float[Frames.Length];
                for (int i = 0; i < values.Length; i++)
                    values[i] = f(Frames[i]);
                Array.Sort(values);
                return values[Mathf.Min(values.Length - 1, (int)(values.Length * 0.99f))];
            }
        }

        private readonly List<VisionTestRoom> _rooms = new();
        private VisionWorld _world;

        [OneTimeSetUp]
        public void StartReport()
        {
            Report.Clear();
            Report.AppendLine("# Vision first version measurements");
            Report.AppendLine();
            Report.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm}, Unity {Application.unityVersion}, {SystemInfo.processorType}");
            Report.AppendLine();
            Report.AppendLine("Block of 3 x 2 test rooms (walls with doorways, crates, glass panes), humanoid targets with 6 weighted points walking every frame, default cone profile, " +
                              "ScanMode.Scheduled, 60 warm-up + 600 measured frames at 60 fps, manual clock, seeded. Main = Collect (result building) + Tick, Stopwatch; the targets' own movement and " +
                              "Physics.SyncTransforms are the game's and not counted. Worker (est.) = Immediate-mode main ms minus Scheduled main ms (same seed). Scheduled runs are paced to 16.7 ms per frame.");
            Report.AppendLine();
            Report.AppendLine("| Scenario | Viewers x targets (points) | Main ms avg | p99 | max | Collect avg | Tick avg | Rays per frame avg / max | Deferred viewers per frame avg / max (total) | Pending hops avg / max | Worker ms est. avg / max | GC B per frame avg / max |");
            Report.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|");
            WorstReport.Clear();
            WorstReport.AppendLine();
            WorstReport.AppendLine("## Worst frames (Scheduled run), ms");
            WorstReport.AppendLine();
            WorstReport.AppendLine("| Scenario | Rank | Frame | Total | Collect | Tick | Rays | Deferred | Pending hops | GC B |");
            WorstReport.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
        }

        [OneTimeTearDown]
        public void WriteReport()
        {
            string path = Path.Combine(Application.dataPath, "..", "Logs", "Perception Vision Perf.md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string all = Report.ToString() + WorstReport;
            File.WriteAllText(path, all);
            Debug.Log(all);
        }

        [TearDown]
        public void DestroyAll()
        {
            TearDownScene();
        }

        [Test]
        public void CrimeGame_50Viewers_6Targets() => Scenario("CrimeGame", 50, 0.1f, 6, 1, 6, 512);

        [Test]
        public void Coop_2Viewers_5Players() => Scenario("Co-op", 2, 0f, 5, 5, 2, 512);

        [Test]
        public void Stress_100Viewers_10Targets() => Scenario("Stress", 100, 0f, 10, 1, 6, 512);

        private void Scenario(string label, int viewers, float scanInterval, int targets, int players, int roomsUsed, int maxRays)
        {
            // Throw-away run: Burst, native buffers, pools, allocator.
            RunScenario(viewers, scanInterval, targets, roomsUsed, maxRays, true, 120);
            RunResult scheduled = RunScenario(viewers, scanInterval, targets, roomsUsed, maxRays, false, MeasuredFrames);
            RunResult immediate = RunScenario(viewers, scanInterval, targets, roomsUsed, maxRays, true, MeasuredFrames);

            float estAvg = Mathf.Max(0f, immediate.Avg(f => f.Total) - scheduled.Avg(f => f.Total));
            float estMax = 0f;
            for (int i = 0; i < MeasuredFrames; i++)
                estMax = Mathf.Max(estMax, immediate.Frames[i].Total - scheduled.Frames[i].Total);

            int points = targets * VisionTestRoom.HumanoidPoints.Length;
            float deferredTotal = scheduled.Avg(f => f.Deferred) * MeasuredFrames;
            Report.AppendLine($"| {label} | {viewers} x {targets} ({points}) | {scheduled.Avg(f => f.Total):F3} | {scheduled.P99(f => f.Total):F3} | {scheduled.Max(f => f.Total):F3} | " +
                              $"{scheduled.Avg(f => f.Collect):F3} | {scheduled.Avg(f => f.Tick):F3} | {scheduled.Avg(f => f.Rays):F1} / {scheduled.Max(f => f.Rays):F0} | " +
                              $"{scheduled.Avg(f => f.Deferred):F2} / {scheduled.Max(f => f.Deferred):F0} ({deferredTotal:F0}) | {scheduled.Avg(f => f.Pending):F1} / {scheduled.Max(f => f.Pending):F0} | " +
                              $"{estAvg:F3} / {estMax:F3} | {scheduled.Avg(f => f.Gc):F0} / {scheduled.Max(f => f.Gc):F0} |");

            var order = new List<int>();
            for (int i = 0; i < MeasuredFrames; i++)
                order.Add(i);
            order.Sort((a, b) => scheduled.Frames[b].Total.CompareTo(scheduled.Frames[a].Total));
            for (int rank = 0; rank < 3; rank++)
            {
                int i = order[rank];
                FrameStats f = scheduled.Frames[i];
                WorstReport.AppendLine($"| {label} | {rank + 1} | {i} | {f.Total:F3} | {f.Collect:F3} | {f.Tick:F3} | {f.Rays:F0} | {f.Deferred:F0} | {f.Pending:F0} | {f.Gc:F0} |");
            }

            Assert.That(scheduled.Avg(f => f.Rays), Is.GreaterThan(0f), "the scenario cast rays");
        }

        // ---- scene ----------------------------------------------------------------------------------------------------------------------

        private void BuildBlock()
        {
            _world = new GameObject("Vision World (perf)").AddComponent<VisionWorld>();
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            _world.MakeCurrent();
            _world.SetManualTime(0f);

            for (int z = 0; z < RoomsZ; z++)
            for (int x = 0; x < RoomsX; x++)
            {
                VisionTestRoom room = VisionTestRoom.Build(new Vector3(x * 26f, 0f, z * 62f));
                room.AddWall(30f);
                room.AddCrate(12f, 1.2f, -4f);
                room.AddCrate(20f, 1.2f, 3f);
                room.AddCrate(26f, 2.2f, -7f);
                room.AddGlass(16f, -6f);
                room.AddGlass(34f, 5f);
                _rooms.Add(room);
            }
        }

        private void TearDownScene()
        {
            foreach (VisionTestRoom room in _rooms)
                room.Dispose();
            _rooms.Clear();
            if (_world != null)
            {
                _world.ReleaseBuffers();
                Object.DestroyImmediate(_world.gameObject);
                _world = null;
            }

            Physics.SyncTransforms();
        }

        private sealed class Walker
        {
            public Transform Body;
            public Vector3 Goal;
            public float Speed;
        }

        private RunResult RunScenario(int viewerCount, float scanInterval, int targetCount, int roomsUsed, int maxRays, bool immediate, int frames)
        {
            TearDownScene();
            BuildBlock();
            _world.Mode = immediate ? VisionWorld.ScanMode.Immediate : VisionWorld.ScanMode.Scheduled;
            _world.MaxRaysPerFrame = maxRays;
            var rng = new Random(Seed);
            VisionConeProfile profile = _rooms[0].CreateProfile();

            for (int i = 0; i < viewerCount; i++)
            {
                VisionTestRoom room = _rooms[i % roomsUsed];
                var floor = new Vector3(Rand(rng, -10f, 10f), 0f, Rand(rng, 0f, 6f));
                VisionViewer viewer = room.AddViewer(floor, Rand(rng, -30f, 30f), profile, $"Viewer {i}");
                viewer.ScanInterval = scanInterval;
            }

            var walkers = new List<Walker>();
            for (int i = 0; i < targetCount; i++)
            {
                VisionTestRoom room = _rooms[i % roomsUsed];
                VisionTarget target = room.AddHumanoid(new Vector3(Rand(rng, -10f, 10f), 0f, Rand(rng, 10f, 40f)), $"Target {i}");
                walkers.Add(new Walker { Body = target.transform, Goal = RandomGoal(rng), Speed = Rand(rng, 2f, 5f) });
            }

            foreach (VisionTestRoom room in _rooms)
                room.Register();

            var result = new RunResult();
            System.Threading.ThreadPriority oldPriority = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Highest;
            ProfilerRecorder gcRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long frameTicks = (long)(Stopwatch.Frequency * (double)FrameSeconds);
            double toMs = 1000.0 / Stopwatch.Frequency;
            int deferred0 = _world.ViewersDeferred;
            try
            {
                for (int frame = 0; frame < WarmUpFrames + frames; frame++)
                {
                    long frameStart = Stopwatch.GetTimestamp();
                    _world.AdvanceManualTime(FrameSeconds);

                    long gc0 = gcRecorder.CurrentValue;
                    long t0 = Stopwatch.GetTimestamp();
                    _world.Collect(); // what Update does at the start of the frame: finishes the batch and builds the results
                    long t1 = Stopwatch.GetTimestamp();
                    long gc1 = gcRecorder.CurrentValue;
                    int rays = _world.RaysLastBatch;
                    int deferredNow = _world.ViewersDeferred;

                    // The game: targets walk, viewers sweep (not counted).
                    foreach (Walker w in walkers)
                        Walk(w, rng);
                    foreach (VisionTestRoom room in _rooms)
                    {
                        foreach (VisionViewer v in room.Viewers)
                            v.transform.Rotate(0f, 20f * FrameSeconds * (v.GetInstanceID() % 2 == 0 ? 1f : -1f), 0f);
                    }

                    Physics.SyncTransforms();

                    long gc2 = gcRecorder.CurrentValue;
                    long t2 = Stopwatch.GetTimestamp();
                    _world.Tick();
                    long t3 = Stopwatch.GetTimestamp();
                    long gc3 = gcRecorder.CurrentValue;

                    if (frame >= WarmUpFrames)
                    {
                        result.Frames[frame - WarmUpFrames] = new FrameStats
                        {
                            Total = (float)((t1 - t0 + t3 - t2) * toMs),
                            Collect = (float)((t1 - t0) * toMs),
                            Tick = (float)((t3 - t2) * toMs),
                            Gc = (gc1 - gc0) + (gc3 - gc2),
                            Rays = rays,
                            Deferred = deferredNow - deferred0,
                            Pending = _world.PendingHopCount,
                        };
                    }

                    deferred0 = deferredNow;
                    if (!immediate)
                    {
                        while (Stopwatch.GetTimestamp() < frameStart + frameTicks)
                            Thread.Yield();
                    }
                }
            }
            finally
            {
                gcRecorder.Dispose();
                Thread.CurrentThread.Priority = oldPriority;
                _world.Collect();
                TearDownScene();
                UnityEngine.Object.DestroyImmediate(profile);
            }

            return result;
        }

        private static float Rand(Random rng, float min, float max) => min + (float)rng.NextDouble() * (max - min);

        private static Vector3 RandomGoal(Random rng) => new(Rand(rng, -10f, 10f), 0f, Rand(rng, 2f, 42f));

        private static void Walk(Walker w, Random rng)
        {
            Vector3 p = w.Body.localPosition;
            Vector3 to = w.Goal - p;
            float step = w.Speed * FrameSeconds;
            if (to.magnitude <= step)
            {
                w.Goal = RandomGoal(rng);
                w.Body.localPosition = p + to;
                return;
            }

            w.Body.localPosition = p + to.normalized * step;
            w.Body.localRotation = Quaternion.LookRotation(to);
        }
    }
}
