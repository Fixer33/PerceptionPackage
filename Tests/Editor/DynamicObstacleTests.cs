using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using UnityEditor;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using Unity.Profiling;
using UnityEngine.TestTools;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Phase 3 of the hearing module (design 6.7): dynamic obstacles re-measured at runtime in their current pose. A runtime measurement
    /// gives the same bytes as a full bake with the obstacle static; doors that close muffle; stamps never overlap a fill reading the grid
    /// and never block the main thread.
    /// </summary>
    public sealed class DynamicObstacleTests : HearingTestBase
    {
        private const float SourceDb = 70f;

        [TearDown]
        public void OpenTheGate()
        {
            Interlocked.Exchange(ref GateJob.Open, 1);
            if (World != null)
                World.FillDependency = default;
        }

        // ---- fixtures --------------------------------------------------------------------------------------------------------------
        /// <summary>Puts a door of the house on a hinge at its -X edge; rotating the hinge about Y opens it.</summary>
        private static PerceptionMaterial HingeDoor(Transform root, string name, Vector3 hingeLocal, float angle, out Transform hinge)
        {
            Transform door = root.Find(name);
            Assert.That(door, Is.Not.Null, name);
            hinge = new GameObject(name + " hinge").transform;
            hinge.SetParent(root, false);
            hinge.localPosition = hingeLocal;
            door.SetParent(hinge, true);
            hinge.localRotation = Quaternion.Euler(0f, angle, 0f);
            return door.GetComponent<PerceptionMaterial>();
        }

        /// <summary>House with door C on a hinge (90 = open into room B), dynamic and registered, baked and loaded (measured at load).</summary>
        private (HearingTestHouse house, PerceptionMaterial door, Transform hinge) HouseWithDynamicDoor(float angle, float cellSize = 1f, int subdivisions = 5)
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            PerceptionMaterial door = HingeDoor(house.Root, "Door C (closed)", new Vector3(6f, 1.05f, 2f), angle, out Transform hinge);
            door.Dynamic = true;
            door.Register();
            BakeAndLoad(new[] { house.Volume }, cellSize, subdivisions, 0f);
            return (house, door, hinge);
        }

        private HearingGridData BakeStatic(IReadOnlyList<Bounds> volumes, float cellSize, int subdivisions)
        {
            HearingGridData grid = Own(ScriptableObject.CreateInstance<HearingGridData>());
            grid.CellSize = cellSize;
            grid.GeometrySubdivisions = subdivisions;
            HearingGridBaker.Bake(grid, volumes);
            return grid;
        }

        private GameObject Box(Transform parent, Vector3 center, Vector3 size, PerceptionMaterialData material, string name = "Box")
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = center;
            go.transform.localScale = size;
            go.AddComponent<PerceptionMaterial>().Data = material;
            return go;
        }

        /// <summary>
        /// A 6 x 3 x 6 m shed with 0.3 m concrete walls tight to its volume and a 1 x 2.1 m door in the south (volume edge) wall,
        /// hinged at x 0 (-90 = open inward).
        /// </summary>
        private (Bounds volume, PerceptionMaterial door, Transform hinge) Shed(Vector3 o, float angle)
        {
            Transform root = Own(new GameObject("Shed")).transform;
            root.position = o;
            PerceptionMaterialData concrete = Own(PerceptionMaterialData.Create(0.9f, "Concrete"));
            PerceptionMaterialData wood = Own(PerceptionMaterialData.Create(0.9f, "Door"));
            Box(root, new Vector3(0f, 0.1f, 0f), new Vector3(6f, 0.2f, 6f), concrete, "Floor");
            Box(root, new Vector3(0f, 2.9f, 0f), new Vector3(6f, 0.2f, 6f), concrete, "Roof");
            Box(root, new Vector3(0f, 1.5f, 2.85f), new Vector3(6f, 3f, 0.3f), concrete, "Wall N");
            Box(root, new Vector3(2.85f, 1.5f, 0f), new Vector3(0.3f, 3f, 6f), concrete, "Wall E");
            Box(root, new Vector3(-2.85f, 1.5f, 0f), new Vector3(0.3f, 3f, 6f), concrete, "Wall W");
            Box(root, new Vector3(-1.5f, 1.5f, -2.85f), new Vector3(3f, 3f, 0.3f), concrete, "Wall S 1");
            Box(root, new Vector3(2f, 1.5f, -2.85f), new Vector3(2f, 3f, 0.3f), concrete, "Wall S 2");
            Box(root, new Vector3(0.5f, 2.55f, -2.85f), new Vector3(1f, 0.9f, 0.3f), concrete, "Lintel");
            Box(root, new Vector3(0.5f, 1.05f, -2.85f), new Vector3(1f, 2.1f, 0.05f), wood, "Door");
            PerceptionMaterial door = HingeDoor(root, "Door", new Vector3(0f, 1.05f, -2.85f), angle, out Transform hinge);
            return (new Bounds(o + new Vector3(0f, 1.5f, 0f), new Vector3(6f, 3f, 6f)), door, hinge);
        }

        /// <summary>Every byte of the runtime grid equals the full static bake.</summary>
        private void AssertRuntimeEqualsBake(HearingGridData expected)
        {
            Assert.That(expected.CellDims, Is.EqualTo(Grid.CellDims));
            Assert.That(expected.Origin, Is.EqualTo(Grid.Origin));
            Vector3Int dims = expected.CellDims;
            int mismatches = 0;
            string first = null;
            var lowest = new Vector3Int(int.MaxValue, int.MaxValue, int.MaxValue);
            var highest = new Vector3Int(int.MinValue, int.MinValue, int.MinValue);
            for (int z = 0; z < dims.z; z++)
            for (int y = 0; y < dims.y; y++)
            for (int x = 0; x < dims.x; x++)
            for (int i = 0; i < HearingGridData.CellStride; i++)
            {
                var cell = new Vector3Int(x, y, z);
                byte baked = expected.ReadCell(cell, i);
                byte runtime = World.ReadRuntimeCell(new int3(x, y, z), i);
                if (baked == runtime)
                    continue;
                mismatches++;
                lowest = Vector3Int.Min(lowest, cell);
                highest = Vector3Int.Max(highest, cell);
                first ??= $"cell {cell} byte {i}: static bake {baked}, runtime {runtime}";
            }

            Assert.That(mismatches, Is.Zero, $"{first} ({mismatches} bytes differ, cells {lowest} to {highest})");
        }

        /// <summary>The runtime grid differs from the dynamic bake somewhere (the obstacle really was stamped).</summary>
        private void AssertStamped()
        {
            Vector3Int dims = Grid.CellDims;
            int changed = 0;
            for (int z = 0; z < dims.z; z++)
            for (int y = 0; y < dims.y; y++)
            for (int x = 0; x < dims.x; x++)
            for (int i = 0; i < HearingGridData.CellStride; i++)
            {
                if (Grid.ReadCell(new Vector3Int(x, y, z), i) != World.ReadRuntimeCell(new int3(x, y, z), i))
                    changed++;
            }

            Assert.That(changed, Is.GreaterThan(0), "the obstacle changed nothing in the grid");
        }

        private static float Factor(HearingGridData grid, byte value) =>
            value == HearingGridData.Blocking ? float.PositiveInfinity : math.pow(10f, value * grid.DbPerUnit / 20f);

        /// <summary>The outside-face factors of every boundary cell equal the static bake's.</summary>
        private int AssertBoundaryEqualsBake(HearingGridData expected)
        {
            int differsFromDynamicBake = 0;
            Vector3Int dims = expected.CellDims;
            for (int i = 0; i < expected.BoundaryCells.Length; i++)
            {
                int linear = expected.BoundaryCells[i];
                var cell = new int3(linear % dims.x, linear / dims.x % dims.y, linear / (dims.x * dims.y));
                Assert.That(World.RuntimeBoundary(cell, out BoundaryCell entry), $"boundary cell {cell}");
                int dynamicIndex = System.Array.IndexOf(Grid.BoundaryCells, linear);
                for (int k = 0; k < 6; k++)
                {
                    int axis = k >> 1;
                    int3 d = int3.zero;
                    d[axis] = (k & 1) == 0 ? -1 : 1;
                    if (!World.IsOutsideCell(cell + d))
                        continue;
                    float want = Factor(expected, expected.BoundaryLoss[i * 6 + k]);
                    float got = (k & 1) == 0 ? entry.FactorNeg[axis] : entry.FactorPos[axis];
                    if (float.IsPositiveInfinity(want))
                        Assert.That(float.IsPositiveInfinity(got), $"cell {cell} side {k}: blocking expected, got {got}");
                    else
                        Assert.That(got, Is.EqualTo(want).Within(want * 1e-5f), $"cell {cell} side {k}");
                    if (dynamicIndex >= 0 && expected.BoundaryLoss[i * 6 + k] != Grid.BoundaryLoss[dynamicIndex * 6 + k])
                        differsFromDynamicBake++;
                }
            }

            return differsFromDynamicBake;
        }

        private float LevelAt(Vector3 source, Vector3 ear)
        {
            Assert.That(Hear(source, SourceDb, ear, 0f, out HeardNoise heard), "not heard");
            return heard.LevelDb;
        }

        /// <summary>Ticks once, then again after the obstacle's stationary time (it settled).</summary>
        private void TickUntilSettled(PerceptionMaterial obstacle)
        {
            World.Tick();
            World.AdvanceManualTime(obstacle.StationaryTime + 0.01f);
            World.Tick();
        }

        // ---- correctness -----------------------------------------------------------------------------------------------------------
        [TestCase(1f, 5, 0f)]
        [TestCase(1f, 5, 90f)]
        [TestCase(1f, 5, 45f)]
        [TestCase(0.5f, 5, 0f)]
        [TestCase(0.5f, 5, 90f)]
        public void DoorMeasuredAtRuntime_GivesTheBytesOfAStaticBake(float cellSize, int subdivisions, float angle)
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            PerceptionMaterial door = HingeDoor(house.Root, "Door C (closed)", new Vector3(6f, 1.05f, 2f), angle, out _);
            HearingGridData staticBake = BakeStatic(new[] { house.Volume }, cellSize, subdivisions);

            door.Dynamic = true;
            door.Register();
            BakeAndLoad(new[] { house.Volume }, cellSize, subdivisions, 0f); // measured at load
            AssertStamped();
            AssertRuntimeEqualsBake(staticBake);
        }

        [TestCase(1f, 5, 0f)]
        [TestCase(1f, 5, 90f)]
        [TestCase(0.5f, 5, 0f)]
        [TestCase(0.5f, 5, 90f)]
        public void ExteriorDoorMeasuredAtRuntime_GivesTheBytesAndBoundaryOfAStaticBake(float cellSize, int subdivisions, float closedOpen)
        {
            float angle = -closedOpen; // inward
            (Bounds volume, PerceptionMaterial door, _) = Shed(new Vector3(40f, 0f, 0f), angle);
            HearingGridData staticBake = BakeStatic(new[] { volume }, cellSize, subdivisions);

            door.Dynamic = true;
            BakeAndLoad(new[] { volume }, cellSize, subdivisions, 0f);
            door.Register(); // registered after load: measured by the next Tick
            World.Tick();
            AssertStamped();
            AssertRuntimeEqualsBake(staticBake);
            int differs = AssertBoundaryEqualsBake(staticBake);
            if (closedOpen == 0f)
                Assert.That(differs, Is.GreaterThan(0), "the closed door changes the doorway's outside faces");
        }

        // ---- behaviour -------------------------------------------------------------------------------------------------------------
        [Test]
        public void FootstepThroughOpenDoor_IsMuffledOnceTheDoorClosesAndSettles()
        {
            (HearingTestHouse house, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(90f);
            Vector3 source = house.Points["C"] + Feet;
            Vector3 ear = house.Points["B"] + Ear;
            float open = LevelAt(source, ear);
            int stamps = World.StampsScheduled;

            hinge.localRotation = Quaternion.identity; // closes
            World.Tick();
            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.StampsScheduled, Is.EqualTo(stamps), "not measured before it has been still for StationaryTime");
            Assert.That(LevelAt(source, ear), Is.EqualTo(open).Within(0.001f));

            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 1), "measured once still for StationaryTime");
            float closed = LevelAt(source, ear);
            Assert.That(closed, Is.LessThan(open - 5f), $"open {open:F1} dB, closed {closed:F1} dB");
        }

        [Test]
        public void MovingDoor_IsNotMeasuredWhileItMoves_UnlessUpdateWhileMoving()
        {
            (_, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(90f);
            int stamps = World.StampsScheduled;
            float angle = 90f;
            for (int i = 0; i < 8; i++)
            {
                angle -= 5f;
                hinge.localRotation = Quaternion.Euler(0f, angle, 0f);
                World.Tick();
                World.AdvanceManualTime(0.05f);
            }

            Assert.That(World.StampsScheduled, Is.EqualTo(stamps), "never still for StationaryTime: not measured");

            door.UpdateWhileMoving = 0.2f;
            for (int i = 0; i < 8; i++)
            {
                angle -= 5f;
                hinge.localRotation = Quaternion.Euler(0f, angle, 0f);
                World.Tick();
                World.AdvanceManualTime(0.05f);
            }

            Assert.That(World.StampsScheduled - stamps, Is.InRange(1, 3), "every 0.2 s while it keeps moving");
            int moving = World.StampsScheduled;
            World.AdvanceManualTime(0.2f);
            World.Tick();
            Assert.That(World.StampsScheduled, Is.EqualTo(moving + 1), "and once more when it stops");
        }

        [Test]
        public void DisablingAClosedDoor_OpensTheDoorway_AndEnablingClosesItAgain()
        {
            (HearingTestHouse house, PerceptionMaterial door, _) = HouseWithDynamicDoor(0f);
            Vector3 source = house.Points["C"] + Feet;
            Vector3 ear = house.Points["B"] + Ear;
            float closed = LevelAt(source, ear);

            door.Unregister();
            World.Tick();
            float gone = LevelAt(source, ear);
            Assert.That(gone, Is.GreaterThan(closed + 5f), $"closed {closed:F1} dB, disabled {gone:F1} dB");

            door.Register();
            World.Tick();
            Assert.That(LevelAt(source, ear), Is.EqualTo(closed).Within(0.001f));
        }

        [Test]
        public void WallMovedIntoAnAirBrick_GetsASlot_AndBlocks()
        {
            // A big empty volume: its middle bricks are free air (no cells, no masks). Origin -25, bricks of 8 m: brick 3 = -1..7 m.
            PerceptionMaterialData soundproof = Own(PerceptionMaterialData.Create(1f, "Soundproof"));
            Transform root = Own(new GameObject("Movable wall root")).transform;
            GameObject wall = Box(root, new Vector3(0f, 1000f, 0f), new Vector3(0.3f, 6f, 6f), soundproof, "Movable wall");
            PerceptionMaterial material = wall.GetComponent<PerceptionMaterial>();
            material.Dynamic = true;
            material.Register();
            BakeAndLoad(new[] { new Bounds(Vector3.zero, Vector3.one * 48f) }, 1f, 5, 0f);

            Vector3 source = new(2.5f, 3.5f, 3.5f);
            Vector3 ear = new(4.5f, 3.5f, 3.5f);
            int3 cell = World.View.WorldToCell(source);
            Assert.That(World.RuntimeBrickSlot(cell), Is.EqualTo(HearingGridData.BrickAir));
            Assert.That(World.RuntimeMoveSlot(cell), Is.EqualTo(MoveTable.FreeBrick));
            float before = LevelAt(source, ear);

            wall.transform.position = new Vector3(3.15f, 3f, 3f); // x 3.0..3.3, y 0..6, z 0..6: between the source and the ear
            TickUntilSettled(material);

            Assert.That(World.RuntimeBrickSlot(cell), Is.GreaterThanOrEqualTo(0), "the air brick got a cell slot");
            Assert.That(World.RuntimeMoveSlot(cell), Is.GreaterThanOrEqualTo(0), "and a mask slot");
            Assert.That(World.ReadRuntimeCell(cell, 0), Is.EqualTo(HearingGridData.Blocking), "the face into the wall's cell blocks");
            float after = LevelAt(source, ear);
            Assert.That(after, Is.LessThan(before - 5f), $"before {before:F1} dB, after {after:F1} dB (around the wall)");
        }

        [Test]
        public void SparePoolTooSmall_RegionWaitsUntilNothingIsInFlight_ThenThePoolGrows()
        {
            HearingWorld.SpareSlotsOverride = 0;
            try
            {
                PerceptionMaterialData soundproof = Own(PerceptionMaterialData.Create(1f, "Soundproof"));
                Transform root = Own(new GameObject("Movable wall root")).transform;
                GameObject wall = Box(root, new Vector3(0f, 1000f, 0f), new Vector3(0.3f, 6f, 6f), soundproof, "Movable wall");
                PerceptionMaterial material = wall.GetComponent<PerceptionMaterial>();
                material.Dynamic = true;
                material.StationaryTime = 0f;
                material.Register();
                BakeAndLoad(new[] { new Bounds(Vector3.zero, Vector3.one * 48f) }, 1f, 5, 0f);
                Assert.That(World.CellSlotsFree, Is.Zero);
                Assert.That(World.MaskSlotsFree, Is.Zero);

                World.Mode = HearingWorld.FillMode.Scheduled;
                CloseTheGate();
                NoiseEvent held;
                int stamps = World.StampsScheduled;
                try
                {
                    held = World.Emit(new Vector3(2.5f, 3.5f, 3.5f), SourceDb, 60f, 5f);
                    wall.transform.position = new Vector3(3.15f, 3f, 3f);
                    World.Tick();
                    World.Tick();
                    Assert.That(World.WaitingForGrowth, "the region needs slots the pool does not have");
                    Assert.That(World.PoolGrowths, Is.Zero, "a fill is in flight: the arrays it holds are not reallocated");
                    Assert.That(World.StampsScheduled, Is.EqualTo(stamps));
                    Assert.That(World.QueuedObstacleRegions, Is.EqualTo(1));
                }
                finally
                {
                    OpenTheGateNow();
                }

                var wait = Stopwatch.StartNew();
                while (World.StampsScheduled == stamps && wait.ElapsedMilliseconds < 8000)
                {
                    World.Tick();
                    Thread.Sleep(1);
                }

                Assert.That(World.PoolGrowths, Is.EqualTo(1));
                Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 1));
                Assert.That(held.IsComplete);
                int3 cell = World.View.WorldToCell(new Vector3(2.5f, 3.5f, 3.5f));
                Assert.That(World.ReadRuntimeCell(cell, 0), Is.EqualTo(HearingGridData.Blocking));
                Assert.That(World.RuntimeMoveSlot(cell), Is.GreaterThanOrEqualTo(0));
            }
            finally
            {
                HearingWorld.SpareSlotsOverride = -1;
            }
        }

        [Test]
        public void ContinuousNoise_IsRefilled_WhenADoorNearItChanges()
        {
            (HearingTestHouse house, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(90f);
            door.StationaryTime = 0f;
            NoiseProfile profile = Own(NoiseProfile.Create(SourceDb, 200f, 1f, 0.5f));
            profile.Mode = NoiseMode.Continuous;
            profile.Envelope = new AnimationCurve(new Keyframe(0f, 1f));
            profile.PropagationSpeed = 0f;

            NoiseEvent noise = World.EmitContinuous(house.Points["C"] + Feet, profile);
            var results = new List<HeardNoise>();
            World.Sample(house.Points["B"] + Ear, 0f, results);
            Assert.That(results.Count, Is.EqualTo(1));
            float open = results[0].LevelDb;
            int version = noise.FieldVersion;

            var changed = new List<(int3 min, int3 max)>();
            World.GridChanged += (min, max) => changed.Add((min, max));
            hinge.localRotation = Quaternion.identity;
            World.Tick(); // stamp, then the refill it asked for (Immediate mode: both done here)

            Assert.That(changed.Count, Is.EqualTo(1));
            int3 doorBrick = World.View.WorldToCell(new Vector3(6.5f, 1f, 2f)) >> 3;
            Assert.That(math.all(changed[0].min <= doorBrick) && math.all(changed[0].max >= doorBrick), "the signal covers the door's brick");
            Assert.That(noise.FieldVersion, Is.EqualTo(version + 1), "refilled after the stamp");
            World.Sample(house.Points["B"] + Ear, 0f, results);
            Assert.That(results[0].LevelDb, Is.LessThan(open - 5f));
        }

        [Test]
        public void RegionsBeyondTheBudget_WaitForTheNextFrame()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            PerceptionMaterial doorC = HingeDoor(house.Root, "Door C (closed)", new Vector3(6f, 1.05f, 2f), 0f, out Transform hingeC);
            PerceptionMaterialData wood = Own(PerceptionMaterialData.Create(0.9f, "Window"));
            GameObject shutter = Box(house.Root, new Vector3(-8f, 1.5f, 3f), new Vector3(1f, 1f, 0.05f), wood, "Shutter in A");
            PerceptionMaterial shutterMaterial = shutter.GetComponent<PerceptionMaterial>();
            foreach (PerceptionMaterial m in new[] { doorC, shutterMaterial })
            {
                m.Dynamic = true;
                m.StationaryTime = 0f;
                m.Register();
            }

            BakeAndLoad(new[] { house.Volume }, 1f, 5, 0f);
            World.DynamicBudgetMs = 0f; // one region per frame
            int stamps = World.StampsScheduled;

            hingeC.localRotation = Quaternion.Euler(0f, 90f, 0f);
            shutter.transform.localPosition += new Vector3(0f, 0f, 1f);
            World.Tick();
            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 1));
            Assert.That(World.QueuedObstacleRegions, Is.EqualTo(1), "the other region waits");
            World.Tick();
            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 2));
            Assert.That(World.QueuedObstacleRegions, Is.Zero);
        }

        // ---- bake settings at runtime ------------------------------------------------------------------------------------------------
        [Test]
        public void RuntimeRemeasure_UsesTheSettingsRecordedAtBake_NotTheLiveAssetFields()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            PerceptionMaterial door = HingeDoor(house.Root, "Door C (closed)", new Vector3(6f, 1.05f, 2f), 45f, out Transform hinge);
            door.Data = null; // default suppression and the reference dB per metre decide its loss
            door.StationaryTime = 0f;
            HearingGridData bake45 = BakeStatic(new[] { house.Volume }, 1f, 5);
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f);
            HearingGridData bake90 = BakeStatic(new[] { house.Volume }, 1f, 5);
            hinge.localRotation = Quaternion.Euler(0f, 45f, 0f);

            door.Dynamic = true;
            door.Register();
            Grid = Own(ScriptableObject.CreateInstance<HearingGridData>());
            Grid.CellSize = 1f;
            Grid.GeometrySubdivisions = 5;
            HearingGridBaker.Bake(Grid, new[] { house.Volume });
            Assert.That(Grid.HasBakedSettings);

            // Every setting the runtime measure reads, changed after the bake.
            Grid.DefaultSuppression = 0.5f;
            Grid.ReferenceDbPerMetre = 5f;
            Grid.DbPerUnit = 1.5f;
            Grid.SubSamples = 4;
            Grid.BakeLayers = 0;
            Grid.CellSize = 2f;
            Grid.GeometrySubdivisions = 3;
            Assert.That(Grid.BakedSettings.DefaultSuppression, Is.EqualTo(0.9f));

            World = new GameObject("Hearing World (test)").AddComponent<HearingWorld>();
            World.Mode = HearingWorld.FillMode.Immediate;
            World.LoadGrid(Grid);
            World.MakeCurrent();
            World.SetManualTime(0f);
            Assert.That(World.IsReady);

            AssertStamped();
            AssertRuntimeEqualsBake(bake45);
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f);
            TickUntilSettled(door);
            AssertRuntimeEqualsBake(bake90);
        }

        [Test]
        public void GridBakedBeforeSettingsWereRecorded_FallsBackToTheLiveFields_WithOneWarning()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            Grid = Own(ScriptableObject.CreateInstance<HearingGridData>());
            HearingGridBaker.Bake(Grid, new[] { house.Volume });
            var serialized = new SerializedObject(Grid);
            serialized.FindProperty("_hasBakedSettings").boolValue = false;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            Assert.That(Grid.HasBakedSettings, Is.False);

            LogAssert.Expect(LogType.Warning, new Regex("baked before its bake settings were recorded"));
            World = new GameObject("Hearing World (test)").AddComponent<HearingWorld>();
            World.LoadGrid(Grid);
            Assert.That(World.IsReady);
            Assert.That(Grid.BakedSettings.DbPerUnit, Is.EqualTo(Grid.DbPerUnit)); // no second warning (LogAssert would fail the test)
        }

        // ---- pre-warmed static cache -------------------------------------------------------------------------------------------------
        [Test]
        public void StaticVoxelsAroundEveryObstacle_AreCachedAtLoad_SoTheFirstMoveIsCached()
        {
            (_, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(0f);
            door.StationaryTime = 0f;
            Assert.That(World.StaticVoxelCacheCells, Is.GreaterThan(0));
            Assert.That(World.PrewarmSlicesPending, Is.Zero);
            int stamps = World.StampsScheduled;
            int cells = World.StaticVoxelCacheCells;

            foreach (float angle in new[] { 90f, 45f, 135f, 0f, -90f })
            {
                hinge.localRotation = Quaternion.Euler(0f, angle, 0f);
                World.Tick();
                Assert.That(World.LastObstacleTiming.StaticCached, $"angle {angle}: the swing is inside the pre-warmed area");
            }

            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 5));
            Assert.That(World.StaticVoxelCacheCells, Is.EqualTo(cells), "nothing new was rasterized");
        }

        [Test]
        public void ObstacleRegisteredAfterLoad_IsPrewarmedInSlices_UnderTheBudget()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            PerceptionMaterial door = HingeDoor(house.Root, "Door C (closed)", new Vector3(6f, 1.05f, 2f), 0f, out Transform hinge);
            door.Dynamic = true; // not registered yet (edit mode)
            door.StationaryTime = 0f;
            BakeAndLoad(new[] { house.Volume }, 1f, 5, 0f);
            Assert.That(World.TrackedObstacles, Is.Zero);
            World.DynamicBudgetMs = 0f; // one slice per frame
            int cells = World.StaticVoxelCacheCells;

            door.Register();
            World.Tick(); // measures the door (a region), nothing else fits the budget
            Assert.That(World.TrackedObstacles, Is.EqualTo(1));
            int pending = World.PrewarmSlicesPending;
            Assert.That(pending, Is.GreaterThan(3), "the reach is spread over several slices");

            World.Tick();
            Assert.That(World.PrewarmSlicesPending, Is.EqualTo(pending - 1), "one slice per frame at zero budget");

            int frames = 0;
            while (World.PrewarmSlicesPending > 0 && frames++ < 2000)
                World.Tick();
            Assert.That(World.PrewarmSlicesPending, Is.Zero);
            Assert.That(World.StaticVoxelCacheCells, Is.GreaterThan(cells));

            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f);
            World.Tick();
            Assert.That(World.LastObstacleTiming.StaticCached, "a move inside the swing reads only the cache");
        }

        [Test]
        public void SweepMargin_WidensThePrewarmedArea()
        {
            (_, PerceptionMaterial door, _) = HouseWithDynamicDoor(0f);
            int plain = World.StaticVoxelCacheCells;

            door.SweepMargin = new Vector3(0f, 3f, 0f);
            World.LoadGrid(Grid);
            Assert.That(World.StaticVoxelCacheCells, Is.GreaterThan(plain));
            Assert.That(door.SweepMargin, Is.EqualTo(new Vector3(0f, 3f, 0f)));
        }

        // ---- colliders ---------------------------------------------------------------------------------------------------------------
        /// <summary>A dynamic material on an empty root; its colliders are children (no material of their own).</summary>
        private (PerceptionMaterial material, Transform root) EmptyRootObstacle()
        {
            PerceptionMaterialData soundproof = Own(PerceptionMaterialData.Create(1f, "Soundproof"));
            Transform root = Own(new GameObject("Animated root")).transform;
            PerceptionMaterial material = root.gameObject.AddComponent<PerceptionMaterial>();
            material.Data = soundproof;
            material.Dynamic = true;
            material.StationaryTime = 0f;
            return (material, root);
        }

        private static Transform ChildBox(Transform root, Vector3 center, Vector3 size)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.transform.SetParent(root, false);
            go.transform.localPosition = center;
            go.transform.localScale = size;
            return go.transform;
        }

        [Test]
        public void RotatingOnlyAChildCollider_TriggersARemeasure()
        {
            (PerceptionMaterial material, Transform root) = EmptyRootObstacle();
            Transform wall = ChildBox(root, new Vector3(3.15f, 3f, 3f), new Vector3(0.3f, 6f, 6f));
            material.Register();
            BakeAndLoad(new[] { new Bounds(Vector3.zero, Vector3.one * 48f) }, 1f, 5, 0f);
            int3 cell = World.View.WorldToCell(new Vector3(2.5f, 3.5f, 3.5f));
            Assert.That(World.ReadRuntimeCell(cell, 0), Is.EqualTo(HearingGridData.Blocking), "the wall stands between the cells");

            TickUntilSettled(material);
            int stamps = World.StampsScheduled;
            wall.localRotation = Quaternion.Euler(0f, 90f, 0f); // the root and the material's transform never move
            TickUntilSettled(material);
            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 1), "the child collider moved: measured");
            Assert.That(World.ReadRuntimeCell(cell, 0), Is.Not.EqualTo(HearingGridData.Blocking), "the wall turned away");

            TickUntilSettled(material);
            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 1), "nothing moved: not measured again");
        }

        [Test]
        public void ColliderAddedAtRuntime_IsMeasuredAfterRefreshColliders()
        {
            (PerceptionMaterial material, Transform root) = EmptyRootObstacle();
            ChildBox(root, new Vector3(10f, 3f, -10f), new Vector3(0.2f, 0.2f, 0.2f));
            material.Register();
            BakeAndLoad(new[] { new Bounds(Vector3.zero, Vector3.one * 48f) }, 1f, 5, 0f);
            int3 cell = World.View.WorldToCell(new Vector3(2.5f, 3.5f, 3.5f));
            int stamps = World.StampsScheduled;

            ChildBox(root, new Vector3(3.15f, 3f, 3f), new Vector3(0.3f, 6f, 6f));
            TickUntilSettled(material);
            Assert.That(World.StampsScheduled, Is.EqualTo(stamps), "a collider the world does not know of is not noticed");
            Assert.That(World.ReadRuntimeCell(cell, 0), Is.Not.EqualTo(HearingGridData.Blocking));

            material.RefreshColliders();
            for (int frame = 0; frame < 50 && (frame == 0 || World.QueuedObstacleRegions > 0); frame++)
                World.Tick(); // the old and new shape are far apart: more than the region cap, so several regions under the budget
            Assert.That(World.StampsScheduled, Is.GreaterThan(stamps));
            Assert.That(World.ReadRuntimeCell(cell, 0), Is.EqualTo(HearingGridData.Blocking), "the new wall is in the grid");
        }

        // ---- concurrency -----------------------------------------------------------------------------------------------------------
        [Test]
        public void StampWaitsForTheFillInFlight_NeverBlocks_AndLaterFillsSeeTheNewGrid()
        {
            (HearingTestHouse house, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(90f);
            door.StationaryTime = 0f;
            Vector3 source = house.Points["C"] + Feet;
            Vector3 ear = house.Points["B"] + Ear;

            // Reference levels (Immediate mode): open, closed, open again.
            float open = LevelAt(source, ear);
            hinge.localRotation = Quaternion.identity;
            World.Tick();
            float closed = LevelAt(source, ear);
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f);
            World.Tick();
            Assert.That(LevelAt(source, ear), Is.EqualTo(open).Within(0.001f));
            Assert.That(closed, Is.LessThan(open - 5f));
            World.ClearEvents();

            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseEvent heardBefore = World.Emit(source, SourceDb, 60f, 5f);
            World.CompleteAllFills(); // a finished event a new listener will hear for the first time while the stamp runs

            CloseTheGate();
            NoiseEvent during;
            NoiseEvent after;
            var results = new List<HeardNoise>();
            try
            {
                during = World.Emit(source, SourceDb, 60f, 5f); // held back by the gate
                hinge.localRotation = Quaternion.identity;
                var timer = Stopwatch.StartNew();
                World.Tick(); // schedules the stamp after the held fill
                after = World.Emit(source, SourceDb, 60f, 5f); // after the stamp
                World.Sample(ear, 0f, results, new PerceivedCache());
                World.Tick();
                double ms = timer.Elapsed.TotalMilliseconds;

                Assert.That(World.IsStamping, "the stamp waits for the fill in flight");
                Assert.That(during.IsComplete || after.IsComplete, Is.False);
                Assert.That(results.Count, Is.Zero, "the first hear of the finished event waits for the stamp (its walk reads faces)");
                Assert.That(World.DeferredWalks, Is.GreaterThan(0));
                Assert.That(ms, Is.LessThan(500.0), "nothing waits for the held jobs (the gate holds for up to 5 s)");
            }
            finally
            {
                OpenTheGateNow();
            }

            var wait = Stopwatch.StartNew();
            while ((!during.IsComplete || !after.IsComplete || World.IsStamping) && wait.ElapsedMilliseconds < 8000)
            {
                World.Tick();
                Thread.Sleep(1);
            }

            World.Sample(ear, 0f, results, new PerceivedCache());
            Assert.That(Level(results, heardBefore), Is.EqualTo(open).Within(0.001f), "filled before the change");
            Assert.That(Level(results, during), Is.EqualTo(open).Within(0.001f), "in flight during the change: the old grid, whole");
            Assert.That(Level(results, after), Is.EqualTo(closed).Within(0.001f), "started after the change: the new grid");
        }


        // ---- spare pools sized at load, growth that cannot starve (design 6.7) ---------------------------------------------------------
        private (PerceptionMaterial material, GameObject wall) MovableWall(Vector3 position)
        {
            PerceptionMaterialData soundproof = Own(PerceptionMaterialData.Create(1f, "Soundproof"));
            Transform root = Own(new GameObject("Movable wall root")).transform;
            GameObject wall = Box(root, position, new Vector3(0.3f, 6f, 6f), soundproof, "Movable wall");
            PerceptionMaterial material = wall.GetComponent<PerceptionMaterial>();
            material.Dynamic = true;
            material.StationaryTime = 0f;
            material.Register();
            return (material, wall);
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
        public void SparePools_SizedFromTheSwingBoxesAtLoad_NeverGrowWhileEveryDoorMoves()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero, new HearingTestHouse.Options { CloseDoorway = true });
            PerceptionMaterial doorC = HingeDoor(house.Root, "Door C (closed)", new Vector3(6f, 1.05f, 2f), 0f, out Transform hingeC);
            PerceptionMaterial doorAB = HingeDoor(house.Root, "Door A-B (closed)", new Vector3(0f, 1.05f, -3.5f), 0f, out Transform hingeAB);
            foreach (PerceptionMaterial door in new[] { doorC, doorAB })
            {
                door.Dynamic = true;
                door.StationaryTime = 0f;
                door.Register();
            }

            BakeAndLoad(new[] { house.Volume }, 1f, 5, 0f);
            UnityEngine.Debug.Log($"[Pools] test house 1 m: spare {World.LoadSpareCells} bricks + {World.LoadSpareMasks} mask slots = {World.LoadSpareBytes / 1024} KB, " +
                                  $"load obstacles {World.LoadObstaclesMs:F1} ms");
            Assert.That(World.LoadSpareCells, Is.GreaterThanOrEqualTo(16));
            Assert.That(World.LoadSpareMasks, Is.GreaterThanOrEqualTo(32));
            Assert.That(World.PoolGrowths, Is.Zero, "measuring every door at load did not grow the pool");

            int stamps = World.StampsScheduled;
            foreach (float angle in new[] { 90f, 45f, 135f, -90f, 180f, 0f, 60f })
            {
                hingeC.localRotation = Quaternion.Euler(0f, angle, 0f);
                hingeAB.localRotation = Quaternion.Euler(0f, -angle, 0f);
                World.Tick();
            }

            Assert.That(World.StampsScheduled, Is.GreaterThan(stamps));
            Assert.That(World.PoolGrowths, Is.Zero, "the pools were sized for every pose the doors can reach");
        }

        [Test]
        public void SparePools_AirBricksAroundTheWall_AreAllInThePoolAtLoad()
        {
            // A wall in a big empty volume: its swing box is full of air bricks, far more than the default spare.
            (PerceptionMaterial material, GameObject wall) = MovableWall(new Vector3(10f, 3f, 3f));
            BakeAndLoad(new[] { new Bounds(Vector3.zero, new Vector3(48f, 40f, 48f)) }, 1f, 5, 0f);
            UnityEngine.Debug.Log($"[Pools] open hall: spare {World.LoadSpareCells} bricks + {World.LoadSpareMasks} mask slots = {World.LoadSpareBytes / 1024} KB");
            Assert.That(World.LoadSpareCells, Is.GreaterThan(16), "more than the default minimum");
            Assert.That(World.LoadSpareMasks, Is.GreaterThanOrEqualTo(32));
            Assert.That(World.PoolGrowths, Is.Zero);

            foreach (Vector3 position in new[] { new Vector3(18f, 3f, 3f), new Vector3(2f, 3f, 3f), new Vector3(10f, 3f, 11f), new Vector3(10f, 3f, -5f),
                                                  new Vector3(10f, 9f, 3f), new Vector3(14f, 3f, 8f) })
            {
                wall.transform.position = position;
                World.Tick();
            }

            Assert.That(World.PoolGrowths, Is.Zero, "every pose inside the swing box finds its bricks in the pool");
            Assert.That(World.StampsScheduled, Is.GreaterThan(1));
            Assert.That(material.Dynamic);
        }

        [Test]
        public void ObstacleRegisteredLate_WithAFillStartedEveryFrame_StillGetsStamped_ThroughTheDrain()
        {
            HearingWorld.SpareSlotsOverride = 0;
            try
            {
                (_, GameObject wall) = MovableWall(new Vector3(0f, 1000f, 0f));
                BakeAndLoad(new[] { new Bounds(Vector3.zero, Vector3.one * 48f) }, 1f, 5, 0f);
                World.Mode = HearingWorld.FillMode.Scheduled;
                Vector3 source = new(2.5f, 3.5f, 3.5f);
                int stamps = World.StampsScheduled;
                var noises = new List<NoiseEvent>();

                CloseTheGate(); // every fill stays in flight: without a drain the pool could never grow
                try
                {
                    wall.transform.position = new Vector3(3.15f, 3f, 3f);
                    for (int frame = 0; frame < 6; frame++)
                    {
                        noises.Add(World.Emit(source, SourceDb, 60f, 30f));
                        World.Tick();
                    }

                    Assert.That(World.WaitingForGrowth);
                    Assert.That(World.Draining, "the region waited 2 frames: fills are held back now");
                    Assert.That(World.DeferredFillCount, Is.GreaterThan(0));
                    int started = World.EmitterFillsStarted;
                    noises.Add(World.Emit(source, SourceDb, 60f, 30f));
                    World.Tick();
                    Assert.That(World.EmitterFillsStarted, Is.EqualTo(started), "no fill starts while the pool is about to grow");
                    Assert.That(World.PoolGrowths, Is.Zero);
                    Assert.That(World.StampsScheduled, Is.EqualTo(stamps));
                }
                finally
                {
                    OpenTheGateNow();
                }

                int frames = 0;
                Assert.That(TickUntil(() =>
                {
                    frames++;
                    return World.StampsScheduled > stamps;
                }), "the region was stamped once the fills in flight were done");
                UnityEngine.Debug.Log($"[Drain] stamped {frames} frames after the fills were released");
                Assert.That(frames, Is.LessThan(2000));
                Assert.That(World.PoolGrowths, Is.EqualTo(1));
                Assert.That(TickUntil(() => World.DeferredFillCount == 0 && !noises.Exists(n => !n.IsComplete)), "the held-back fills were dispatched");
                Assert.That(World.Draining, Is.False);
                Assert.That(World.ReadRuntimeCell(World.View.WorldToCell(source), 0), Is.EqualTo(HearingGridData.Blocking), "the wall is in the grid");

                // The noises that waited are heard like any other (their fills ran after the stamp: they see the wall).
                var results = new List<HeardNoise>();
                World.Sample(new Vector3(4.5f, 3.5f, 3.5f), 0f, results);
                Assert.That(results.Count, Is.EqualTo(noises.Count));
            }
            finally
            {
                HearingWorld.SpareSlotsOverride = -1;
            }
        }

        [Test]
        public void PoolGrowth_WaitsForAListenerFieldFillInFlight_ThenGrowsAndTheFieldIsRefilled()
        {
            HearingWorld.SpareSlotsOverride = 0;
            try
            {
                (_, GameObject wall) = MovableWall(new Vector3(0f, 1000f, 0f));
                BakeAndLoad(new[] { new Bounds(Vector3.zero, Vector3.one * 48f) }, 1f, 5, 0f);
                World.ListenerFieldRadius = 10f;
                World.ListenerFieldBudgetDb = 30f;
                NoiseListener listener = AddListener(new Vector3(8f, 2f, 3f), 0f);
                World.Mode = HearingWorld.FillMode.Scheduled;
                World.Tick();
                World.CompleteListenerFields();
                ListenerField field = World.ListenerFieldOf(listener);
                Assert.That(field.IsReady);
                int version = field.Slot.Version;
                int stamps = World.StampsScheduled;

                CloseTheGate();
                try
                {
                    listener.transform.position += Vector3.right; // one cell: refill, held by the gate
                    World.Tick();
                    Assert.That(field.Slot.HasPending);
                    wall.transform.position = new Vector3(3.15f, 3f, 3f);
                    World.Tick();
                    World.Tick();
                    Assert.That(World.WaitingForGrowth, "the region needs slots and a listener fill is in flight");
                    Assert.That(World.PoolGrowths, Is.Zero, "a running listener fill holds the arrays: no reallocation");
                    Assert.That(World.StampsScheduled, Is.EqualTo(stamps));
                }
                finally
                {
                    OpenTheGateNow();
                }

                Assert.That(TickUntil(() => World.StampsScheduled > stamps && !field.Slot.HasPending && !World.IsStamping));
                Assert.That(World.PoolGrowths, Is.EqualTo(1));
                Assert.That(TickUntil(() => field.Slot.Version >= version + 2 && !field.Slot.HasPending), "the field was refilled on the grown grid");
                Assert.That(field.IsReady);
            }
            finally
            {
                HearingWorld.SpareSlotsOverride = -1;
            }
        }

        // ---- region cap and pooled arrays --------------------------------------------------------------------------------------------
        [TestCase(false)]
        [TestCase(true)]
        public void RegionCap_BigAndCombinedRegions_StayWithinTheCap_AndTheGridStillEqualsABake(bool oneLongWall)
        {
            PerceptionMaterialData soundproof = Own(PerceptionMaterialData.Create(1f, "Soundproof"));
            Transform root = Own(new GameObject("Hall root")).transform;
            var volume = new Bounds(Vector3.zero, new Vector3(48f, 12f, 48f));
            var walls = new List<GameObject>();
            if (oneLongWall)
            {
                walls.Add(Box(root, new Vector3(-5f, 3f, 0f), new Vector3(0.3f, 6f, 40f), soundproof, "Long wall"));
            }
            else
            {
                walls.Add(Box(root, new Vector3(-5f, 3f, -6.1f), new Vector3(0.3f, 6f, 12f), soundproof, "Door 1")); // z -12.1..-0.1
                walls.Add(Box(root, new Vector3(-5f, 3f, 6.1f), new Vector3(0.3f, 6f, 12f), soundproof, "Door 2")); // z 0.1..12.1: touches door 1
            }

            Vector3 shift = new(3f, 0f, 0f);
            foreach (GameObject wall in walls)
                wall.transform.position += shift;
            HearingGridData staticBake = BakeStatic(new[] { volume }, 1f, 5); // both moved
            foreach (GameObject wall in walls)
            {
                wall.transform.position -= shift;
                PerceptionMaterial material = wall.GetComponent<PerceptionMaterial>();
                material.Dynamic = true;
                material.StationaryTime = 0f;
                material.Register();
            }

            BakeAndLoad(new[] { volume }, 1f, 5, 0f);
            Assert.That(World.PoolGrowths, Is.Zero);
            World.LargestRegionExtent = 0;
            int regions = World.RegionsProcessed;
            World.DynamicBudgetMs = 1000f;

            foreach (GameObject wall in walls)
                wall.transform.position += shift; // together
            for (int frame = 0; frame < 50 && (frame == 0 || World.QueuedObstacleRegions > 0); frame++)
                World.Tick();

            Assert.That(World.QueuedObstacleRegions, Is.Zero);
            Assert.That(World.LargestRegionExtent, Is.LessThanOrEqualTo(16), "no region is longer than 16 cells on any axis");
            Assert.That(World.RegionsProcessed - regions, Is.GreaterThanOrEqualTo(oneLongWall ? 3 : 2), "split / kept apart instead of one big region");
            AssertRuntimeEqualsBake(staticBake);
        }

        [Test]
        public void Regions_ReuseTheirPooledArrays_AfterWarmUp()
        {
            (_, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(0f);
            door.StationaryTime = 0f;
            for (int i = 0; i < 6; i++)
            {
                hinge.localRotation = Quaternion.Euler(0f, i % 2 == 0 ? 90f : 0f, 0f);
                World.Tick();
            }

            int allocations = World.StampArrayAllocations;
            int stamps = World.StampsScheduled;
            for (int i = 0; i < 20; i++)
            {
                hinge.localRotation = Quaternion.Euler(0f, i % 2 == 0 ? 90f : 0f, 0f);
                World.Tick();
            }

            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 20));
            Assert.That(World.StampArrayAllocations, Is.EqualTo(allocations), "the arrays of a stamp are pooled");
        }

        // ---- the voxels of a moving obstacle are built on a worker (box, sphere, capsule) -------------------------------------------------
        public enum ObstacleKind
        {
            Box,
            RotatedBox,
            Sphere,
            Capsule,
            ConvexMesh,
            ConcaveMesh,
        }

        private static bool OnWorker(ObstacleKind kind) => kind is not (ObstacleKind.ConvexMesh or ObstacleKind.ConcaveMesh);

        private PerceptionMaterial MakeObstacle(ObstacleKind kind, Transform parent, PerceptionMaterialData data, out Transform obstacle)
        {
            PrimitiveType primitive = kind switch
            {
                ObstacleKind.Box or ObstacleKind.RotatedBox => PrimitiveType.Cube,
                ObstacleKind.Capsule => PrimitiveType.Capsule,
                _ => PrimitiveType.Sphere,
            };
            GameObject go = GameObject.CreatePrimitive(primitive);
            go.name = "Obstacle " + kind;
            go.transform.SetParent(parent, false);
            if (kind is ObstacleKind.ConvexMesh or ObstacleKind.ConcaveMesh)
            {
                Mesh mesh = go.GetComponent<MeshFilter>().sharedMesh;
                Object.DestroyImmediate(go.GetComponent<Collider>());
                var collider = go.AddComponent<MeshCollider>();
                collider.sharedMesh = mesh;
                collider.convex = kind == ObstacleKind.ConvexMesh;
            }

            go.transform.localScale = kind switch
            {
                ObstacleKind.Box or ObstacleKind.RotatedBox => new Vector3(1.9f, 1.1f, 1.4f),
                ObstacleKind.Capsule => new Vector3(0.9f, 1.1f, 0.9f),
                _ => Vector3.one * 1.8f,
            };
            var material = go.AddComponent<PerceptionMaterial>();
            material.Data = data;
            material.StationaryTime = 0f;
            obstacle = go.transform;
            return material;
        }

        private static void PlaceObstacle(ObstacleKind kind, Transform obstacle, Vector3 shed, bool second)
        {
            Vector3 position = second ? new Vector3(1.1f, 1.5f, -0.7f) : new Vector3(-0.8f, 1.3f, 0.5f);
            obstacle.position = shed + position;
            obstacle.rotation = kind switch
            {
                ObstacleKind.Box => Quaternion.Euler(0f, second ? 90f : 0f, 0f),
                ObstacleKind.RotatedBox => Quaternion.Euler(second ? 15f : 0f, second ? 75f : 30f, 0f),
                ObstacleKind.Capsule => Quaternion.Euler(second ? 20f : 90f, second ? 35f : 10f, second ? 10f : 0f),
                _ => Quaternion.Euler(second ? 10f : 0f, second ? 40f : 0f, 0f),
            };
        }

        [Test]
        public void ObstacleOfEveryColliderKind_MeasuredAtRuntime_GivesTheBytesOfAStaticBake_InBothPoses(
            [Values] ObstacleKind kind, [Values(1f, 0.5f)] float cellSize, [Values(0.9f, 1f)] float suppression)
        {
            var shedOrigin = new Vector3(40f, 0f, 0f);
            (Bounds volume, _, _) = Shed(shedOrigin, 0f);
            PerceptionMaterialData data = Own(PerceptionMaterialData.Create(suppression, "Obstacle"));
            PerceptionMaterial material = MakeObstacle(kind, Own(new GameObject("Obstacle root")).transform, data, out Transform obstacle);

            PlaceObstacle(kind, obstacle, shedOrigin, false);
            HearingGridData staticA = BakeStatic(new[] { volume }, cellSize, 5);
            PlaceObstacle(kind, obstacle, shedOrigin, true);
            HearingGridData staticB = BakeStatic(new[] { volume }, cellSize, 5);

            PlaceObstacle(kind, obstacle, shedOrigin, false);
            material.Dynamic = true;
            material.Register();
            BakeAndLoad(new[] { volume }, cellSize, 5, 0f); // measured at load
            AssertStamped();
            AssertRuntimeEqualsBake(staticA);
            Assert.That(World.VoxelJobRegions > 0, Is.EqualTo(OnWorker(kind)), "box, sphere and capsule obstacles are voxelized by a worker");
            Assert.That(World.MainThreadRasterizedRegions > 0, Is.EqualTo(!OnWorker(kind)), "meshes are rasterized on the main thread");

            PlaceObstacle(kind, obstacle, shedOrigin, true);
            TickUntilSettled(material);
            World.CompleteObstacleUpdates();
            AssertRuntimeEqualsBake(staticB);
        }

        [Test]
        public void DoorMove_DoesNoMainThreadRasterization_AndAllocatesNothingInSteadyState()
        {
            (_, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(0f);
            door.StationaryTime = 0f;
            for (int i = 0; i < 8; i++)
            {
                hinge.localRotation = Quaternion.Euler(0f, i % 2 == 0 ? 90f : 0f, 0f);
                World.Tick();
            }

            int rasterized = World.MainThreadRasterizedRegions;
            int jobs = World.VoxelJobRegions;
            int stamps = World.StampsScheduled;
            int arrays = World.StampArrayAllocations;
            // The counter is process-wide (the editor's other threads land in it, a few KB at a time): a per-move allocation (24 B at least,
            // 30 x 24 B = 720 B) shows in every window, noise in some, so the quietest of ten short windows counts and must stay under 256 B.
            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                long windowBytes = 0;
                for (int i = 0; i < 30; i++)
                {
                    hinge.localRotation = Quaternion.Euler(0f, i % 2 == 0 ? 90f : 0f, 0f);
                    long before = gc.CurrentValue;
                    World.Tick();
                    windowBytes += gc.CurrentValue - before;
                }

                windows.Append(windowBytes).Append(' ');
                allocated = System.Math.Min(allocated, windowBytes);
            }

            Assert.That(World.StampsScheduled, Is.EqualTo(stamps + 300));
            Assert.That(World.VoxelJobRegions, Is.EqualTo(jobs + 300), "every move built its voxels on a worker");
            Assert.That(World.MainThreadRasterizedRegions, Is.EqualTo(rasterized), "no region was rasterized on the main thread");
            Assert.That(World.StampArrayAllocations, Is.EqualTo(arrays), "the voxel inputs are pooled with the rest of the stamp arrays");
            Assert.That(World.LastObstacleTiming.VoxelJob);
            Assert.That(allocated, Is.LessThan(256), $"no managed allocation per move in steady state (bytes per window of 30 moves: {windows})");
        }

        [Test]
        public void MeshDoor_StaysOnTheMainThreadPath_AndStillMatchesTheBake()
        {
            HearingTestHouse house = BuildHouse(Vector3.zero);
            PerceptionMaterial door = HingeDoor(house.Root, "Door C (closed)", new Vector3(6f, 1.05f, 2f), 0f, out Transform hinge);
            // The closed door's box collider becomes a convex mesh collider with the same shape.
            Mesh cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            Object.DestroyImmediate(door.GetComponent<Collider>());
            var mesh = door.gameObject.AddComponent<MeshCollider>();
            mesh.sharedMesh = cube;
            mesh.convex = true;
            door.StationaryTime = 0f;
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f);
            HearingGridData staticBake = BakeStatic(new[] { house.Volume }, 1f, 5);
            door.Dynamic = true;
            door.Register();
            BakeAndLoad(new[] { house.Volume }, 1f, 5, 0f);
            Assert.That(World.VoxelJobRegions, Is.Zero);
            Assert.That(World.MainThreadRasterizedRegions, Is.GreaterThan(0));
            AssertRuntimeEqualsBake(staticBake);
        }

        [Test]
        public void VoxelJobs_DoNotWaitForTheFillInFlight_TheStampDoes_AndTheCacheOnlyGrowsOnceTheyAreDone()
        {
            (HearingTestHouse house, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(90f);
            door.StationaryTime = 0f;
            Vector3 source = house.Points["C"] + Feet;
            World.Mode = HearingWorld.FillMode.Scheduled;
            World.Emit(source, SourceDb, 60f, 5f);
            World.CompleteAllFills();

            CloseTheGate();
            int cells = World.StaticVoxelCacheCells;
            World.Emit(source, SourceDb, 60f, 5f); // held back by the gate: the stamp waits for it
            hinge.localRotation = Quaternion.identity;
            var timer = Stopwatch.StartNew();
            World.Tick();
            Assert.That(World.VoxelJobRegions, Is.GreaterThan(0));
            Assert.That(World.IsStamping, "the stamp waits for the fill in flight");
            Assert.That(timer.ElapsedMilliseconds, Is.LessThan(500), "the main thread does not wait for the held jobs");

            // Another obstacle shows up far from the cached area while the stamp is held: its pre-warm and any cache growth wait for
            // the voxel jobs reading the cache (never block), nothing is lost.
            PerceptionMaterialData soundproof = Own(PerceptionMaterialData.Create(1f, "Soundproof"));
            Transform root = Own(new GameObject("Late obstacle root")).transform;
            GameObject wall = Box(root, house.Points["A"] + new Vector3(0f, 1.5f, 0f), new Vector3(0.3f, 3f, 3f), soundproof, "Late wall");
            var late = wall.GetComponent<PerceptionMaterial>();
            late.Dynamic = true;
            late.StationaryTime = 0f;
            late.Register();
            for (int i = 0; i < 5; i++)
            {
                timer.Restart();
                World.Tick();
                Assert.That(timer.ElapsedMilliseconds, Is.LessThan(500), "no tick waits");
            }

            OpenTheGateNow();
            Assert.That(TickUntil(() => !World.IsStamping && World.PrewarmSlicesPending == 0 && World.QueuedObstacleRegions == 0), "everything settled");
            Assert.That(World.StaticVoxelCacheCells, Is.GreaterThan(cells), "the late obstacle's surroundings were cached");
            Assert.That(World.StampsScheduled, Is.GreaterThan(1), "the late wall was stamped");
        }

        [Test]
        public void VoxelJobChain_WithAFillAndASamplingBatchInFlight_StampsAfterBoth_AndNothingBlocks()
        {
            (HearingTestHouse house, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(90f);
            door.StationaryTime = 0f;
            for (int i = 0; i < 4; i++)
            {
                NoiseListener listener = AddListener(house.Points["B"] + Vector3.right * (i * 0.4f), 20f);
                HearingPresets.Attentive.Apply(listener);
            }

            World.Mode = HearingWorld.FillMode.Scheduled;
            World.BatchedSampling = BatchedSamplingMode.On;
            Vector3 source = house.Points["C"] + Feet;
            World.Emit(source, SourceDb, 60f, 5f);
            World.CompleteAllFills();

            CloseTheGate();
            World.BatchDependency = World.FillDependency; // the batch is held by the same gate
            NoiseEvent held = World.Emit(source, SourceDb, 60f, 5f);
            var timer = Stopwatch.StartNew();
            World.Tick(); // schedules the batch behind the gate
            Assert.That(World.BatchRunning || World.BatchPending, "a sampling batch is in flight");
            int jobs = World.VoxelJobRegions;
            hinge.localRotation = Quaternion.identity;
            World.Tick(); // voxel job, face bake, then the stamp behind the fill and the batch
            Assert.That(World.VoxelJobRegions, Is.EqualTo(jobs + 1));
            Assert.That(World.IsStamping, "the stamp waits for the fill and the batch in flight");
            Assert.That(held.IsComplete, Is.False);
            Assert.That(timer.ElapsedMilliseconds, Is.LessThan(500), "nothing waits for the held jobs");

            OpenTheGateNow();
            Assert.That(TickUntil(() =>
            {
                World.CollectBatchedSamples();
                return !World.IsStamping && held.IsComplete;
            }), "stamp and fill finished once the gate opened");

            // The chain wrote what a main-thread measurement gives: a later fill sees the closed door.
            World.Mode = HearingWorld.FillMode.Immediate;
            World.ClearEvents();
            float closed = LevelAt(source, house.Points["B"] + Ear);
            hinge.localRotation = Quaternion.Euler(0f, 90f, 0f);
            World.Tick();
            Assert.That(closed, Is.LessThan(LevelAt(source, house.Points["B"] + Ear) - 5f));
        }

        // ---- obstacles overlaid in another pose ---------------------------------------------------------------------------------------
        [Test]
        public void ObstacleOverlaidInAnotherPose_IsMeasuredAgain_EvenWhenItReturnsToItsMeasuredPose()
        {
            PerceptionMaterialData soundproof = Own(PerceptionMaterialData.Create(1f, "Soundproof"));
            Transform root = Own(new GameObject("Obstacles root")).transform;
            var volume = new Bounds(Vector3.zero, Vector3.one * 48f);
            GameObject b = Box(root, new Vector3(10f, 3f, 3f), new Vector3(0.3f, 6f, 6f), soundproof, "B");
            GameObject a = Box(root, new Vector3(3f, 3f, 3f), new Vector3(1f, 1f, 1f), soundproof, "A");

            a.transform.position = new Vector3(6f, 3f, 3f);
            HearingGridData staticBake = BakeStatic(new[] { volume }, 1f, 5); // A at its final place, B where it was measured
            a.transform.position = new Vector3(3f, 3f, 3f);
            PerceptionMaterial materialA = a.GetComponent<PerceptionMaterial>();
            PerceptionMaterial materialB = b.GetComponent<PerceptionMaterial>();
            foreach (PerceptionMaterial material in new[] { materialA, materialB })
            {
                material.Dynamic = true;
                material.Register();
            }

            materialA.StationaryTime = 0f;
            materialB.StationaryTime = 1f;
            BakeAndLoad(new[] { volume }, 1f, 5, 0f);
            World.DynamicBudgetMs = 1000f; // A's old and new region both run in the same frame
            int stamps = World.StampsScheduled;

            b.transform.position = new Vector3(5f, 3f, 3f); // mid-swing, nowhere near its measured pose
            a.transform.position = new Vector3(6f, 3f, 3f);
            World.Tick(); // A is measured; its region overlays B where B stands now
            Assert.That(World.StampsScheduled, Is.GreaterThan(stamps));
            Assert.That(World.DirtyObstacles, Is.EqualTo(1), "B was overlaid in a pose it was not measured in");

            b.transform.position = new Vector3(10f, 3f, 3f); // back at exactly its measured pose
            TickUntilSettled(materialB);
            Assert.That(World.DirtyObstacles, Is.Zero, "measured again");
            AssertRuntimeEqualsBake(staticBake);
        }

        // ---- hits while a stamp runs ----------------------------------------------------------------------------------------------------
        [Test]
        public void SampleWithoutAPerceivedCache_WhileAStampRuns_ReportsTheHitFromTheFieldPosition()
        {
            (HearingTestHouse house, PerceptionMaterial door, Transform hinge) = HouseWithDynamicDoor(90f);
            door.StationaryTime = 0f;
            Vector3 source = house.Points["C"] + Feet;
            Vector3 ear = house.Points["B"] + Ear;
            World.Mode = HearingWorld.FillMode.Scheduled;
            NoiseEvent finished = World.Emit(source, SourceDb, 60f, 5f);
            World.CompleteAllFills();

            CloseTheGate();
            var results = new List<HeardNoise>();
            try
            {
                World.Emit(source, SourceDb, 60f, 5f); // held back: the stamp waits for it
                hinge.localRotation = Quaternion.identity;
                World.Tick();
                Assert.That(World.IsStamping);
                int deferred = World.DeferredWalks;
                World.Sample(ear, 0f, results); // no cache to wait with
                Assert.That(World.DeferredWalks, Is.GreaterThan(deferred), "the walk was deferred");
                Assert.That(results.Count, Is.EqualTo(1), "the hit is reported, not dropped");
                Assert.That(results[0].EventId, Is.EqualTo(finished.Id));
                Assert.That(results[0].PerceivedPosition, Is.EqualTo(finished.FieldPosition));
                Assert.That(results[0].SourceInPlainLine, Is.False);
            }
            finally
            {
                OpenTheGateNow();
            }
        }

        // ---- settings ------------------------------------------------------------------------------------------------------------------
        [Test]
        public void OnValidate_BumpsTheListenerFieldSettingsOnlyWhenOneChanged()
        {
            (_, _, _) = HouseWithDynamicDoor(0f);
            var onValidate = typeof(HearingWorld).GetMethod("OnValidate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.That(onValidate, Is.Not.Null);

            onValidate.Invoke(World, null);
            int version = World.ListenerFieldSettingsVersion;
            onValidate.Invoke(World, null);
            onValidate.Invoke(World, null);
            Assert.That(World.ListenerFieldSettingsVersion, Is.EqualTo(version), "nothing changed: no refill of every listener field");

            var serialized = new SerializedObject(World);
            serialized.FindProperty("_listenerFieldBudgetDb").floatValue = 55f; // the inspector writes the field directly
            serialized.ApplyModifiedPropertiesWithoutUndo();
            onValidate.Invoke(World, null);
            Assert.That(World.ListenerFieldSettingsVersion, Is.EqualTo(version + 1));
            Assert.That(World.ListenerFieldBudgetDb, Is.EqualTo(55f));
            onValidate.Invoke(World, null);
            Assert.That(World.ListenerFieldSettingsVersion, Is.EqualTo(version + 1));

            World.ListenerFieldRadius = 33f; // the setters count too, once
            Assert.That(World.ListenerFieldSettingsVersion, Is.EqualTo(version + 2));
            onValidate.Invoke(World, null);
            World.ListenerFieldRadius = 33f;
            Assert.That(World.ListenerFieldSettingsVersion, Is.EqualTo(version + 2));
        }

        private static float Level(List<HeardNoise> results, NoiseEvent noise)
        {
            foreach (HeardNoise heard in results)
            {
                if (heard.EventId == noise.Id)
                    return heard.LevelDb;
            }

            Assert.Fail($"event {noise.Id} not heard");
            return 0f;
        }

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
    }
}
