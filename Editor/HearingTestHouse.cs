using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Builds a two-storey test house from box colliders (used by the test scene menu and by the tests).
    /// Ground floor: room A (west) and room B (east) joined by an open doorway; closet C off room B behind a closed door.
    /// Upper floor: room D above A, reachable only through a floor vent from A; room E above B, reachable by the stair hole.
    /// The wall between D and E is solid.
    /// </summary>
    internal sealed class HearingTestHouse
    {
        public const float Width = 20f;      // x: -10..10
        public const float Depth = 12f;      // z: -6..6
        public const float StoreyHeight = 3.2f;
        public const float SlabThickness = 0.3f;
        public const float OuterWall = 0.3f;
        public const float InnerWall = 0.15f;

        public readonly Dictionary<string, Vector3> Points = new();
        public Transform Root { get; private set; }
        public Bounds Volume { get; private set; }

        public PerceptionMaterialData Concrete;
        public PerceptionMaterialData Drywall;
        public PerceptionMaterialData Door;

        /// <summary>The upper floor between the storeys (the ground slab, roof, outer walls and stairs use <see cref="Concrete"/>).</summary>
        public PerceptionMaterialData Slab;

        /// <summary>Thickness of the closed door of closet C, m (the default fixture keeps 0.05).</summary>
        public float DoorThickness = 0.05f;

        /// <summary>No vent in the upper floor: room D above A is closed to the stairs side too (only the slab separates them).</summary>
        public bool VentCapped;

        /// <summary>A closed door (of <see cref="DoorThickness"/>) in the doorway between rooms A and B.</summary>
        public bool DoorwayClosed;

        /// <summary>What <see cref="Build(Vector3, Options, Transform)"/> builds the house from; null materials fall back to the default fixture's.</summary>
        public sealed class Options
        {
            public PerceptionMaterialData Concrete;
            public PerceptionMaterialData Drywall;
            public PerceptionMaterialData Door;

            /// <summary>The floor between the storeys; null = <see cref="Concrete"/> as in the default fixture.</summary>
            public PerceptionMaterialData Slab;

            public float DoorThickness = 0.05f;
            public bool CapVent;

            /// <summary>Close the doorway between A and B with a door like the one of closet C (two doors in a row from A to C).</summary>
            public bool CloseDoorway;
        }

        public static HearingTestHouse Build(Vector3 origin, Transform parent = null, PerceptionMaterialData concrete = null,
            PerceptionMaterialData drywall = null, PerceptionMaterialData door = null) =>
            Build(origin, new Options { Concrete = concrete, Drywall = drywall, Door = door }, parent);

        public static HearingTestHouse Build(Vector3 origin, Options options, Transform parent = null)
        {
            options ??= new Options();
            PerceptionMaterialData concrete = options.Concrete != null ? options.Concrete : PerceptionMaterialData.Create(0.9f, "Concrete");
            var house = new HearingTestHouse
            {
                Concrete = concrete,
                Drywall = options.Drywall != null ? options.Drywall : PerceptionMaterialData.Create(0.85f, "Drywall"),
                Door = options.Door != null ? options.Door : PerceptionMaterialData.Create(0.9f, "Door"),
                Slab = options.Slab != null ? options.Slab : concrete,
                DoorThickness = options.DoorThickness,
                VentCapped = options.CapVent,
                DoorwayClosed = options.CloseDoorway,
            };
            house.BuildAt(origin, parent);
            return house;
        }

        private void BuildAt(Vector3 o, Transform parent)
        {
            Root = new GameObject("Test House").transform;
            Root.SetParent(parent, false);
            Root.position = o;

            float h1 = StoreyHeight;           // upper floor top
            float roof = StoreyHeight * 2f;    // roof bottom
            float hx = Width * 0.5f;
            float hz = Depth * 0.5f;

            // Ground slab and roof.
            Box("Ground", new Vector3(0, -SlabThickness * 0.5f, 0), new Vector3(Width, SlabThickness, Depth), Concrete);
            Box("Roof", new Vector3(0, roof + SlabThickness * 0.5f, 0), new Vector3(Width, SlabThickness, Depth), Concrete);

            // Upper floor slab with a stair hole (x 6..8, z -5..-1) and a vent (x -8.6..-8, z -4.6..-4).
            float slabY = h1 - SlabThickness * 0.5f;
            var holes = new List<Rect> { new(6f, -5f, 2f, 4f) }; // stairs
            if (!VentCapped)
                holes.Add(new Rect(-8.6f, -4.6f, 0.6f, 0.6f)); // vent
            SlabWithHoles("Upper Floor", slabY, holes);

            // Outer walls.
            Box("Wall North", new Vector3(0, roof * 0.5f, hz - OuterWall * 0.5f), new Vector3(Width, roof, OuterWall), Concrete);
            Box("Wall South", new Vector3(0, roof * 0.5f, -hz + OuterWall * 0.5f), new Vector3(Width, roof, OuterWall), Concrete);
            Box("Wall West", new Vector3(-hx + OuterWall * 0.5f, roof * 0.5f, 0), new Vector3(OuterWall, roof, Depth), Concrete);
            Box("Wall East", new Vector3(hx - OuterWall * 0.5f, roof * 0.5f, 0), new Vector3(OuterWall, roof, Depth), Concrete);

            // Ground floor: wall x = 0 between A and B with an open doorway at z -3.5..-2.5 (door height 2.1).
            float groundH = h1 - SlabThickness;
            WallAlongZ("Wall A-B", 0f, 0f, groundH, -hz, hz, new Vector2(-3.5f, -2.5f), 2.1f, Drywall);

            if (DoorwayClosed)
                Box("Door A-B (closed)", new Vector3(0f, 1.05f, -3f), new Vector3(DoorThickness, 2.1f, 1f), Door);

            // Closet C: wall z = 2 from x 4 to 10 with a closed door at x 6..7.
            WallAlongX("Wall B-C", 2f, 0f, groundH, 4f, hx, new Vector2(6f, 7f), 2.1f, Drywall);
            WallAlongZ("Wall B-C side", 4f, 0f, groundH, 2f, hz, null, 0f, Drywall);
            Box("Door C (closed)", new Vector3(6.5f, 1.05f, 2f), new Vector3(1f, 2.1f, DoorThickness), Door);

            // Upper floor: solid wall x = 0 between D and E.
            WallAlongZ("Wall D-E", 0f, h1, roof - h1, -hz, hz, null, 0f, Drywall);

            // Stairs: a ramp under the stair hole, low end on the ground at z -1, high end at the upper floor at z -5.
            var ramp = Box("Stairs", Vector3.zero, new Vector3(2f, 0.2f, Mathf.Sqrt(16f + h1 * h1)), Concrete);
            ramp.transform.localPosition = new Vector3(7f, h1 * 0.5f - 0.1f, -3f);
            ramp.transform.localRotation = Quaternion.Euler(Mathf.Atan2(h1, 4f) * Mathf.Rad2Deg, 0f, 0f);

            Points["A"] = o + new Vector3(-5f, 0f, 0f);
            Points["A far"] = o + new Vector3(-8f, 0f, 3f);
            Points["B"] = o + new Vector3(4f, 0f, -2f);
            Points["Doorway A-B"] = o + new Vector3(0f, 1f, -3f);
            Points["C"] = o + new Vector3(7f, 0f, 4f);
            Points["D"] = o + new Vector3(-5f, h1, 0f);
            Points["E"] = o + new Vector3(4f, h1, 2f);
            Points["Vent"] = o + new Vector3(-8.3f, h1, -4.3f);
            Points["Stair top"] = o + new Vector3(7f, h1, -5f);
            Points["Outside"] = o + new Vector3(0f, 0f, hz + 3f);

            // Tight volume: the outer faces of the walls, ground slab and roof. Outside it, sound travels in a straight line; the walls'
            // loss is paid where it leaves or enters the volume.
            float bottom = -SlabThickness;
            float top = roof + SlabThickness;
            Volume = new Bounds(o + new Vector3(0f, (bottom + top) * 0.5f, 0f), new Vector3(Width, top - bottom, Depth));
        }

        private GameObject Box(string name, Vector3 localCenter, Vector3 size, PerceptionMaterialData material)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(Root, false);
            go.transform.localPosition = localCenter;
            go.transform.localScale = size;
            go.AddComponent<PerceptionMaterial>().Data = material;
            return go;
        }

        private void SlabWithHoles(string name, float centerY, List<Rect> holes)
        {
            // Split the slab into strips along x at every hole edge, then cut each strip along z.
            var xs = new List<float> { -Width * 0.5f, Width * 0.5f };
            foreach (Rect hole in holes)
            {
                xs.Add(hole.xMin);
                xs.Add(hole.xMax);
            }

            xs.Sort();
            for (int i = 0; i < xs.Count - 1; i++)
            {
                float x0 = xs[i];
                float x1 = xs[i + 1];
                if (x1 - x0 < 0.001f)
                    continue;

                float mid = (x0 + x1) * 0.5f;
                var zs = new List<float> { -Depth * 0.5f, Depth * 0.5f };
                foreach (Rect hole in holes)
                {
                    if (mid > hole.xMin && mid < hole.xMax)
                    {
                        zs.Add(hole.yMin);
                        zs.Add(hole.yMax);
                    }
                }

                zs.Sort();
                for (int j = 0; j < zs.Count - 1; j++)
                {
                    float z0 = zs[j];
                    float z1 = zs[j + 1];
                    float zMid = (z0 + z1) * 0.5f;
                    bool isHole = false;
                    foreach (Rect hole in holes)
                        isHole |= mid > hole.xMin && mid < hole.xMax && zMid > hole.yMin && zMid < hole.yMax;
                    if (isHole || z1 - z0 < 0.001f)
                        continue;

                    Box($"{name} {i}-{j}", new Vector3(mid, centerY, zMid), new Vector3(x1 - x0, SlabThickness, z1 - z0), Slab);
                }
            }
        }

        /// <summary>A wall in the plane x = <paramref name="x"/> from z0 to z1, with an optional door gap (z range) of a given height.</summary>
        private void WallAlongZ(string name, float x, float y0, float height, float z0, float z1, Vector2? gap, float gapHeight, PerceptionMaterialData material)
        {
            if (gap == null)
            {
                Box(name, new Vector3(x, y0 + height * 0.5f, (z0 + z1) * 0.5f), new Vector3(InnerWall, height, z1 - z0), material);
                return;
            }

            Vector2 g = gap.Value;
            Box(name + " 1", new Vector3(x, y0 + height * 0.5f, (z0 + g.x) * 0.5f), new Vector3(InnerWall, height, g.x - z0), material);
            Box(name + " 2", new Vector3(x, y0 + height * 0.5f, (g.y + z1) * 0.5f), new Vector3(InnerWall, height, z1 - g.y), material);
            float lintel = height - gapHeight;
            Box(name + " lintel", new Vector3(x, y0 + gapHeight + lintel * 0.5f, (g.x + g.y) * 0.5f), new Vector3(InnerWall, lintel, g.y - g.x), material);
        }

        /// <summary>A wall in the plane z = <paramref name="z"/> from x0 to x1, with an optional door gap (x range).</summary>
        private void WallAlongX(string name, float z, float y0, float height, float x0, float x1, Vector2? gap, float gapHeight, PerceptionMaterialData material)
        {
            if (gap == null)
            {
                Box(name, new Vector3((x0 + x1) * 0.5f, y0 + height * 0.5f, z), new Vector3(x1 - x0, height, InnerWall), material);
                return;
            }

            Vector2 g = gap.Value;
            Box(name + " 1", new Vector3((x0 + g.x) * 0.5f, y0 + height * 0.5f, z), new Vector3(g.x - x0, height, InnerWall), material);
            Box(name + " 2", new Vector3((g.y + x1) * 0.5f, y0 + height * 0.5f, z), new Vector3(x1 - g.y, height, InnerWall), material);
            float lintel = height - gapHeight;
            Box(name + " lintel", new Vector3((g.x + g.y) * 0.5f, y0 + gapHeight + lintel * 0.5f, z), new Vector3(g.y - g.x, lintel, InnerWall), material);
        }
    }
}
