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
            Assert.That(World.IsReady, "the grid did not load");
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
