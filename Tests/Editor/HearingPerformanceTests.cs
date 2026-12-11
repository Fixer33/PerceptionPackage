using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Measures the prototype on a block of 3 x 3 test houses with the street between them (about 80 x 8 x 62 m).
    /// Results are written to Logs/Perception Hearing Perf.md in the project folder and to the console.
    /// </summary>
    [Category("Performance")]
    public sealed partial class HearingPerformanceTests : HearingTestBase
    {
        private static readonly StringBuilder Report = new();
        private static readonly StringBuilder DynamicReport = new();
        private static readonly StringBuilder ListenerReport = new();

        [OneTimeSetUp]
        public void StartReport()
        {
            Report.Clear();
            Report.AppendLine("# Hearing prototype measurements");
            Report.AppendLine();
            Report.AppendLine($"{System.DateTime.Now:yyyy-MM-dd HH:mm}, Unity {Application.unityVersion}, {SystemInfo.processorType}");
            Report.AppendLine();
            Report.AppendLine("| Cell / voxel | Grid cells | Stored bricks | Memory | Bake | Load | Noise | Threshold | Indoor source: cells (avg) | Indoor fill ms (avg / max) | Outdoor source: cells (avg) | Outdoor fill ms (avg / max) | µs per cell | Pushes per cell | Sample 32 events, ms | First hear, ms | Fill code |");
            Report.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

            DynamicReport.Clear();
            DynamicReport.AppendLine();
            DynamicReport.AppendLine("## Dynamic obstacle re-measure (door C of one house, closed <-> open 90 deg)");
            DynamicReport.AppendLine();
            DynamicReport.AppendLine("| Cell / voxel | Region cells (faces) | Voxels | Main: pose check + SyncTransforms ms (avg of 20) | Main: capture, first move ms | Main: capture, avg of 20 moves ms | Worker: voxel job ms | Main: whole Tick of a door move, Scheduled ms (avg / max of 20) | Worker: face bake ms | Worker: stamp ms | Static voxel cache (pre-warmed at load) | Spare pool at load (bricks + mask slots) | Load: obstacles ms (pre-warm ms) | Load: whole LoadGrid ms |");
            DynamicReport.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

            ListenerReport.Clear();
            ListenerReport.AppendLine();
            ListenerReport.AppendLine("## Listener fields (design 6.8), block of 9 houses, one listener, threshold 20 dB, budget 70 dB, radius 40 m");
            ListenerReport.AppendLine();
            ListenerReport.AppendLine("| Cell / voxel | Ear | Listener field cells | Worker: listener field fill ms (avg / max) | Main: emit covered, no fill ms (avg / max) | Main: emit that fills (gunshot, scheduled) ms (avg / max) | Sample 32 events through the listener field, ms | First hear through the listener field, ms | Sample 32 own-field events (fields off), ms |");
            ListenerReport.AppendLine("|---|---|---|---|---|---|---|---|---|");
            StartScenarioReport();
        }

        [OneTimeTearDown]
        public void WriteReport()
        {
            string path = Path.Combine(Application.dataPath, "..", "Logs", "Perception Hearing Perf.md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string all = Report.ToString() + DynamicReport + ListenerReport + ScenarioReport + AverageReport + WorstReport;
            File.WriteAllText(path, all);
            UnityEngine.Debug.Log(all);
        }

        [TestCase(1f, 5)]
        [TestCase(1f, 10)]
        [TestCase(0.5f, 5)]
        public void Block_Of_Nine_Houses(float cellSize, int subdivisions)
        {
            var volumes = new List<Bounds>();
            var points = new List<Vector3>();
            for (int z = 0; z < 3; z++)
            for (int x = 0; x < 3; x++)
            {
                HearingTestHouse house = BuildHouse(new Vector3(x * 26f, 0f, z * 18f));
                volumes.Add(house.Volume);
                foreach (string room in new[] { "A", "B", "C", "D", "E", "Outside" })
                    points.Add(house.Points[room]);
            }

            BakeAndLoad(volumes, cellSize, subdivisions, 20f);
            double bake = Grid.BakeSeconds;
            World.LoadGrid(Grid); // warm up the load jobs
            var loadTimer = Stopwatch.StartNew();
            World.LoadGrid(Grid);
            double loadMs = loadTimer.Elapsed.TotalMilliseconds;

            Vector3Int dims = Grid.CellDims;
            string gridInfo = $"| {cellSize} m / {cellSize / subdivisions:0.###} m | {dims.x}x{dims.y}x{dims.z} | {Grid.StoredBricks} | {Grid.MemoryBytes / 1024f:F0} KB | {bake:F2} s | {loadMs:F1} ms";

            // Warm up Burst and the allocator.
            World.Emit(points[0] + Feet, 55f, 40f, 1f);
            World.ClearEvents();

            Measure(gridInfo, points, "Running step 55 dB", 55f, 40f, 20f);
            Measure(gridInfo, points, "Running step 55 dB", 55f, 40f, 5f);
            Measure(gridInfo, points, "Door slam 85 dB, 40 m cap", 85f, 40f, 20f);
            Measure(gridInfo, points, "Gunshot 120 dB, 60 m cap", 120f, 60f, 20f);

            // Three residents per house (B, D, E), the fill stops once they are all reached.
            for (int i = 0; i < points.Count; i += 6)
            {
                AddListener(points[i + 1], 20f);
                AddListener(points[i + 3], 20f);
                AddListener(points[i + 4], 20f);
            }

            World.StopAtListeners = true;
            Measure(gridInfo, points, "Running step 55 dB, stop at 27 listeners", 55f, 40f, 20f);
            Measure(gridInfo, points, "Door slam 85 dB, stop at 27 listeners", 85f, 40f, 20f);
            Measure(gridInfo, points, "Gunshot 120 dB, stop at 27 listeners", 120f, 60f, 20f);
            RemoveListeners();
        }

        [TestCase(1f, 5, false)]
        [TestCase(0.5f, 5, false)]
        [TestCase(1f, 5, true)]
        [TestCase(0.5f, 5, true)]
        public void Door_Remeasure(float cellSize, int subdivisions, bool meshDoor)
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            Transform door = house.Root.Find("Door C (closed)");
            var hinge = new GameObject("Hinge C").transform;
            hinge.SetParent(house.Root, false);
            hinge.localPosition = new Vector3(6f, 1.05f, 2f);
            door.SetParent(hinge, true);
            var material = door.GetComponent<PerceptionMaterial>();
            if (meshDoor)
            {
                // The same door as a convex mesh collider: measured with physics queries, so it stays on the main thread.
                Object.DestroyImmediate(door.GetComponent<Collider>());
                var meshCollider = door.gameObject.AddComponent<MeshCollider>();
                meshCollider.sharedMesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
                meshCollider.convex = true;
            }

            material.Dynamic = true;
            material.StationaryTime = 0f;
            material.Register();
            BakeAndLoad(new[] { house.Volume }, cellSize, subdivisions, 20f); // Immediate mode: face bake and stamp run (and are timed) at once
            World.LoadGrid(Grid); // warm up (Burst, allocator), then time a load
            var loadTimer = Stopwatch.StartNew();
            World.LoadGrid(Grid);
            double loadMs = loadTimer.Elapsed.TotalMilliseconds;
            long cacheBytes = World.StaticVoxelCacheBytes;
            int cacheCells = World.StaticVoxelCacheCells;

            // The static voxels around the door's reach were cached at load: even the first move reads them from the cache.
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f);
            World.Tick();
            HearingWorld.ObstacleTiming first = World.LastObstacleTiming;
            Assert.That(first.StaticCached, "pre-warmed at load");
            Assert.That(first.VoxelJob, Is.EqualTo(!meshDoor));

            const int swings = 20;
            double rasterize = 0, face = 0, stamp = 0, voxels = 0, pose = 0, sync = 0;
            for (int i = 0; i < swings; i++)
            {
                hinge.localRotation = Quaternion.Euler(0f, i % 2 == 0 ? 0f : 90f, 0f);
                World.Tick();
                HearingWorld.ObstacleTiming t = World.LastObstacleTiming;
                Assert.That(t.StaticCached);
                Assert.That(t.VoxelJob, Is.EqualTo(!meshDoor), "a box door is voxelized by a worker, a mesh door on the main thread");
                rasterize += t.RasterizeMs;
                voxels += t.VoxelMs;
                pose += World.LastPoseCheckMs;
                sync += World.LastSyncMs;
                face += t.FaceMs;
                stamp += t.StampMs;
            }

            // The same moves in Scheduled mode: the whole Tick of the frame the door settles in (the main thread's share).
            World.CompleteAllFills();
            World.Mode = HearingWorld.FillMode.Scheduled;
            double tickSum = 0, tickMax = 0;
            var tickTimer = new Stopwatch();
            for (int i = 0; i < swings; i++)
            {
                hinge.localRotation = Quaternion.Euler(0f, i % 2 == 0 ? 0f : 90f, 0f);
                tickTimer.Restart();
                World.Tick();
                double ms = tickTimer.Elapsed.TotalMilliseconds;
                tickSum += ms;
                tickMax = System.Math.Max(tickMax, ms);
                System.Threading.Thread.Sleep(15); // the jobs finish between frames
                World.Tick();
            }

            World.CompleteObstacleUpdates();
            World.Mode = HearingWorld.FillMode.Immediate;

            DynamicReport.AppendLine($"| {cellSize} m / {cellSize / subdivisions:0.###} m{(meshDoor ? " (mesh collider door)" : "")} | {first.Cells} | {first.Voxels:N0} | {pose / swings:F3} ({sync / swings:F3}) | {first.RasterizeMs:F3} | {rasterize / swings:F3} | " +
                                     $"{voxels / swings:F3} | {tickSum / swings:F3} / {tickMax:F3} | {face / swings:F3} | {stamp / swings:F3} | {cacheCells} cells, {cacheBytes / 1024f:F0} KB | " +
                                     $"{World.LoadSpareCells} + {World.LoadSpareMasks}, {World.LoadSpareBytes / 1024f:F0} KB | {World.LoadObstaclesMs:F1} ({World.LoadPrewarmMs:F1}) | {loadMs:F1} |");
        }

        [TestCase(1f, 5)]
        [TestCase(0.5f, 5)]
        public void Listener_Fields(float cellSize, int subdivisions)
        {
            var volumes = new List<Bounds>();
            var points = new List<Vector3>();
            for (int z = 0; z < 3; z++)
            for (int x = 0; x < 3; x++)
            {
                HearingTestHouse house = BuildHouse(new Vector3(x * 26f, 0f, z * 18f));
                volumes.Add(house.Volume);
                foreach (string room in new[] { "A", "B", "C", "D", "E", "Outside" })
                    points.Add(house.Points[room]);
            }

            BakeAndLoad(volumes, cellSize, subdivisions, 20f);
            World.ListenerFields = ListenerFieldsMode.On;
            // The middle house (index 4): an ear in room B, and one in the street outside it.
            MeasureListenerField(cellSize, subdivisions, "room", points[4 * 6 + 1], points);
            MeasureListenerField(cellSize, subdivisions, "street", points[4 * 6 + 5], points);
        }

        private void MeasureListenerField(float cellSize, int subdivisions, string earLabel, Vector3 feet, List<Vector3> points)
        {
            RemoveListeners();
            World.ClearEvents();
            World.Mode = HearingWorld.FillMode.Immediate;
            World.StopAtListeners = true;
            NoiseListener listener = AddListener(feet, 20f);
            World.Tick();

            // Worker time of one listener field fill: the ear steps back and forth between two cells, every step refills (Immediate: timed).
            const int refills = 20;
            double fillMs = 0, fillMax = 0;
            long cells = 0;
            Vector3 step = new(cellSize * 1.01f, 0f, 0f);
            for (int i = 0; i < refills; i++)
            {
                listener.transform.position = feet + (i % 2 == 0 ? step : Vector3.zero);
                World.Tick();
                FillBuffers current = World.ListenerFieldOf(listener).Slot.Current;
                fillMs += current.FillMilliseconds;
                fillMax = System.Math.Max(fillMax, current.FillMilliseconds);
                cells += current.CellsSettled;
            }

            listener.transform.position = feet;
            World.Tick();

            // Main thread: an emit every listener has covered (no fill) vs a gunshot beyond the budget (schedules a fill).
            World.Mode = HearingWorld.FillMode.Scheduled;
            var near = new List<Vector3>();
            foreach (Vector3 p in points)
            {
                if (Vector3.Distance(p, listener.EarPosition) < 35f)
                    near.Add(p + Feet);
            }

            const int emits = 200;
            var timer = new Stopwatch();
            double coveredMs = 0, coveredMax = 0, fillingMs = 0, fillingMax = 0;
            World.Emit(near[0], 55f, 40f, 100f); // warm up
            World.Emit(near[0], 120f, 60f, 100f);
            World.CompleteAllFills();
            World.ClearEvents();
            int emitterFills = World.EmitterFillsStarted;
            for (int i = 0; i < emits; i++)
            {
                timer.Restart();
                NoiseEvent covered = World.Emit(near[i % near.Count], 55f, 40f, 100f);
                double ms = timer.Elapsed.TotalMilliseconds;
                Assert.That(covered == null || !covered.HasOwnField, "a covered footstep must not fill");
                coveredMs += ms;
                coveredMax = System.Math.Max(coveredMax, ms);

                timer.Restart();
                World.Emit(near[i % near.Count], 120f, 60f, 100f);
                ms = timer.Elapsed.TotalMilliseconds;
                fillingMs += ms;
                fillingMax = System.Math.Max(fillingMax, ms);
                World.CompleteAllFills(); // outside the timers: the next emit starts from an idle world
                World.ClearEvents();
            }

            Assert.That(World.EmitterFillsStarted - emitterFills, Is.EqualTo(emits), "only the gunshots filled");

            // Sampling: 32 footsteps heard through the listener field (no fills), the same through their own fields.
            World.Mode = HearingWorld.FillMode.Immediate;
            World.StopAtListeners = false; // far ones become events too (covered: fieldless), so there are 32 of them
            (double viaField, double first) = Sample32(listener, points);
            World.ListenerFields = ListenerFieldsMode.Off;
            (double ownFields, _) = Sample32(listener, points);
            World.ListenerFields = ListenerFieldsMode.On;
            World.StopAtListeners = true;

            ListenerReport.AppendLine($"| {cellSize} m / {cellSize / subdivisions:0.###} m | {earLabel} | {cells / refills} | {fillMs / refills:F3} / {fillMax:F3} | " +
                                      $"{coveredMs / emits:F4} / {coveredMax:F4} | {fillingMs / emits:F4} / {fillingMax:F4} | {viaField:F4} | {first:F4} | {ownFields:F4} |");
            World.ClearEvents();
        }

        private (double sampleMs, double firstMs) Sample32(NoiseListener listener, List<Vector3> points)
        {
            World.ClearEvents();
            for (int i = 0; i < points.Count && World.ActiveEvents.Count < 32; i++)
                World.Emit(points[i] + Feet, 55f, 40f, 100f);
            World.Tick();

            var results = new List<HeardNoise>();
            var query = new ListenerQuery
            {
                Ear = listener.EarPosition,
                ThresholdDb = 20f,
                MaskingMarginDb = NoiseListener.DefaultMaskingMarginDb,
                Listener = listener,
            };

            const int firsts = 50;
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < firsts; i++)
                World.Sample(query, results, new PerceivedCache()); // every walk again
            double firstMs = timer.Elapsed.TotalMilliseconds / firsts;

            var cache = new PerceivedCache();
            World.Sample(query, results, cache);
            const int samples = 2000;
            timer.Restart();
            for (int i = 0; i < samples; i++)
                World.Sample(query, results, cache);
            return (timer.Elapsed.TotalMilliseconds / samples, firstMs);
        }

        private void Measure(string gridInfo, List<Vector3> points, string label, float db, float maxRadius, float threshold)
        {
            World.ClearEvents();
            World.DefaultThresholdDb = threshold;
            // Every 6th point (index 5) is the street outside a house; the rest are rooms.
            var inside = new Stats();
            var outside = new Stats();
            bool managed = false;
            for (int i = 0; i < points.Count; i++)
            {
                World.ClearEvents();
                NoiseEvent noise = World.Emit(points[i] + Feet, db, maxRadius, 100f);
                if (noise == null)
                    continue;
                managed |= noise.RanWithoutBurst;
                (i % 6 == 5 ? outside : inside).Add(noise);
            }

            // Sampling cost with up to 32 active events.
            World.ClearEvents();
            for (int i = 0; i < points.Count && World.ActiveEvents.Count < 32; i++)
                World.Emit(points[i] + Feet, db, maxRadius, 100f);

            // Each sample point is a listener with its own perceived-position cache, as NoiseListener has.
            var results = new List<HeardNoise>();
            var caches = new List<PerceivedCache>();
            foreach (Vector3 _ in points)
                caches.Add(new PerceivedCache());
            // First hear: every listener once, with the perceived-position walk of each noise it hears (cached after that).
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < points.Count; i++)
                World.Sample(points[i] + Ear, threshold, results, caches[i]);
            double firstMs = timer.Elapsed.TotalMilliseconds / points.Count;

            // Steady state: what a listener costs every frame.
            const int samples = 2000;
            timer.Restart();
            for (int i = 0; i < samples; i++)
                World.Sample(points[i % points.Count] + Ear, threshold, results, caches[i % points.Count]);
            double sampleMs = timer.Elapsed.TotalMilliseconds / samples;

            long allCells = inside.Cells + outside.Cells;
            double perCell = allCells > 0 ? (inside.Ms + outside.Ms) * 1000.0 / allCells : 0;
            Report.AppendLine($"{gridInfo} | {label} | {threshold} dB | {inside.AvgCells} | {inside.AvgMs:F3} / {inside.MaxMs:F3} | {outside.AvgCells} | " +
                              $"{outside.AvgMs:F3} / {outside.MaxMs:F3} | {perCell:F3} | {(allCells > 0 ? (double)(inside.Pushes + outside.Pushes) / allCells : 0):F1} | {sampleMs:F4} | {firstMs:F4} | {(managed ? "managed" : "Burst")} |");
            World.ClearEvents();
            Assert.That(inside.Count, Is.GreaterThan(0));
        }

        private sealed class Stats
        {
            public int Count;
            public long Cells;
            public double Ms;
            public double MaxMs;
            public long Pushes;

            public long AvgCells => Count > 0 ? Cells / Count : 0;
            public double AvgMs => Count > 0 ? Ms / Count : 0;

            public void Add(NoiseEvent noise)
            {
                Count++;
                Cells += noise.CellsSettled;
                Pushes += noise.HeapPushes;
                Ms += noise.FillMilliseconds;
                MaxMs = System.Math.Max(MaxMs, noise.FillMilliseconds);
            }
        }
    }
}
