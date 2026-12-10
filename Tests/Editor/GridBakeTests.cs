using Fixer33.Perception.Hearing;
using NUnit.Framework;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>The two-resolution bake: geometry voxels measured into sound-cell faces.</summary>
    public sealed class GridBakeTests : HearingTestBase
    {
        // Suppression 0.9 at the default reference (25 dB/m) = 225 dB per metre.
        private const float Suppression = 0.9f;
        private const float DbPerMetre = 225f;
        private static readonly Bounds Volume = new(new Vector3(4f, 4f, 4f), new Vector3(8f, 8f, 8f));

        private GameObject Box(Vector3 min, Vector3 max, float suppression = Suppression)
        {
            GameObject go = Own(GameObject.CreatePrimitive(PrimitiveType.Cube));
            go.transform.position = (min + max) * 0.5f;
            go.transform.localScale = max - min;
            var material = go.AddComponent<PerceptionMaterial>();
            material.Data = Own(PerceptionMaterialData.Create(suppression));
            return go;
        }

        private HearingGridData Bake(float cellSize, int subdivisions)
        {
            Grid = Own(ScriptableObject.CreateInstance<HearingGridData>());
            Grid.CellSize = cellSize;
            Grid.GeometrySubdivisions = subdivisions;
            HearingGridBaker.Bake(Grid, new[] { Volume });
            Assert.That(Grid.IsBaked);
            return Grid;
        }

        /// <summary>Total loss of the +X faces along a row of cells through the point (y, z), inside the volume.</summary>
        private static float RowLossDb(HearingGridData grid, float y, float z)
        {
            Vector3Int start = grid.WorldToCell(new Vector3(0.01f, y, z));
            float total = 0f;
            for (int x = 0; x < grid.CellDims.x - 1; x++)
            {
                var cell = new Vector3Int(x, start.y, start.z);
                if (grid.IsOutsideCell(cell) || grid.IsOutsideCell(cell + Vector3Int.right))
                    continue;
                byte face = grid.ReadCell(cell, 0);
                if (face == HearingGridData.Blocking)
                    return float.PositiveInfinity;
                total += face * grid.DbPerUnit;
            }

            return total;
        }

        [TestCase(1f, 5)]
        [TestCase(1f, 10)]
        [TestCase(0.5f, 5)]
        [TestCase(0.5f, 2)]
        public void Wall_LossMatchesThickness_AtAnyResolution(float cellSize, int subdivisions)
        {
            Box(new Vector3(2.1f, 0f, 0f), new Vector3(2.4f, 8f, 8f));
            HearingGridData grid = Bake(cellSize, subdivisions);
            Assert.That(RowLossDb(grid, 3.5f, 3.5f), Is.EqualTo(DbPerMetre * 0.3f).Within(3f));
        }

        [TestCase(1f, 5)]
        [TestCase(1f, 10)]
        public void VentHole_SmallerThanCell_GivesPartlyOpenFace(float cellSize, int subdivisions)
        {
            // 0.3 m wall with a 0.6 x 0.6 m hole inside cell (y 3..4, z 3..4): 36% of the face is open = about 4.4 dB.
            Box(new Vector3(2.1f, 0f, 0f), new Vector3(2.4f, 3.2f, 8f));
            Box(new Vector3(2.1f, 3.8f, 0f), new Vector3(2.4f, 8f, 8f));
            Box(new Vector3(2.1f, 3.2f, 0f), new Vector3(2.4f, 3.8f, 3.2f));
            Box(new Vector3(2.1f, 3.2f, 3.8f), new Vector3(2.4f, 3.8f, 8f));
            HearingGridData grid = Bake(cellSize, subdivisions);

            Assert.That(RowLossDb(grid, 3.5f, 3.5f), Is.EqualTo(-10f * Mathf.Log10(0.36f)).Within(1f), "through the vent");
            Assert.That(RowLossDb(grid, 1.5f, 1.5f), Is.GreaterThan(60f), "solid wall next to it");
        }

        [Test]
        public void SoundproofMaterial_BlocksTheFace()
        {
            Box(new Vector3(2.1f, 0f, 0f), new Vector3(2.15f, 8f, 8f), 1f);
            HearingGridData grid = Bake(1f, 5);
            Assert.That(RowLossDb(grid, 3.5f, 3.5f), Is.EqualTo(float.PositiveInfinity));
        }

        [Test]
        public void ThinDoor_ThinnerThanAVoxel_StillMuffles()
        {
            // 5 cm door on 20 cm voxels: 225 dB/m x 0.05 m = 11 dB.
            Box(new Vector3(2.1f, 0f, 0f), new Vector3(2.15f, 8f, 8f));
            HearingGridData grid = Bake(1f, 5);
            Assert.That(RowLossDb(grid, 3.5f, 3.5f), Is.EqualTo(DbPerMetre * 0.05f).Within(1.5f));
        }

        [Test]
        public void EmptyVolume_HasNoLoss()
        {
            HearingGridData grid = Bake(1f, 5);
            Assert.That(RowLossDb(grid, 3.5f, 3.5f), Is.Zero);
            Assert.That(grid.BoundaryCells.Length, Is.GreaterThan(0));
            foreach (byte loss in grid.BoundaryLoss)
                Assert.That(loss == 0 || loss == HearingGridData.Blocking, $"an empty volume has no walls at its edge (got {loss})");
        }

        [Test]
        public void TightVolume_BoundaryKeepsTheWallLoss()
        {
            // The wall is the volume's -X edge: its loss is kept for the hand-over to the open air.
            Box(new Vector3(0f, 0f, 0f), new Vector3(0.3f, 8f, 8f));
            HearingGridData grid = Bake(1f, 5);
            Vector3Int cell = grid.WorldToCell(new Vector3(0.5f, 3.5f, 3.5f));
            int linear = cell.x + cell.y * grid.CellDims.x + cell.z * grid.CellDims.x * grid.CellDims.y;
            int index = System.Array.IndexOf(grid.BoundaryCells, linear);
            Assert.That(index, Is.GreaterThanOrEqualTo(0), "the edge cell is a boundary cell");
            Assert.That(grid.BoundaryLoss[index * 6] * grid.DbPerUnit, Is.EqualTo(DbPerMetre * 0.3f).Within(3f), "-X face to the outside");
        }

        [Test]
        public void NonConvexMeshWall_IsBakedFromItsSurface()
        {
            GameObject wall = Box(new Vector3(2.1f, 0f, 0f), new Vector3(2.4f, 8f, 8f));
            Object.DestroyImmediate(wall.GetComponent<BoxCollider>());
            var mesh = wall.AddComponent<MeshCollider>();
            mesh.sharedMesh = wall.GetComponent<MeshFilter>().sharedMesh;
            mesh.convex = false;

            HearingGridData grid = Bake(1f, 5);
            Assert.That(RowLossDb(grid, 3.5f, 3.5f), Is.GreaterThan(40f));
        }

        [Test]
        public void RotatedWall_IsBaked()
        {
            GameObject wall = Box(new Vector3(3.85f, 0f, -1f), new Vector3(4.15f, 8f, 9f));
            wall.transform.rotation = Quaternion.Euler(0f, 30f, 0f);
            HearingGridData grid = Bake(1f, 5);
            Assert.That(RowLossDb(grid, 3.5f, 4f), Is.GreaterThan(40f));
        }
    }
}
