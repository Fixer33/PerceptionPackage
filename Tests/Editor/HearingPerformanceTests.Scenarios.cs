using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Frame-by-frame scenarios at game scale (design 6.10, targets in 10): a co-op horror house (2 listeners, 5 noisy players, a generator, doors)
    /// and a crime game (50 listeners, 20 noises per second, doors). Each frame is driven the way the runtime does it: the world's collector
    /// (batched sampling), game code (moves, emits, doors), the listeners' per-frame sampling entry, then <see cref="HearingWorld.Tick"/>.
    /// The Scheduled run is paced at 60 fps so worker jobs finish between frames as in a game; the Immediate run of the same seed gives the worker time.
    /// </summary>
    public sealed partial class HearingPerformanceTests
    {
        private static readonly StringBuilder ScenarioReport = new();
        private static readonly StringBuilder WorstReport = new();
        private static readonly StringBuilder AverageReport = new();

        private const int WarmUpFrames = 60;
        private const int MeasuredFrames = 600;
        private const float FrameSeconds = 1f / 60f;
        private const int ScenarioSeed = 20261211;

        private static void StartScenarioReport()
        {
            ScenarioReport.Clear();
            ScenarioReport.AppendLine();
            ScenarioReport.AppendLine("## Scenarios at game scale (block of 9 houses, 60 warm-up + 600 measured frames at 60 fps, manual clock, seeded)");
            ScenarioReport.AppendLine();
            ScenarioReport.AppendLine("Main thread = everything one frame does in the hearing module (collector, the game's calls into the hearing API, listeners' sampling entry, Tick), Stopwatch; the game's own movement code is not counted. " +
                                      "Worker (est.) = Immediate-mode main ms minus Scheduled main ms (same seed); worker (job) = job time measured inside the Immediate run (fills, face bakes, stamps, batches). " +
                                      "Scheduled runs are paced to 16.7 ms per frame so jobs can finish between frames.");
            ScenarioReport.AppendLine();
            ScenarioReport.AppendLine("| Scenario | Cell / voxel | Batched sampling | Main ms per frame avg | p99 | max | Worker ms per frame, est. avg / max | Worker ms per frame, jobs avg / max | GC bytes per frame avg / max | Fills per frame (emitter + listener) | Active events avg / max | Heard reports held avg | Noises per frame | Stamps per second |");
            ScenarioReport.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

            AverageReport.Clear();
            AverageReport.AppendLine();
            AverageReport.AppendLine("## Where the main thread time goes in the scenarios (Scheduled run), average ms per frame");
            AverageReport.AppendLine();
            AverageReport.AppendLine("| Scenario | Cell / voxel | Batched sampling | Collector | Game calls into the API (of which emits) | Listeners' sampling entry | Tick | Tick: obstacles | Tick: listener fields | Tick: events | Tick: rest | Tick: batch schedule | Listener samples per frame | Fills per frame | Stamps per second |");
            AverageReport.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");

            WorstReport.Clear();
            WorstReport.AppendLine();
            WorstReport.AppendLine("## Worst frames of the scenarios (Scheduled run), ms: collector / game calls into the hearing API (of which emits) / listeners' sampling / Tick (obstacles, listener fields, events, rest, batch)");
            WorstReport.AppendLine();
            WorstReport.AppendLine("| Scenario | Cell / voxel | Batched sampling | Rank | Frame | Total | Collect | Game (emits) | Sampling | Tick | Tick: obstacles | Tick: listener fields | Tick: events | Tick: rest | Tick: batch | Emits | Fills started | Stamps scheduled | Active events |");
            WorstReport.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        }

        // ---- scene ----------------------------------------------------------------------------------------------------------------------

        private sealed class DoorRig
        {
            public Transform Hinge;
            public NoiseEmitter Emitter;
            public float Offset;
            public float PreviousPhase;
            public int Closings;
        }

        private sealed class Block
        {
            public readonly List<HearingTestHouse> Houses = new();
            public readonly List<DoorRig> Doors = new();
            public readonly List<Vector3> RoomPoints = new();
            public readonly List<Vector3> StreetPoints = new();
        }

        private static readonly int[] DoorHouses = { 3, 4, 5, 7 };

        /// <summary>The 3 x 3 block with four dynamic doors (closet door C of four houses, on hinges), baked and loaded.</summary>
        private Block BuildScenarioBlock(float cellSize, int subdivisions)
        {
            var block = new Block();
            var volumes = new List<Bounds>();
            for (int z = 0; z < 3; z++)
            for (int x = 0; x < 3; x++)
            {
                HearingTestHouse house = BuildHouse(new Vector3(x * 26f, 0f, z * 18f));
                block.Houses.Add(house);
                volumes.Add(house.Volume);
                foreach (string room in new[] { "A", "A far", "B", "C", "D", "E" })
                    block.RoomPoints.Add(house.Points[room]);
                block.StreetPoints.Add(house.Points["Outside"]);
            }

            foreach (int index in DoorHouses)
            {
                HearingTestHouse house = block.Houses[index];
                Transform door = house.Root.Find("Door C (closed)");
                var hinge = new GameObject("Hinge C").transform;
                hinge.SetParent(house.Root, false);
                hinge.localPosition = new Vector3(6f, 1.05f, 2f);
                door.SetParent(hinge, true);
                var material = door.GetComponent<PerceptionMaterial>();
                material.Dynamic = true;
                material.Register();

                var emitterObject = new GameObject("Door emitter");
                emitterObject.transform.SetParent(house.Root, false);
                emitterObject.transform.localPosition = new Vector3(6.5f, 0f, 2f);
                Own(emitterObject);
                var emitter = emitterObject.AddComponent<NoiseEmitter>();
                block.Doors.Add(new DoorRig { Hinge = hinge, Emitter = emitter, Offset = block.Doors.Count * 1f });
            }

            BakeAndLoad(volumes, cellSize, subdivisions, 20f);
            World.AmbientDb = HearingPresets.QuietHouseAmbientDb;
            return block;
        }

        // ---- rigs -----------------------------------------------------------------------------------------------------------------------

        /// <summary>Things the scenarios share: profiles, the random generator, per-frame counters for what the game code does.</summary>
        private abstract class Rig
        {
            public System.Random Rng;
            public Block Block;
            public HearingWorld World;
            public readonly List<GameObject> Objects = new();
            public readonly List<NoiseListener> Listeners = new();
            public NoiseProfile Walk, Run, Jump, Thrown, DoorClose, DoorSlam, Glass, Gunshot, Voice, Generator;

            public int EmitsThisFrame;
            public long EmitTicks;

            /// <summary>Time of the game's calls into the hearing API this frame (emit, continuous start / stop / level / position); moving objects is not counted.</summary>
            public long ApiTicks;

            /// <summary>The manual-clock time the run starts at: every timer of the rig counts from it.</summary>
            public float T0;

            public abstract string Name { get; }
            public abstract void Start();
            public abstract void Game(float now, float dt);

            public float Next() => (float)Rng.NextDouble();
            public float Range(float a, float b) => a + (b - a) * Next();

            public NoiseEmitter NewEmitter(string name, NoiseProfile profile)
            {
                var go = new GameObject(name);
                Objects.Add(go);
                NoiseEmitter emitter = go.AddComponent<NoiseEmitter>();
                emitter.Profile = profile;
                return emitter;
            }

            public NoiseListener NewListener(string name, Vector3 feet, float sampleInterval)
            {
                var go = new GameObject(name);
                Objects.Add(go);
                go.transform.position = feet;
                NoiseListener listener = go.AddComponent<NoiseListener>();
                listener.ThresholdDb = 20f;
                listener.SampleInterval = sampleInterval;
                listener.Register();
                Listeners.Add(listener);
                return listener;
            }

            /// <summary>Counts and times a pulse the game releases.</summary>
            public void Emit(NoiseEmitter emitter, NoiseProfile profile, Vector3 feet)
            {
                emitter.Profile = profile;
                emitter.transform.position = feet;
                long t = Stopwatch.GetTimestamp();
                emitter.Emit();
                long spent = Stopwatch.GetTimestamp() - t;
                EmitTicks += spent;
                ApiTicks += spent;
                EmitsThisFrame++;
            }

            /// <summary>Continuous noise calls the game makes every frame (voice amplitude, the generator's position).</summary>
            public void Push(NoiseEmitter emitter, float levelDb)
            {
                long t = Stopwatch.GetTimestamp();
                if (!float.IsNaN(levelDb))
                    emitter.SetLevel(levelDb);
                emitter.PushPosition();
                ApiTicks += Stopwatch.GetTimestamp() - t;
            }

            public void Stop(NoiseEmitter emitter)
            {
                long t = Stopwatch.GetTimestamp();
                emitter.StopContinuous();
                ApiTicks += Stopwatch.GetTimestamp() - t;
            }

            /// <summary>Door swing: closed -> open (0.5 s) -> held -> closed (0.5 s) -> closed, every 4 s; a close noise when it shuts.</summary>
            public void Doors(float now, bool makeNoise)
            {
                foreach (DoorRig door in Block.Doors)
                {
                    float phase = Mathf.Repeat(now + door.Offset, 4f);
                    float angle = phase < 0.5f ? 90f * (phase / 0.5f) : phase < 2f ? 90f : phase < 2.5f ? 90f * (1f - (phase - 2f) / 0.5f) : 0f;
                    door.Hinge.localRotation = Quaternion.Euler(0f, angle, 0f);
                    if (makeNoise && door.PreviousPhase < 2.5f && phase >= 2.5f)
                    {
                        door.Closings++;
                        Emit(door.Emitter, door.Closings % 4 == 0 ? DoorSlam : DoorClose, door.Emitter.transform.position);
                    }

                    door.PreviousPhase = phase;
                }
            }

            public virtual void Dispose()
            {
                foreach (NoiseListener listener in Listeners)
                {
                    if (listener != null)
                        listener.Unregister();
                }

                foreach (GameObject go in Objects)
                {
                    if (go != null)
                    {
                        var emitter = go.GetComponent<NoiseEmitter>();
                        if (emitter != null)
                            emitter.StopContinuous();
                        Object.DestroyImmediate(go);
                    }
                }

                Objects.Clear();
                Listeners.Clear();
                foreach (DoorRig door in Block.Doors)
                {
                    door.Hinge.localRotation = Quaternion.identity;
                    door.PreviousPhase = 0f;
                    door.Closings = 0;
                }
            }
        }

        /// <summary>A walker on a closed loop of waypoints (a house's rooms and its doorway), speed in m/s.</summary>
        private sealed class LoopWalker
        {
            private readonly Vector3[] _points;
            private readonly float[] _cumulative;
            private readonly float _total;
            private float _distance;
            public float Speed;
            public Vector3 Position;
            public Vector3 Forward = Vector3.forward;

            public LoopWalker(Vector3[] points, float speed, float startDistance)
            {
                _points = points;
                Speed = speed;
                _cumulative = new float[points.Length + 1];
                for (int i = 0; i < points.Length; i++)
                    _cumulative[i + 1] = _cumulative[i] + Vector3.Distance(points[i], points[(i + 1) % points.Length]);
                _total = _cumulative[points.Length];
                _distance = startDistance % _total;
                Place();
            }

            public void Advance(float dt)
            {
                _distance = Mathf.Repeat(_distance + Speed * dt, _total);
                Place();
            }

            private void Place()
            {
                int i = 0;
                while (i < _points.Length - 1 && _cumulative[i + 1] <= _distance)
                    i++;
                Vector3 a = _points[i];
                Vector3 b = _points[(i + 1) % _points.Length];
                float t = (_distance - _cumulative[i]) / Mathf.Max(0.0001f, _cumulative[i + 1] - _cumulative[i]);
                Position = Vector3.Lerp(a, b, t);
                Vector3 d = b - a;
                d.y = 0f;
                if (d.sqrMagnitude > 0.0001f)
                    Forward = d.normalized;
            }
        }

        /// <summary>Waypoints through the rooms of a house and its open doorway between A and B (ground floor, local x / z).</summary>
        private static Vector3[] RoomLoop(HearingTestHouse house)
        {
            Vector2[] local =
            {
                new(-7f, 2f), new(-3f, -3f), new(-0.5f, -3f), new(1.5f, -3f), new(4f, -4f), new(8f, -4f), new(8f, 0f), new(3f, 0f),
                new(1.5f, -3f), new(-0.5f, -3f), new(-4f, -4f), new(-7f, -1f),
            };
            Vector3 origin = house.Root.position;
            var points = new Vector3[local.Length];
            for (int i = 0; i < local.Length; i++)
                points[i] = origin + new Vector3(local[i].x, 0f, local[i].y);
            return points;
        }

        private sealed class CoopRig : Rig
        {
            private sealed class Player
            {
                public LoopWalker Walker;
                public NoiseEmitter Steps;
                public NoiseEmitter Throws;
                public float NextStep;
                public float NextJump;
                public float NextThrow;
                public int StepCount;
            }

            private readonly List<Player> _players = new();
            private readonly List<LoopWalker> _killers = new();
            private NoiseEmitter _generator;

            public override string Name => "Co-op";

            public override void Start()
            {
                int[] playerHouses = { 4, 4, 4, 5, 5 };
                Vector3[][] loops = { RoomLoop(Block.Houses[4]), RoomLoop(Block.Houses[5]) };
                for (int i = 0; i < 5; i++)
                {
                    Vector3[] loop = loops[playerHouses[i] == 4 ? 0 : 1];
                    var player = new Player
                    {
                        Walker = new LoopWalker(loop, 4f, i * 9.3f),
                        Steps = NewEmitter($"Player {i} steps", Run),
                        Throws = NewEmitter($"Player {i} throws", Thrown),
                        NextStep = T0 + i * 0.07f,
                        NextJump = T0 + 1f + i * 0.6f,
                        NextThrow = T0 + 2f + i * 1f,
                    };
                    _players.Add(player);
                }

                for (int i = 0; i < 2; i++)
                {
                    var walker = new LoopWalker(loops[i], 2f, 11f + i * 20f);
                    _killers.Add(walker);
                    NewListener($"Killer {i}", walker.Position, 0f);
                }

                _generator = NewEmitter("Generator", Generator);
                _generator.transform.position = Block.Houses[4].Points["A far"];
                _generator.StartContinuous();
            }

            public override void Game(float now, float dt)
            {
                for (int i = 0; i < _killers.Count; i++)
                {
                    _killers[i].Advance(dt);
                    Listeners[i].transform.position = _killers[i].Position;
                }

                foreach (Player p in _players)
                {
                    p.Walker.Advance(dt);
                    Vector3 feet = p.Walker.Position;
                    if (now >= p.NextStep)
                    {
                        p.NextStep += 0.33f;
                        p.StepCount++;
                        Emit(p.Steps, p.StepCount % 8 == 0 ? Walk : Run, feet);
                    }

                    if (now >= p.NextJump)
                    {
                        p.NextJump += 3f;
                        Emit(p.Steps, Jump, feet);
                    }

                    if (now >= p.NextThrow)
                    {
                        p.NextThrow += 5f;
                        Emit(p.Throws, Thrown, feet + p.Walker.Forward * Range(5f, 8f));
                    }
                }

                Push(_generator, float.NaN);
                Doors(now, true);
            }

            public override void Dispose()
            {
                _generator.StopContinuous();
                base.Dispose();
            }
        }

        private sealed class CrimeRig : Rig
        {
            private sealed class Walker
            {
                public NoiseListener Listener;
                public Vector3 Target;
                public bool Standing;
            }

            private sealed class Talker
            {
                public NoiseEmitter Emitter;
                public float StopAt;
                public bool Playing;
            }

            private readonly List<Walker> _walkers = new();
            private readonly List<Talker> _talkers = new();
            private NoiseEmitter _walk, _run, _door, _glass, _shot;
            private float _nextNoise;

            public override string Name => "CrimeGame";

            public override void Start()
            {
                for (int i = 0; i < 50; i++)
                {
                    float interval = Range(0.1f, 0.2f);
                    var walker = new Walker { Standing = i >= 40 };
                    Vector3 spot = RandomPoint(false);
                    walker.Listener = NewListener($"Guard {i}", spot, interval);
                    walker.Target = RandomPoint(false);
                    _walkers.Add(walker);
                }

                _walk = NewEmitter("walk", Walk);
                _run = NewEmitter("run", Run);
                _door = NewEmitter("door", DoorClose);
                _glass = NewEmitter("glass", Glass);
                _shot = NewEmitter("shot", Gunshot);
                for (int i = 0; i < 6; i++)
                    _talkers.Add(new Talker { Emitter = NewEmitter($"voice {i}", Voice) });
                _nextNoise = T0;
            }

            private Vector3 RandomPoint(bool allowStreet)
            {
                if (allowStreet && Next() < 0.2f)
                {
                    Vector3 street = Block.StreetPoints[Rng.Next(Block.StreetPoints.Count)];
                    return street + new Vector3(Range(-8f, 8f), 0f, Range(-1f, 1f));
                }

                Vector3 room = Block.RoomPoints[Rng.Next(Block.RoomPoints.Count)];
                return room + new Vector3(Range(-1.5f, 1.5f), 0f, Range(-1.5f, 1.5f));
            }

            public override void Game(float now, float dt)
            {
                foreach (Walker w in _walkers)
                {
                    if (w.Standing)
                        continue;
                    Transform t = w.Listener.transform;
                    Vector3 to = w.Target - t.position;
                    float step = 1.2f * dt;
                    if (to.magnitude <= step)
                    {
                        t.position = w.Target;
                        w.Target = RandomPoint(false);
                    }
                    else
                    {
                        t.position += to.normalized * step;
                    }
                }

                // 20 noises per second, exponential gaps: walk 50 %, run 20 %, door close 10 %, voice 10 %, glass 5 %, gunshot 5 %.
                while (now >= _nextNoise)
                {
                    _nextNoise += -Mathf.Log(Mathf.Max(0.0001f, 1f - Next())) / 20f;
                    Vector3 spot = RandomPoint(true);
                    float kind = Next();
                    if (kind < 0.5f)
                        Emit(_walk, Walk, spot);
                    else if (kind < 0.7f)
                        Emit(_run, Run, spot);
                    else if (kind < 0.8f)
                        Emit(_door, DoorClose, spot);
                    else if (kind < 0.9f)
                        StartVoice(now, spot);
                    else if (kind < 0.95f)
                        Emit(_glass, Glass, spot);
                    else
                        Emit(_shot, Gunshot, spot);
                }

                foreach (Talker talker in _talkers)
                {
                    if (!talker.Playing)
                        continue;
                    if (now >= talker.StopAt)
                    {
                        Stop(talker.Emitter);
                        talker.Playing = false;
                        continue;
                    }

                    Push(talker.Emitter, Voice.LevelDb + Range(-3f, 3f));
                }

                Doors(now, false);
            }

            private void StartVoice(float now, Vector3 spot)
            {
                foreach (Talker talker in _talkers)
                {
                    if (talker.Playing)
                        continue;
                    talker.Emitter.transform.position = spot;
                    long t = Stopwatch.GetTimestamp();
                    talker.Emitter.StartContinuous();
                    long spent = Stopwatch.GetTimestamp() - t;
                    EmitTicks += spent;
                    ApiTicks += spent;
                    EmitsThisFrame++;
                    talker.Playing = true;
                    talker.StopAt = now + Range(0.5f, 1.5f);
                    return;
                }
            }

            public override void Dispose()
            {
                foreach (Talker talker in _talkers)
                    talker.Emitter.StopContinuous();
                base.Dispose();
            }
        }

        // ---- run ------------------------------------------------------------------------------------------------------------------------

        private struct FrameStats
        {
            public float Total, Collect, Game, Emit, Sampling, Tick;
            public float TickObstacles, TickFields, TickEvents, TickOther, TickBatch;
            public long Gc;
            public int Emits, Fills, Stamps, Events, Heard, Samples;
            public float WorkerMs;
        }

        private sealed class RunResult
        {
            public FrameStats[] Frames = new FrameStats[MeasuredFrames];
            public float Avg(Func<FrameStats, float> f)
            {
                double sum = 0;
                foreach (FrameStats s in Frames)
                    sum += f(s);
                return (float)(sum / Frames.Length);
            }

            public float Max(Func<FrameStats, float> f)
            {
                float max = float.MinValue;
                foreach (FrameStats s in Frames)
                    max = Mathf.Max(max, f(s));
                return max;
            }

            public float P99(Func<FrameStats, float> f)
            {
                var values = new float[Frames.Length];
                for (int i = 0; i < values.Length; i++)
                    values[i] = f(Frames[i]);
                Array.Sort(values);
                return values[(int)(values.Length * 0.99f)];
            }
        }

        private static int SamplesTaken(List<NoiseListener> listeners)
        {
            int sum = 0;
            for (int i = 0; i < listeners.Count; i++)
                sum += listeners[i].SamplesTaken;
            return sum;
        }

        private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        /// <summary>The batched-sampling settings a scenario runs with: Auto is off below 4 listeners, so co-op (2 listeners) runs it once.</summary>
        private static string[] BatchModes(bool crime) => crime ? new[] { "Off", "Auto" } : new[] { "Auto" };

        private void ConfigureBatching(string mode) =>
            World.BatchedSampling = mode == "Off" ? BatchedSamplingMode.Off : mode == "On" ? BatchedSamplingMode.On : BatchedSamplingMode.Auto;

        /// <summary>What the world's Update does at the start of a frame (collects the batched sampling job of the frame before).</summary>
        private void BeginFrame() => World.CollectBatchedSamples();

        private RunResult RunScenario(Block block, bool crime, bool immediate, string batchMode, int frames, bool measure)
        {
            World.ClearEvents();
            World.CompleteAllFills();
            World.ListenerFields = ListenerFieldsMode.Auto;
            World.StopAtListeners = true;
            World.Mode = immediate ? HearingWorld.FillMode.Immediate : HearingWorld.FillMode.Scheduled;
            ConfigureBatching(batchMode);

            double prepSum = 0, schedSum = 0, schedMax = 0, prepMax = 0;
            Rig rig = crime ? new CrimeRig() : new CoopRig();
            rig.Rng = new System.Random(ScenarioSeed);
            rig.T0 = World.Now;
            rig.Block = block;
            rig.World = World;
            var profiles = new List<NoiseProfile>();
            NoiseProfile Make(HearingPresets.ProfilePreset preset)
            {
                NoiseProfile profile = preset.Create();
                profiles.Add(profile);
                return profile;
            }

            rig.Walk = Make(HearingPresets.Walk);
            rig.Run = Make(HearingPresets.Run);
            rig.Jump = Make(HearingPresets.JumpLanding);
            rig.Thrown = Make(HearingPresets.ThrownImpact);
            rig.DoorClose = Make(HearingPresets.DoorClose);
            rig.DoorSlam = Make(HearingPresets.DoorSlam);
            rig.Glass = Make(HearingPresets.GlassBreak);
            rig.Gunshot = Make(HearingPresets.Gunshot);
            rig.Voice = Make(HearingPresets.Voice);
            rig.Generator = Make(HearingPresets.Generator);
            rig.Start();

            var result = new RunResult();
            System.Threading.ThreadPriority oldPriority = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Highest; // fewer pre-emptions of the measuring thread
            // Mono does not implement GC.GetAllocatedBytesForCurrentThread: the profiler's counter gives the managed bytes allocated so far in this editor frame.
            ProfilerRecorder gcRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long frameTicks = (long)(Stopwatch.Frequency * (double)FrameSeconds);
            int total = WarmUpFrames + frames;
            double toMs = 1000.0 / Stopwatch.Frequency;
            try
            {
                for (int frame = 0; frame < total; frame++)
                {
                    long frameStart = Stopwatch.GetTimestamp();
                    rig.EmitsThisFrame = 0;
                    rig.EmitTicks = 0;
                    rig.ApiTicks = 0;
                    int fills0 = World.EmitterFillsStarted + World.ListenerFillsStarted;
                    int stamps0 = World.StampsScheduled;
                    double worker0 = World.ImmediateWorkerMs;
                    int samples0 = SamplesTaken(rig.Listeners);
                    long gc0 = gcRecorder.CurrentValue;

                    World.AdvanceManualTime(FrameSeconds);
                    long t0 = Stopwatch.GetTimestamp();
                    BeginFrame();
                    long t1 = Stopwatch.GetTimestamp();
                    rig.Game(World.Now, FrameSeconds);
                    long t2 = Stopwatch.GetTimestamp();
                    foreach (NoiseListener listener in rig.Listeners)
                        listener.UpdateSampling();
                    long t3 = Stopwatch.GetTimestamp();
                    World.Tick();
                    long t4 = Stopwatch.GetTimestamp();

                    long gc1 = gcRecorder.CurrentValue;
                    if (frame >= WarmUpFrames)
                    {
                        int heard = 0;
                        foreach (NoiseListener listener in rig.Listeners)
                            heard += listener.Heard.Count;
                        HearingWorld.TickTimes tick = World.LastTick;
                        prepSum += World.LastBatchPrepMs; schedSum += World.LastBatchScheduleMs; schedMax = System.Math.Max(schedMax, World.LastBatchScheduleMs); prepMax = System.Math.Max(prepMax, World.LastBatchPrepMs);
                        result.Frames[frame - WarmUpFrames] = new FrameStats
                        {
                            Total = (float)((t1 - t0 + rig.ApiTicks + t3 - t2 + t4 - t3) * toMs), // the game's own movement (t2 - t1 less the API calls) is not hearing work
                            Collect = (float)((t1 - t0) * toMs),
                            Game = (float)(rig.ApiTicks * toMs),
                            Emit = (float)(rig.EmitTicks * toMs),
                            Sampling = (float)((t3 - t2) * toMs),
                            Tick = (float)((t4 - t3) * toMs),
                            TickObstacles = (float)tick.ObstaclesMs,
                            TickFields = (float)tick.ListenerFieldsMs,
                            TickEvents = (float)tick.EventsMs,
                            TickOther = (float)tick.OtherMs,
                            TickBatch = (float)tick.SampleMs,
                            Gc = gc1 - gc0,
                            Emits = rig.EmitsThisFrame,
                            Fills = World.EmitterFillsStarted + World.ListenerFillsStarted - fills0,
                            Stamps = World.StampsScheduled - stamps0,
                            Events = World.ActiveEvents.Count,
                            Heard = heard,
                            Samples = SamplesTaken(rig.Listeners) - samples0,
                            WorkerMs = (float)(World.ImmediateWorkerMs - worker0),
                        };
                    }

                    if (!immediate)
                    {
                        while (Stopwatch.GetTimestamp() < frameStart + frameTicks)
                            Thread.Yield();
                    }
                }
            }
            finally
            {
                if (measure && !immediate)
                    UnityEngine.Debug.Log($"BATCHSPLIT {(crime ? "crime" : "coop")} mode {batchMode}: prep avg {prepSum / 600:F4} max {prepMax:F3}, handover avg {schedSum / 600:F4} max {schedMax:F3}");
                gcRecorder.Dispose();
                Thread.CurrentThread.Priority = oldPriority;
                World.CompleteObstacleUpdates();
                World.CompleteAllFills();
                rig.Dispose();
                World.ClearEvents();
                World.Tick();
                World.CompleteObstacleUpdates();
                foreach (NoiseProfile profile in profiles)
                    Object.DestroyImmediate(profile);
            }

            return result;
        }

        private void AddScenarioRows(Block block, string label, float cellSize, int subdivisions)
        {
            bool crime = label == "CrimeGame";
            foreach (string mode in BatchModes(crime))
            {
                RunResult scheduled = RunScenario(block, crime, false, mode, MeasuredFrames, true);
                RunResult immediate = RunScenario(block, crime, true, mode, MeasuredFrames, true);

                float estAvg = immediate.Avg(f => f.Total) - scheduled.Avg(f => f.Total);
                float estMax = 0f;
                for (int i = 0; i < MeasuredFrames; i++)
                    estMax = Mathf.Max(estMax, immediate.Frames[i].Total - scheduled.Frames[i].Total);

                string res = $"{cellSize} m / {cellSize / subdivisions:0.###} m";
                float stampsPerSecond = scheduled.Avg(f => f.Stamps) * 60f;
                ScenarioReport.AppendLine($"| {label} | {res} | {mode} | {scheduled.Avg(f => f.Total):F3} | {scheduled.P99(f => f.Total):F3} | {scheduled.Max(f => f.Total):F3} | " +
                                          $"{Mathf.Max(0f, estAvg):F3} / {estMax:F3} | {immediate.Avg(f => f.WorkerMs):F3} / {immediate.Max(f => f.WorkerMs):F3} | " +
                                          $"{scheduled.Avg(f => f.Gc):F0} / {scheduled.Max(f => f.Gc):F0} | {scheduled.Avg(f => f.Fills):F2} | " +
                                          $"{scheduled.Avg(f => f.Events):F1} / {scheduled.Max(f => f.Events):F0} | {scheduled.Avg(f => f.Heard):F1} | {scheduled.Avg(f => f.Emits):F2} | {stampsPerSecond:F2} |");

                AverageReport.AppendLine($"| {label} | {res} | {mode} | {scheduled.Avg(f => f.Collect):F3} | {scheduled.Avg(f => f.Game):F3} ({scheduled.Avg(f => f.Emit):F3}) | {scheduled.Avg(f => f.Sampling):F3} | " +
                                         $"{scheduled.Avg(f => f.Tick):F3} | {scheduled.Avg(f => f.TickObstacles):F3} | {scheduled.Avg(f => f.TickFields):F3} | {scheduled.Avg(f => f.TickEvents):F3} | {scheduled.Avg(f => f.TickOther):F3} | " +
                                         $"{scheduled.Avg(f => f.TickBatch):F3} | {scheduled.Avg(f => f.Samples):F2} | {scheduled.Avg(f => f.Fills):F2} | {stampsPerSecond:F2} |");

                var order = new List<int>();
                for (int i = 0; i < MeasuredFrames; i++)
                    order.Add(i);
                order.Sort((a, b) => scheduled.Frames[b].Total.CompareTo(scheduled.Frames[a].Total));
                for (int rank = 0; rank < 3; rank++)
                {
                    int i = order[rank];
                    FrameStats f = scheduled.Frames[i];
                    WorstReport.AppendLine($"| {label} | {res} | {mode} | {rank + 1} | {i} | {f.Total:F3} | {f.Collect:F3} | {f.Game:F3} ({f.Emit:F3}) | {f.Sampling:F3} | {f.Tick:F3} | " +
                                           $"{f.TickObstacles:F3} | {f.TickFields:F3} | {f.TickEvents:F3} | {f.TickOther:F3} | {f.TickBatch:F3} | {f.Emits} | {f.Fills} | {f.Stamps} | {f.Events} |");
                }

                Assert.That(scheduled.Avg(f => f.Events), Is.GreaterThan(1f), "the scenario made noises");
            }
        }

        [TestCase(1f, 5)]
        [TestCase(0.5f, 5)]
        public void Scenarios_CoopAndCrimeGame(float cellSize, int subdivisions)
        {
            Block block = BuildScenarioBlock(cellSize, subdivisions);
            World.MakeCurrent();
            World.SetManualTime(0f);
            World.AmbientDb = HearingPresets.QuietHouseAmbientDb;

            // Warm up Burst, the pools and the allocator with a throw-away run of each scenario.
            RunScenario(block, false, true, "Auto", 120, false);
            RunScenario(block, true, true, "Auto", 120, false);

            AddScenarioRows(block, "Co-op", cellSize, subdivisions);
            AddScenarioRows(block, "CrimeGame", cellSize, subdivisions);
        }
    }
}
