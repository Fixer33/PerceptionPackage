using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Outside every volume sound travels in a straight line; the grid hands over at the volumes' boundary cells (threshold 20 dB).
    /// Volumes are tight to the buildings' outer faces; the test house's "Outside" point is 3 m from the north wall, in the open air.
    /// </summary>
    [TestFixture(0.5f, 5)]
    [TestFixture(1f, 5)]
    public sealed class OutdoorHandoverTests : HearingTestBase
    {
        private const float Threshold = 20f;
        private readonly float _cellSize;
        private readonly int _subdivisions;

        public OutdoorHandoverTests(float cellSize, int subdivisions)
        {
            _cellSize = cellSize;
            _subdivisions = subdivisions;
        }

        [Test]
        public void StreetFootstep_HeardOutsideInStraightLine_NotInside()
        {
            var house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            Vector3 street = house.Points["Outside"];

            NoiseEvent noise = World.Emit(street + Feet, 55f, 40f, 1f);
            Assert.That(noise, Is.Not.Null);
            Assert.That(noise.OutdoorSource, "the street point should be outside the volume");
            // Only the air gap under the test house's floating ground slab lets a little in (real scenes have ground there).
            Assert.That(noise.CellsSettled, Is.LessThan(300), "a footstep cannot get through concrete: the grid is barely touched");

            Assert.That(Sample(street + new Vector3(6f, 0f, 0f) + Ear, out HeardNoise heard), "not heard 6 m down the street");
            Assert.That(heard.LevelDb, Is.EqualTo(heard.StraightLineDb).Within(0.01f));
            Assert.That(heard.SourceInPlainLine);
            Assert.That(Sample(house.Points["A"] + Ear, out _), Is.False, "heard through the concrete wall");
        }

        [Test]
        public void StreetGunshot_HeardInside_ThroughTheWall()
        {
            var house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);

            World.Emit(house.Points["Outside"] + Feet, 120f, 60f, 1f);
            Assert.That(Sample(house.Points["B"] + Ear, out HeardNoise heard), "a gunshot in the street should be heard in room B");
            Assert.That(heard.MaterialLoss, Is.GreaterThan(55f), "it has to cross the outer wall");
            Assert.That(heard.SourceInPlainLine, Is.False);
        }

        [Test]
        public void IndoorGunshot_HeardOutside_FromTheWall()
        {
            var house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { house.Volume }, _cellSize, _subdivisions, Threshold);
            Vector3 street = house.Points["Outside"];

            NoiseEvent noise = World.Emit(house.Points["B"] + Feet, 120f, 60f, 1f);
            Assert.That(noise.OutdoorSource, Is.False);
            Assert.That(Sample(street + Ear, out HeardNoise heard), "an indoor gunshot should be heard in the street");
            Assert.That(heard.MaterialLoss, Is.GreaterThan(55f), "it has to cross the outer wall");
            Assert.That(heard.SourceInPlainLine, Is.False);
            // Heard from the house side: the exit is on the north wall, between the street point and the house.
            Assert.That(heard.PerceivedPosition.z, Is.InRange(HearingTestHouseDepthHalf - _cellSize - 0.1f, HearingTestHouseDepthHalf + 0.1f), $"perceived {heard.PerceivedPosition}");
        }

        [Test]
        public void TwoBuildings_DoorToDoor_HeardThroughTheOpenAir()
        {
            // Two concrete huts 10 m apart, doorways facing each other, each in its own tight volume. Every wall costs 67 dB, so the only
            // way is out of one doorway, across the open air and in through the other.
            var a = BuildHut(new Vector3(0f, 0f, 0f), doorOnPlusX: true);
            var b = BuildHut(new Vector3(12f, 0f, 0f), doorOnPlusX: false);
            BakeAndLoad(new[] { a, b }, _cellSize, _subdivisions, Threshold);

            World.Emit(new Vector3(0f, 0f, 0f) + Feet, 70f, 60f, 1f);
            Assert.That(Sample(new Vector3(12f, 0f, 0.5f) + Ear, out HeardNoise heard), "not heard in the other hut");
            Assert.That(heard.MaterialLoss, Is.LessThan(10f), "the doorways are open");
            Assert.That(heard.PathLength, Is.InRange(11f, 18f));
            Vector3 doorB = new(12f - HutHalf, 1f, 0f);
            Assert.That(Vector3.Distance(heard.PerceivedPosition, doorB), Is.LessThan(2.5f), $"perceived {heard.PerceivedPosition}, door {doorB}");
        }

        [Test]
        public void Hut_HeardInFrontOfTheDoor_NotBehindTheBackWall()
        {
            var hut = BuildHut(Vector3.zero, doorOnPlusX: true);
            BakeAndLoad(new[] { hut }, _cellSize, _subdivisions, Threshold);

            World.Emit(new Vector3(0f, 0f, 0f) + Feet, 70f, 60f, 1f);
            Assert.That(Sample(new Vector3(HutHalf + 4f, 0f, 0f) + Ear, out HeardNoise front), "not heard in front of the door");
            Assert.That(front.MaterialLoss, Is.LessThan(5f));
            Assert.That(front.PerceivedPosition.x, Is.InRange(HutHalf - _cellSize - 0.1f, HutHalf + 0.1f), $"perceived {front.PerceivedPosition}");
            Assert.That(Sample(new Vector3(-HutHalf - 3f, 0f, 0f) + Ear, out _), Is.False, "heard behind the back wall");
        }

        private const float HearingTestHouseDepthHalf = Fixer33.Perception.Editor.HearingTestHouse.Depth * 0.5f;
        private const float HutHalf = 2.5f;

        private bool Sample(Vector3 ear, out HeardNoise heard)
        {
            var results = new List<HeardNoise>();
            World.Sample(ear, Threshold, results);
            heard = results.Count > 0 ? results[0] : default;
            return results.Count > 0;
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
            float solidX = -doorX;
            Box(new Vector3(solidX, h * 0.5f, 0f), new Vector3(t, h, size));

            // Door wall: two side pieces and a lintel around a 1.2 x 2.2 m opening at z = 0.
            const float door = 1.2f;
            const float doorHeight = 2.2f;
            float side = (size - door) * 0.5f;
            Box(new Vector3(doorX, h * 0.5f, door * 0.5f + side * 0.5f), new Vector3(t, h, side));
            Box(new Vector3(doorX, h * 0.5f, -door * 0.5f - side * 0.5f), new Vector3(t, h, side));
            Box(new Vector3(doorX, (doorHeight + h) * 0.5f, 0f), new Vector3(t, h - doorHeight, door));

            // Tight to the outer faces (see HearingTestHouse).
            return new Bounds(center + new Vector3(0f, h * 0.5f, 0f), new Vector3(size, h + 2f * t, size));
        }
    }
}
