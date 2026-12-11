using System.Collections.Generic;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Perceived position error by margin: a noise first heard just above the listener's threshold seems to come from up to
    /// <c>PositionErrorAtThreshold</c> metres away, a loud one from where it is. Seeded per listener and event, stable for the event's life,
    /// the same in direct and batched sampling, never in a solid cell.
    /// </summary>
    [TestFixture(1f, 5, ListenerFieldsMode.Off)]
    [TestFixture(1f, 5, ListenerFieldsMode.On)]
    [TestFixture(0.5f, 5, ListenerFieldsMode.Off)]
    public sealed class PositionErrorTests : HearingTestBase
    {
        private readonly float _cellSize;
        private readonly int _subdivisions;
        private readonly ListenerFieldsMode _fields;
        private HearingTestHouse _house;

        public PositionErrorTests(float cellSize, int subdivisions, ListenerFieldsMode fields)
        {
            _cellSize = cellSize;
            _subdivisions = subdivisions;
            _fields = fields;
        }

        private Vector3 P(string name) => _house.Points[name];

        private void Build()
        {
            _house = BuildHouse(Vector3.zero, BelievabilityFixture.PresetHouse(false, false));
            BakeAndLoad(new[] { _house.Volume }, _cellSize, _subdivisions, 20f);
            World.ListenerFields = _fields;
        }

        /// <summary>An attentive listener (threshold 20 dB) with the errors on: 2 m at the threshold, gone 15 dB above it.</summary>
        private NoiseListener Listener(Vector3 feet, float error = 2f)
        {
            NoiseListener listener = AddListener(feet, 20f);
            listener.PositionErrorAtThreshold = error;
            listener.PositionErrorFadeDb = 15f;
            return listener;
        }

        /// <summary>The level at 1 m that arrives <paramref name="margin"/> dB above a 20 dB threshold in the same room (straight line, no ambient).</summary>
        private static float DbFor(NoiseListener listener, Vector3 feet, float margin) =>
            20f + margin + 20f * Mathf.Log10(Mathf.Max(1f, Vector3.Distance(listener.EarPosition, feet + Feet)));

        private NoiseEvent Release(Vector3 feet, float db, float seconds = 30f)
        {
            NoiseEvent noise = World.Emit(feet + Feet, db, 60f, seconds);
            Assert.That(noise, Is.Not.Null);
            World.AdvanceManualTime(0.1f);
            return noise;
        }

        private static HeardNoise Find(NoiseListener listener, NoiseEvent noise)
        {
            listener.Refresh();
            foreach (HeardNoise h in listener.Heard)
            {
                if (h.EventId == noise.Id)
                    return h;
            }

            Assert.Fail($"event {noise.Id} is not heard");
            return default;
        }

        private static float Horizontal(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));

        [Test]
        public void LoudNoise_HasNoError()
        {
            Build();
            NoiseListener ai = Listener(P("A far"));
            HeardNoise h = Find(ai, Release(P("A"), 110f));
            Assert.That(h.DbAboveThreshold, Is.GreaterThan(15f));
            Assert.That(h.PositionError, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(Vector3.Distance(h.PerceivedPosition, h.ExactPosition), Is.LessThan(1e-3f));
        }

        [Test]
        public void NoiseJustAboveTheThreshold_IsOffByAtMostTheRadius_AndTheRadiusFollowsTheMargin()
        {
            Build();
            NoiseListener ai = Listener(P("A far"));
            float biggest = 0f;
            for (int i = 0; i < 8; i++)
            {
                Vector3 source = P("A") + new Vector3(i * 0.4f, 0f, i * 0.15f);
                HeardNoise h = Find(ai, Release(source, DbFor(ai, source, 1f + i)));
                Assert.That(h.DbAboveThreshold, Is.InRange(0.1f, 14f), "just above the threshold: " + h.DbAboveThreshold);
                float radius = 2f * (1f - Mathf.Clamp01(h.DbAboveThreshold / 15f));
                Assert.That(h.PositionError, Is.EqualTo(radius).Within(0.02f));
                Assert.That(Vector3.Distance(h.ExactPosition, source + Feet), Is.LessThan(1e-3f), "ExactPosition is never touched");
                Assert.That(h.SourceInPlainLine, Is.True, "same room: the perceived position is the source plus the error");
                float offset = Horizontal(h.PerceivedPosition, h.ExactPosition);
                Assert.That(offset, Is.LessThanOrEqualTo(h.PositionError + 1e-3f));
                Assert.That(h.PerceivedPosition.y, Is.EqualTo(h.ExactPosition.y).Within(1e-3f), "horizontal only");
                biggest = Mathf.Max(biggest, offset);
            }

            Assert.That(biggest, Is.GreaterThan(0.2f), "the error does something");
        }

        [Test]
        public void TheOffsetIsStable_WhileTheEventLives_AndAcrossTheListenerMoving()
        {
            Build();
            NoiseListener ai = Listener(P("A far"));
            NoiseEvent noise = Release(P("A"), DbFor(ai, P("A"), 3f));
            HeardNoise first = Find(ai, noise);
            Vector3 offset = first.PerceivedPosition - first.ExactPosition;
            Assert.That(first.PositionError, Is.GreaterThan(0.5f));

            for (int i = 0; i < 5; i++)
            {
                World.AdvanceManualTime(0.2f);
                HeardNoise again = Find(ai, noise);
                Assert.That(Vector3.Distance(again.PerceivedPosition, first.PerceivedPosition), Is.LessThan(1e-4f), "sample " + i);
                Assert.That(again.PositionError, Is.EqualTo(first.PositionError).Within(1e-5f));
            }

            // Another cell, a different margin: the radius stays what it was when first heard and so does the offset.
            ai.transform.position = P("A far") + new Vector3(2.5f, 0f, -2.5f); // closer, and out of the listener field's cell: more margin
            World.Tick(); // the listener field follows the ear
            World.CompleteListenerFields();
            HeardNoise moved = Find(ai, noise);
            Assert.That(moved.PositionError, Is.EqualTo(first.PositionError).Within(1e-5f), "radius fixed at the first hear");
            Assert.That(moved.DbAboveThreshold, Is.Not.EqualTo(first.DbAboveThreshold).Within(0.01f), "the margin did change");
            Assert.That(Horizontal(moved.PerceivedPosition, moved.ExactPosition), Is.LessThanOrEqualTo(first.PositionError + 1e-3f));
            Assert.That(Vector3.Distance(moved.PerceivedPosition - moved.ExactPosition, offset), Is.LessThan(1e-3f), "same offset vector");
        }

        [Test]
        public void ListenersAndEventsGetTheirOwnOffsets_ButTheSameOnesAgain()
        {
            Build();
            NoiseListener a = Listener(P("A far"));
            NoiseListener b = Listener(P("A far"));
            NoiseEvent noise = Release(P("A"), 36f);
            Vector3 ea = Find(a, noise).PerceivedPosition;
            Vector3 eb = Find(b, noise).PerceivedPosition;
            Assert.That(Vector3.Distance(ea, eb), Is.GreaterThan(0.01f), "two listeners do not agree on the same wrong spot");

            // The same seed and event id always give the same answer (no global random state).
            b.PositionErrorSeed = a.PositionErrorSeed;
            var results = new List<HeardNoise>();
            World.Sample(a.MakeQuery(), results, new PerceivedCache());
            Vector3 first = results[0].PerceivedPosition;
            World.Sample(b.MakeQuery(), results, new PerceivedCache());
            Assert.That(Vector3.Distance(results[0].PerceivedPosition, first), Is.LessThan(1e-5f));
        }

        [Test]
        public void ZeroDisablesTheError()
        {
            Build();
            NoiseListener ai = Listener(P("A far"), 0f);
            HeardNoise h = Find(ai, Release(P("A"), DbFor(ai, P("A"), 3f)));
            Assert.That(h.PositionError, Is.Zero);
            Assert.That(Vector3.Distance(h.PerceivedPosition, h.ExactPosition), Is.LessThan(1e-3f));
        }

        [Test]
        public void TheOffsetNeverLandsInASolidCell()
        {
            Build();
            // Right next to the west wall (inner face at x = -9.7), a big error: most directions end inside the wall and must be pulled back.
            Vector3 source = new Vector3(-9.2f, 0f, 0f);
            NoiseListener ai = Listener(P("A far"), 6f);
            NoiseEvent noise = Release(source, 42f);
            var results = new List<HeardNoise>();
            int moved = 0;
            for (uint seed = 1; seed <= 200; seed++)
            {
                ai.PositionErrorSeed = seed;
                World.Sample(ai.MakeQuery(), results, new PerceivedCache());
                Assert.That(results.Count, Is.EqualTo(1));
                HeardNoise h = results[0];
                Vector3Int cell = Grid.WorldToCell(h.PerceivedPosition);
                byte fill = World.ReadRuntimeCell(new int3(cell.x, cell.y, cell.z), 3);
                Assert.That(fill, Is.LessThan((byte)NoiseSampler.AirFill), $"seed {seed}: {h.PerceivedPosition} is in a solid cell");
                Assert.That(Horizontal(h.PerceivedPosition, h.ExactPosition), Is.LessThanOrEqualTo(h.PositionError + 1e-3f));
                if (Horizontal(h.PerceivedPosition, h.ExactPosition) > 0.05f)
                    moved++;
            }

            Assert.That(noise.Id, Is.Positive);
            Assert.That(moved, Is.GreaterThan(100), "most offsets stay (the wall only takes the ones aimed at it)");
        }

        [Test]
        public void Batched_GivesTheSameOffsetAsDirect_AndKeepsItFromFrameToFrame()
        {
            Build();
            NoiseListener[] listeners =
            {
                Listener(P("A far")), Listener(P("A")), Listener(P("Doorway A-B")), Listener(P("B")), Listener(P("D")),
            };
            NoiseEvent near = Release(P("A") + new Vector3(0.5f, 0f, 0.5f), 36f);
            NoiseEvent next = Release(P("B"), 40f);
            NoiseEvent loud = Release(P("A far"), 100f);

            World.BatchedSampling = BatchedSamplingMode.On;
            World.Tick();
            World.CollectBatchedSamples();
            Assert.That(World.BatchedListenerSamples, Is.GreaterThan(0));

            int compared = 0;
            foreach (NoiseListener listener in listeners)
            {
                var direct = new List<HeardNoise>();
                World.Sample(listener.MakeQuery(), direct, new PerceivedCache());
                foreach (HeardNoise d in direct)
                {
                    HeardNoise? batched = null;
                    foreach (HeardNoise b in listener.Heard)
                    {
                        if (b.EventId == d.EventId)
                            batched = b;
                    }

                    Assert.That(batched.HasValue, Is.True, $"event {d.EventId} heard directly, not batched");
                    Assert.That(Vector3.Distance(batched.Value.PerceivedPosition, d.PerceivedPosition), Is.LessThan(0.01f), $"offset of {d.EventId}");
                    Assert.That(batched.Value.PositionError, Is.EqualTo(d.PositionError).Within(1e-4f));
                    Assert.That(Vector3.Distance(batched.Value.ExactPosition, d.ExactPosition), Is.LessThan(1e-4f));
                    compared++;
                }
            }

            Assert.That(compared, Is.GreaterThan(5));
            Assert.That(near.Id, Is.Positive);
            Assert.That(next.Id, Is.Positive);
            Assert.That(loud.Id, Is.Positive);

            // The next frames read the cache: the same positions, whoever walked them.
            var before = new Dictionary<(int listener, int id), Vector3>();
            for (int i = 0; i < listeners.Length; i++)
            {
                foreach (HeardNoise h in listeners[i].Heard)
                    before[(i, h.EventId)] = h.PerceivedPosition;
            }

            World.AdvanceManualTime(0.1f);
            World.Tick();
            World.CollectBatchedSamples();
            for (int i = 0; i < listeners.Length; i++)
            {
                foreach (HeardNoise h in listeners[i].Heard)
                {
                    if (before.TryGetValue((i, h.EventId), out Vector3 old))
                        Assert.That(Vector3.Distance(h.PerceivedPosition, old), Is.LessThan(1e-4f), $"listener {i}, event {h.EventId}");
                }
            }
        }
    }
}
