using System.Collections.Generic;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>Builds test houses in the open scene, bakes a grid and gives a world in Immediate fill mode; everything is destroyed after each test.</summary>
    public abstract class HearingTestBase
    {
        protected static readonly Vector3 Ear = Vector3.up * 1.5f;
        protected static readonly Vector3 Feet = Vector3.up * 0.25f;

        private readonly List<Object> _owned = new();
        protected HearingWorld World;
        protected HearingGridData Grid;

        private readonly List<NoiseListener> _listeners = new();

        /// <summary>A registered listener with its feet at <paramref name="feet"/>.</summary>
        protected NoiseListener AddListener(Vector3 feet, float thresholdDb)
        {
            var listener = new GameObject("Listener (test)").AddComponent<NoiseListener>();
            listener.transform.position = feet;
            listener.ThresholdDb = thresholdDb;
            listener.PositionErrorAtThreshold = 0f; // exact perceived positions; PositionErrorTests turns the error on
            listener.Register();
            _listeners.Add(listener);
            _owned.Add(listener.gameObject);
            return listener;
        }

        protected void RemoveListeners()
        {
            foreach (NoiseListener listener in _listeners)
            {
                if (listener != null)
                    listener.Unregister();
            }

            _listeners.Clear();
        }

        [TearDown]
        public void DestroyAll()
        {
            RemoveListeners();
            // Edit mode: OnDisable does not run, so dynamic materials registered by a test are removed here.
            foreach (PerceptionMaterial material in new List<PerceptionMaterial>(PerceptionMaterial.DynamicObstacles))
                material.Unregister();
            if (World != null)
            {
                World.ClearEvents();
                World.LoadGrid(null);
                _owned.Add(World.gameObject);
                World = null;
            }

            foreach (Object owned in _owned)
            {
                if (owned != null)
                    Object.DestroyImmediate(owned);
            }

            _owned.Clear();
        }

        /// <summary>Destroyed after the test.</summary>
        protected T Own<T>(T obj) where T : Object
        {
            _owned.Add(obj is Component component ? component.gameObject : obj);
            return obj;
        }

        internal HearingTestHouse BuildHouse(Vector3 origin)
        {
            HearingTestHouse house = HearingTestHouse.Build(origin);
            _owned.Add(house.Root.gameObject);
            _owned.Add(house.Concrete);
            _owned.Add(house.Drywall);
            _owned.Add(house.Door);
            return house;
        }

        /// <summary>The test house with its own materials / door thickness / vent (see <see cref="HearingTestHouse.Options"/>); the materials of the options are destroyed after the test.</summary>
        internal HearingTestHouse BuildHouse(Vector3 origin, HearingTestHouse.Options options)
        {
            foreach (PerceptionMaterialData material in new[] { options.Concrete, options.Drywall, options.Door, options.Slab })
            {
                if (material != null)
                    _owned.Add(material);
            }

            HearingTestHouse house = HearingTestHouse.Build(origin, options);
            _owned.Add(house.Root.gameObject);
            _owned.Add(house.Concrete);
            _owned.Add(house.Drywall);
            _owned.Add(house.Door);
            return house;
        }

        protected void BakeAndLoad(IReadOnlyList<Bounds> volumes, float cellSize, int subdivisions, float thresholdDb)
        {
            Grid = ScriptableObject.CreateInstance<HearingGridData>();
            Grid.CellSize = cellSize;
            Grid.GeometrySubdivisions = subdivisions;
            _owned.Add(Grid);
            HearingGridBaker.Bake(Grid, volumes);

            World = new GameObject("Hearing World (test)").AddComponent<HearingWorld>();
            World.Mode = HearingWorld.FillMode.Immediate;
            World.DefaultThresholdDb = thresholdDb;
            World.LoadGrid(Grid);
            World.MakeCurrent(); // edit-mode tests: OnEnable does not run, emitters and listeners find the world through Instance
            World.SetManualTime(0f); // tests never read real time
            Assert.That(World.IsReady, "the grid did not load");
        }

        /// <summary>A world with a small empty volume far from the origin: sound near the origin is outdoors, so it travels in a straight line (exact distances).</summary>
        protected void BakeOpenAir(float thresholdDb = 20f)
        {
            BakeAndLoad(new[] { new Bounds(new Vector3(1000f, 0f, 1000f), new Vector3(8f, 4f, 8f)) }, 1f, 5, thresholdDb);
        }

        /// <summary>Releases a noise and returns what an ear at <paramref name="ear"/> hears of it (false = not heard).</summary>
        protected bool Hear(Vector3 source, float db, Vector3 ear, float thresholdDb, out HeardNoise heard, float maxRadius = 60f)
        {
            World.ClearEvents();
            NoiseEvent noise = World.Emit(source, db, maxRadius, 1f);
            Assert.That(noise, Is.Not.Null, "the noise was not released");
            var results = new List<HeardNoise>();
            World.Sample(ear, thresholdDb, results);
            heard = results.Count > 0 ? results[0] : default;
            return results.Count > 0;
        }
    }
}
