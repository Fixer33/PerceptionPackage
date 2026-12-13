using System.Collections.Generic;
using Fixer33.Perception.Vision;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// Builds the pieces of the vision reference scenarios from box and capsule colliders (used by the test scene menu and by the tests).
    /// A room has a floor (top at y = 0) and a wall with a doorway across the view at <see cref="WallZ"/>; the rest is added on demand:
    /// a crate, a glass pane (see-through, <see cref="GlassTransmission"/>), a humanoid-shaped <see cref="VisionTarget"/> and a viewer.
    /// Everything is in the room's local space: the viewer stands at the origin looking along +Z, the eye at <see cref="EyeHeight"/>.
    /// <para>
    /// The humanoid has 6 weighted points (total 7): head 2 (1.7 m), chest 2 (1.3 m), pelvis 1 (0.95 m), left and right hand 0.5 each
    /// (0.9 m, 0.35 m to the sides), feet 1 (one point between the feet at 0.1 m, off the floor so the floor never hides it). The head and
    /// chest carry 4/7 of the weight, so "only the head over a crate" is 2/7 and "head and chest over a crate" is 4/7. It has a capsule
    /// collider (0.3 m radius, 1.8 m tall), like a character's, which counts as the target itself, never as a blocker of its own points.
    /// </para>
    /// <para>
    /// Objects (design 7.0, "Objects as built"): <see cref="AddBody"/> (a body lying on the floor with the humanoid's weights along its length, total 7),
    /// <see cref="AddDoor"/> (an open door leaf, 3 points) and <see cref="AddItem"/> (a small thing on the floor, one point). All are
    /// <see cref="VisionTargetKind.Object"/> targets with their own collider, which counts as the target itself.
    /// </para>
    /// </summary>
    internal sealed class VisionTestRoom
    {
        public const float EyeHeight = 1.6f;
        public const float WallZ = 8f;
        public const float WallThickness = 0.3f;
        public const float WallHeight = 3f;
        public const float DoorHalfWidth = 0.5f;
        public const float DoorHeight = 2.1f;
        public const float GlassTransmission = 0.5f;

        /// <summary>The humanoid's points: name, height, sideways offset, weight.</summary>
        public static readonly (string Name, float Height, float Side, float Weight)[] HumanoidPoints =
        {
            ("Head", 1.7f, 0f, 2f),
            ("Chest", 1.3f, 0f, 2f),
            ("Pelvis", 0.95f, 0f, 1f),
            ("Hand L", 0.9f, -0.35f, 0.5f),
            ("Hand R", 0.9f, 0.35f, 0.5f),
            ("Feet", 0.1f, 0f, 1f),
        };

        /// <summary>The body's points along its length (+Z of the body, head end first): name, metres along, metres to the side, weight. At <see cref="ObjectHeight"/> above the floor.</summary>
        public static readonly (string Name, float Along, float Side, float Weight)[] BodyPoints =
        {
            ("Head", 0.85f, 0f, 2f),
            ("Chest", 0.4f, 0f, 2f),
            ("Pelvis", 0f, 0f, 1f),
            ("Hand L", 0.2f, -0.3f, 0.5f),
            ("Hand R", 0.2f, 0.3f, 0.5f),
            ("Feet", -0.85f, 0f, 1f),
        };

        /// <summary>Height of the points of a body and an item above the floor.</summary>
        public const float ObjectHeight = 0.15f;

        public Transform Root { get; private set; }
        public PerceptionMaterialData Concrete { get; private set; }
        public PerceptionMaterialData Glass { get; private set; }
        public readonly List<VisionViewer> Viewers = new();
        public readonly List<VisionTarget> Targets = new();
        public readonly List<PerceptionLight> Lights = new();
        public readonly List<StealthZone> Zones = new();

        /// <summary>Materials by role ("floor", "wall", "crate", "glass", "body"), applied to what is built when set (the test scene menu does; the tests do not).</summary>
        public Dictionary<string, Material> Visuals;

        private readonly List<Object> _owned = new();

        /// <summary>
        /// A room at <paramref name="origin"/>: floor and the wall with its doorway. <paramref name="concrete"/> and <paramref name="glass"/>
        /// (saved assets, for a scene that is kept) are made and destroyed with the room when null.
        /// </summary>
        public static VisionTestRoom Build(Vector3 origin, Transform parent = null, Dictionary<string, Material> visuals = null,
            PerceptionMaterialData concrete = null, PerceptionMaterialData glass = null)
        {
            var room = new VisionTestRoom { Visuals = visuals };
            room.BuildAt(origin, parent, concrete, glass);
            return room;
        }

        private void BuildAt(Vector3 origin, Transform parent, PerceptionMaterialData concrete, PerceptionMaterialData glass)
        {
            Root = new GameObject("Vision Test Room").transform;
            Root.SetParent(parent, false);
            Root.position = origin;

            Concrete = concrete != null ? concrete : Own(PerceptionMaterialData.Create(0.9f, "Concrete"));
            if (glass != null)
            {
                Glass = glass;
            }
            else
            {
                Glass = Own(PerceptionMaterialData.Create(0.5f, "Glass"));
                Glass.SetSight(true, GlassTransmission);
            }

            Box("Floor", new Vector3(0f, -0.1f, 18f), new Vector3(24f, 0.2f, 60f), Concrete, "floor");
            AddWall(WallZ);
        }

        /// <summary>A wall across the view at <paramref name="z"/> with a doorway at x -0.5..0.5 (2.1 m high).</summary>
        public void AddWall(float z)
        {
            float half = 12f;
            Box("Wall Left", new Vector3((-half - DoorHalfWidth) * 0.5f, WallHeight * 0.5f, z), new Vector3(half - DoorHalfWidth, WallHeight, WallThickness), Concrete, "wall");
            Box("Wall Right", new Vector3((half + DoorHalfWidth) * 0.5f, WallHeight * 0.5f, z), new Vector3(half - DoorHalfWidth, WallHeight, WallThickness), Concrete, "wall");
            float lintel = WallHeight - DoorHeight;
            Box("Wall Lintel", new Vector3(0f, DoorHeight + lintel * 0.5f, z), new Vector3(DoorHalfWidth * 2f, lintel, WallThickness), Concrete, "wall");
        }

        /// <summary>A crate across the line of sight: 1.6 m wide, 0.6 m deep, <paramref name="height"/> high, its centre at x, z.</summary>
        public GameObject AddCrate(float z, float height = 1.2f, float x = 0f) =>
            Box("Crate", new Vector3(x, height * 0.5f, z), new Vector3(1.6f, height, 0.6f), Concrete, "crate");

        /// <summary>A glass pane (see-through, <see cref="GlassTransmission"/>), 4 m wide and 3 m high, across the view at <paramref name="z"/>.</summary>
        public GameObject AddGlass(float z, float x = 0f) =>
            Box("Glass", new Vector3(x, 1.5f, z), new Vector3(4f, 3f, 0.05f), Glass, "glass");

        /// <summary>
        /// A roof: a slab <paramref name="size"/> wide and deep (centred at x, z), its underside at <paramref name="height"/>. It blocks the
        /// sun and the lights above it (shadow rays), and does not touch the viewer's line of sight at the default height.
        /// </summary>
        public GameObject AddRoof(float z, float height = 3f, float size = 12f, float x = 0f) =>
            Box("Roof", new Vector3(x, height + 0.1f, z), new Vector3(size, 0.2f, size), Concrete, "wall");

        /// <summary>
        /// A <see cref="PerceptionLight"/> at <paramref name="position"/> (room space): a point or spot light (a spot points straight down
        /// unless <paramref name="euler"/> says otherwise) or the sun (directional, straight down by default).
        /// </summary>
        public PerceptionLight AddLamp(Vector3 position, PerceptionLightType type = PerceptionLightType.Point, float range = 8f, float intensity = 1f,
            Vector3? euler = null, string name = "Lamp")
        {
            var go = new GameObject(name);
            go.transform.SetParent(Root, false);
            go.transform.localPosition = position;
            go.transform.localRotation = Quaternion.Euler(euler ?? new Vector3(90f, 0f, 0f));
            var light = go.AddComponent<PerceptionLight>();
            light.Type = type;
            light.Range = range;
            light.Intensity = intensity;
            Lights.Add(light);
            return light;
        }

        /// <summary>
        /// A flashlight held by a humanoid dummy (design 8, seeing light): the <see cref="AddHumanoid"/> standing at <paramref name="floorPosition"/> (room space)
        /// turned <paramref name="yaw"/> degrees about Y (0 = looking +Z, away from the viewer at the origin; 180 = looking at it), with a spot
        /// <see cref="PerceptionLight"/> child in its hand (0.25 m to the side, 1.1 m up, 0.3 m ahead, pointing where the dummy looks) whose
        /// <see cref="PerceptionLight.Instigator"/> is the dummy. The light is a child of the dummy, so its capsule never hides the lamp (the
        /// <see cref="PerceptionLight.Carrier"/>). Returns the light; the dummy is <c>light.Carrier</c>.
        /// </summary>
        public PerceptionLight AddFlashlight(Vector3 floorPosition, float yaw, float range = 15f, float spotAngle = 40f, float intensity = 1f,
            string name = "Flashlight")
        {
            VisionTarget holder = AddHumanoid(floorPosition, name + " Holder");
            holder.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            var go = new GameObject(name);
            go.transform.SetParent(holder.transform, false);
            go.transform.localPosition = new Vector3(0.25f, 1.1f, 0.3f);
            var light = go.AddComponent<PerceptionLight>();
            light.Type = PerceptionLightType.Spot;
            light.Range = range;
            light.SpotAngle = spotAngle;
            light.Intensity = intensity;
            light.Instigator = holder;
            Lights.Add(light);
            return light;
        }

        /// <summary>
        /// A box <see cref="StealthZone"/> (tall grass) centred at <paramref name="center"/> (room space), <paramref name="size"/> big, turned by
        /// <paramref name="euler"/>; hides every faction by default, <see cref="StealthZone.MinDistance"/> as given.
        /// </summary>
        public StealthZone AddStealthBox(Vector3 center, Vector3 size, float factor = 0.3f, Vector3? euler = null, string name = "Grass", float minDistance = 1.5f)
        {
            StealthZone zone = NewZone(name, center, euler, factor, minDistance);
            zone.Shape = StealthZoneShape.Box;
            zone.Size = size;
            return zone;
        }

        /// <summary>A sphere <see cref="StealthZone"/> (a bush) centred at <paramref name="center"/> (room space).</summary>
        public StealthZone AddStealthSphere(Vector3 center, float radius, float factor = 0.3f, string name = "Bush", float minDistance = 1.5f)
        {
            StealthZone zone = NewZone(name, center, null, factor, minDistance);
            zone.Shape = StealthZoneShape.Sphere;
            zone.Radius = radius;
            return zone;
        }

        private StealthZone NewZone(string name, Vector3 center, Vector3? euler, float factor, float minDistance)
        {
            var go = new GameObject(name);
            go.transform.SetParent(Root, false);
            go.transform.localPosition = center;
            go.transform.localRotation = Quaternion.Euler(euler ?? Vector3.zero);
            var zone = go.AddComponent<StealthZone>();
            zone.Factor = factor;
            zone.MinDistance = minDistance;
            Zones.Add(zone);
            return zone;
        }

        /// <summary>A humanoid-shaped target standing at <paramref name="floorPosition"/> (room space): see the class comment for its points.</summary>
        public VisionTarget AddHumanoid(Vector3 floorPosition, string name = "Humanoid")
        {
            var root = new GameObject(name);
            root.transform.SetParent(Root, false);
            root.transform.localPosition = floorPosition;
            var target = root.AddComponent<VisionTarget>();

            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "Body";
            body.transform.SetParent(root.transform, false);
            body.transform.localPosition = new Vector3(0f, 0.9f, 0f);
            body.transform.localScale = new Vector3(0.6f, 0.9f, 0.6f);
            ApplyVisual(body, "body");

            foreach ((string pointName, float height, float side, float weight) in HumanoidPoints)
            {
                var point = new GameObject(pointName).transform;
                point.SetParent(root.transform, false);
                point.localPosition = new Vector3(side, height, 0f);
                target.AddPoint(point, weight);
            }

            Targets.Add(target);
            return target;
        }

        /// <summary>
        /// A body lying on the floor at <paramref name="floorPosition"/> (room space), its length (head end first) along the direction
        /// <paramref name="yaw"/> degrees about Y from +Z: a <see cref="VisionTargetKind.Object"/> target with the six <see cref="BodyPoints"/>.
        /// </summary>
        public VisionTarget AddBody(Vector3 floorPosition, float yaw = 0f, string name = "Body", VisionCategory category = null)
        {
            var root = NewObject(name, floorPosition, yaw, category);
            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "Lying";
            body.transform.SetParent(root.transform, false);
            body.transform.localPosition = new Vector3(0f, 0.2f, 0f);
            body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.transform.localScale = new Vector3(0.4f, 0.95f, 0.4f);
            ApplyVisual(body, "body");

            var target = root.GetComponent<VisionTarget>();
            foreach ((string pointName, float along, float side, float weight) in BodyPoints)
            {
                var point = new GameObject(pointName).transform;
                point.SetParent(root.transform, false);
                point.localPosition = new Vector3(side, ObjectHeight, along);
                target.AddPoint(point, weight);
            }

            return target;
        }

        /// <summary>An open door leaf (0.9 m wide, 2 m high, turned <paramref name="yaw"/> degrees about Y) standing at <paramref name="floorPosition"/>: an object with 3 points (top 1, middle 2, bottom 1).</summary>
        public VisionTarget AddDoor(Vector3 floorPosition, float yaw = 90f, string name = "Open Door", VisionCategory category = null)
        {
            var root = NewObject(name, floorPosition, yaw, category);
            var leaf = GameObject.CreatePrimitive(PrimitiveType.Cube);
            leaf.name = "Leaf";
            leaf.transform.SetParent(root.transform, false);
            leaf.transform.localPosition = new Vector3(0f, 1f, 0f);
            leaf.transform.localScale = new Vector3(0.9f, 2f, 0.05f);
            ApplyVisual(leaf, "crate");

            var target = root.GetComponent<VisionTarget>();
            foreach ((string pointName, float height, float weight) in new[] { ("Top", 1.8f, 1f), ("Middle", 1f, 2f), ("Bottom", 0.3f, 1f) })
            {
                var point = new GameObject(pointName).transform;
                point.SetParent(root.transform, false);
                point.localPosition = new Vector3(0f, height, 0f);
                target.AddPoint(point, weight);
            }

            return target;
        }

        /// <summary>A small item (0.3 m cube) on the floor at <paramref name="floorPosition"/>: an object with one point in the middle.</summary>
        public VisionTarget AddItem(Vector3 floorPosition, string name = "Item", VisionCategory category = null)
        {
            var root = NewObject(name, floorPosition, 0f, category);
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "Thing";
            cube.transform.SetParent(root.transform, false);
            cube.transform.localPosition = new Vector3(0f, ObjectHeight, 0f);
            cube.transform.localScale = Vector3.one * 0.3f;
            ApplyVisual(cube, "crate");

            var point = new GameObject("Point").transform;
            point.SetParent(root.transform, false);
            point.localPosition = new Vector3(0f, ObjectHeight, 0f);
            root.GetComponent<VisionTarget>().AddPoint(point, 1f);
            return root.GetComponent<VisionTarget>();
        }

        private GameObject NewObject(string name, Vector3 floorPosition, float yaw, VisionCategory category)
        {
            var root = new GameObject(name);
            root.transform.SetParent(Root, false);
            root.transform.localPosition = floorPosition;
            root.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            var target = root.AddComponent<VisionTarget>();
            target.Kind = VisionTargetKind.Object;
            target.Category = category;
            Targets.Add(target);
            return root;
        }

        /// <summary>A viewer standing at <paramref name="floorPosition"/> (room space) turned <paramref name="yaw"/> degrees about Y, eyes at <see cref="EyeHeight"/>.</summary>
        public VisionViewer AddViewer(Vector3 floorPosition, float yaw, VisionConeProfile profile, string name = "Viewer")
        {
            var root = new GameObject(name);
            root.transform.SetParent(Root, false);
            root.transform.localPosition = floorPosition;
            root.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            var eye = new GameObject("Eye").transform;
            eye.SetParent(root.transform, false);
            eye.localPosition = new Vector3(0f, EyeHeight, 0f);

            var viewer = root.AddComponent<VisionViewer>();
            viewer.Eye = eye;
            viewer.Profile = profile;
            viewer.ScanInterval = 0f;
            Viewers.Add(viewer);
            return viewer;
        }

        /// <summary>The cones the reference scenarios use: the profile defaults (main 60 degrees / 25 m, peripheral 100 degrees / 8 m, factor 0.4, up 50 / down 70).</summary>
        public VisionConeProfile CreateProfile() => Own(VisionConeProfile.Create());

        /// <summary>Puts the viewers and targets into the world's lists (edit mode does not run OnEnable).</summary>
        public void Register()
        {
            foreach (VisionTarget target in Targets)
                target.Register();
            foreach (VisionViewer viewer in Viewers)
                viewer.Register();
            foreach (PerceptionLight light in Lights)
                light.Register();
            foreach (StealthZone zone in Zones)
                zone.Register();
            Physics.SyncTransforms();
        }

        /// <summary>Takes the viewers and targets out of the lists and destroys everything the room made.</summary>
        public void Dispose()
        {
            foreach (VisionViewer viewer in Viewers)
            {
                if (viewer != null)
                    viewer.Unregister();
            }

            foreach (VisionTarget target in Targets)
            {
                if (target != null)
                    target.Unregister();
            }

            foreach (PerceptionLight light in Lights)
            {
                if (light != null)
                    light.Unregister();
            }

            foreach (StealthZone zone in Zones)
            {
                if (zone != null)
                    zone.Unregister();
            }

            Viewers.Clear();
            Targets.Clear();
            Lights.Clear();
            Zones.Clear();
            if (Root != null)
                Object.DestroyImmediate(Root.gameObject);
            foreach (Object owned in _owned)
            {
                if (owned != null)
                    Object.DestroyImmediate(owned);
            }

            _owned.Clear();
            Physics.SyncTransforms();
        }

        private T Own<T>(T asset) where T : Object
        {
            _owned.Add(asset);
            return asset;
        }

        private GameObject Box(string name, Vector3 localCenter, Vector3 size, PerceptionMaterialData material, string visual)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(Root, false);
            go.transform.localPosition = localCenter;
            go.transform.localScale = size;
            go.AddComponent<PerceptionMaterial>().Data = material;
            ApplyVisual(go, visual);
            return go;
        }

        private void ApplyVisual(GameObject go, string role)
        {
            if (Visuals != null && Visuals.TryGetValue(role, out Material material) && material != null && go.TryGetComponent(out Renderer renderer))
                renderer.sharedMaterial = material;
        }
    }
}
