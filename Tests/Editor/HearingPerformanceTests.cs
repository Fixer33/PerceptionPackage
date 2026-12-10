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
    public sealed class HearingPerformanceTests : HearingTestBase
    {
        private static readonly StringBuilder Report = new();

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
        }

        [OneTimeTearDown]
        public void WriteReport()
        {
            string path = Path.Combine(Application.dataPath, "..", "Logs", "Perception Hearing Perf.md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Report.ToString());
            UnityEngine.Debug.Log(Report.ToString());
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
            var caches = new List<Dictionary<int, (Vector3, bool)>>();
            foreach (Vector3 _ in points)
                caches.Add(new Dictionary<int, (Vector3, bool)>());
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
