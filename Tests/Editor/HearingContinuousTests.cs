using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Phase 2 of the hearing module (design 6.4): continuous noises are refilled into a second field and swapped in when the job is
    /// done, listeners keep the old field meanwhile, the perceived position follows the field version, and fills come from pools.
    /// Runs in the test house (1 m cells) on the manual clock; scheduled fills are held back with <see cref="HearingWorld.FillDependency"/>.
    /// </summary>
    public sealed class HearingContinuousTests : HearingTestBase
    {
        private const float Threshold = 20f;
        private HearingTestHouse _house;

        [SetUp]
        public void BuildAndBake()
        {
            _house = BuildHouse(Vector3.zero);
            BakeAndLoad(new[] { _house.Volume }, 1f, 5, Threshold);
        }

        [TearDown]
        public void OpenTheGate()
        {
            Interlocked.Exchange(ref GateJob.Open, 1);
            if (World != null)
                World.FillDependency = default;
        }

        private Vector3 P(string name) => _house.Points[name];

        private NoiseProfile Continuous(float level, float release = 0f)
        {
            NoiseProfile profile = Own(NoiseProfile.Create(level, 200f, 1f, 0.5f));
            profile.Mode = NoiseMode.Continuous;
            profile.Envelope = new AnimationCurve(new Keyframe(0f, 1f));
            profile.ReleaseSeconds = release;
            profile.PropagationSpeed = 0f;
            return profile;
        }

        private static bool Hears(NoiseListener listener, out HeardNoise heard)
        {
            listener.Refresh();
            heard = listener.Heard.Count > 0 ? listener.Heard[0] : default;
            return listener.Heard.Count > 0;
        }

        private static bool Hears(NoiseListener listener) => Hears(listener, out _);

        private static float Flat(Vector3 v) => new Vector2(v.x, v.z).magnitude;

        /// <summary>Holds every scheduled fill back until <see cref="GateJob.Open"/> is set.</summary>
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

        /// <summary>Ticks (never blocking) until the event's field has this version.</summary>
        private void TickUntilVersion(NoiseEvent noise, int version)
        {
            var wait = Stopwatch.StartNew();
            while (noise.FieldVersion < version && wait.ElapsedMilliseconds < 8000)
            {
                World.Tick();
                Thread.Sleep(1);
            }

            Assert.That(noise.FieldVersion, Is.GreaterThanOrEqualTo(version), "the refill was never swapped in");
        }

        private void TickUntilGone(NoiseEvent noise)
        {
            var wait = Stopwatch.StartNew();
            while (World.IsActive(noise.Id) && wait.ElapsedMilliseconds < 8000)
            {
                World.Tick();
                Thread.Sleep(1);
            }

            Assert.That(World.IsActive(noise.Id), Is.False, "the event never ended");
        }

        // ---- refill ------------------------------------------------------------------------------------------------------------

        [Test]
        public void MovedIntoAnotherRoom_IsHeardThereAfterTick_AndTheOldRoomFadesPerPath()
        {
            NoiseListener inA = AddListener(P("A far"), Threshold);
            NoiseListener inB = AddListener(P("B"), Threshold);
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            Assert.That(noise.FieldVersion, Is.EqualTo(1), "the first fill is version 1");
            Assert.That(Hears(inA, out HeardNoise a0));
            Assert.That(Hears(inB, out HeardNoise b0), "heard in room B through the doorway");
            Assert.That(b0.SourceInPlainLine, Is.False);
            Vector3 oldField = noise.FieldPosition;

            World.MoveContinuous(noise, P("B") + Feet);
            Assert.That(noise.NeedsRefill);
            Assert.That(noise.FieldVersion, Is.EqualTo(1), "nothing changes before the world ticks");
            Assert.That(Hears(inB, out HeardNoise beforeTick));
            Assert.That(beforeTick.LevelDb, Is.EqualTo(b0.LevelDb).Within(0.001f), "still the old field");
            Assert.That(beforeTick.ExactPosition, Is.EqualTo(oldField), "the exact position is the field's, not the live one");
            Assert.That(noise.Position, Is.EqualTo(P("B") + Feet), "the live position is ahead");

            World.Tick(); // Immediate: the refill runs and is swapped in right here
            Assert.That(noise.NeedsRefill, Is.False);
            Assert.That(noise.IsRefilling, Is.False);
            Assert.That(noise.FieldVersion, Is.EqualTo(2));
            Assert.That(Vector3.Distance(noise.FieldPosition, P("B") + Feet), Is.LessThan(0.001f));

            Assert.That(Hears(inB, out HeardNoise b1), "heard in the new room");
            Assert.That(b1.LevelDb, Is.GreaterThan(b0.LevelDb + 10f), "next to the source now");
            Assert.That(b1.SourceInPlainLine, Is.True, "the perceived position was walked again for the new field version");
            Assert.That(Vector3.Distance(b1.PerceivedPosition, b1.ExactPosition), Is.LessThan(0.01f));
            Assert.That(Vector3.Distance(b1.ExactPosition, noise.FieldPosition), Is.LessThan(0.001f));

            Assert.That(Hears(inA, out HeardNoise a1), "the old room still hears it, through the doorway");
            Assert.That(a1.LevelDb, Is.LessThan(a0.LevelDb - 5f), "level follows the new path");
            Assert.That(a1.SourceInPlainLine, Is.False);
            Assert.That(Flat(a1.PerceivedPosition - P("Doorway A-B")), Is.LessThan(2f), $"perceived {a1.PerceivedPosition}");
            Assert.That(a1.PathLength, Is.GreaterThan(a0.PathLength + 3f));
        }

        [Test]
        public void PulsesAreNeverRefilled_AndKeepVersionOne()
        {
            NoiseListener listener = AddListener(P("B"), Threshold);
            NoiseEvent pulse = World.Emit(P("A") + Feet, 70f, 60f, 5f);
            for (int i = 0; i < 3; i++)
                World.Tick();
            Assert.That(pulse.FieldVersion, Is.EqualTo(1));
            Assert.That(pulse.FillsStarted, Is.EqualTo(1));
            Assert.That(Hears(listener));
        }

        [Test]
        public void Tick_WithNothingChanged_DoesNotRefill_AndANoisierListenerSleepingDoesNot()
        {
            NoiseListener listener = AddListener(P("B"), Threshold);
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            World.MoveContinuous(noise, P("A") + Feet + new Vector3(0.01f, 0f, 0f)); // same cell
            for (int i = 0; i < 3; i++)
                World.Tick();
            Assert.That(noise.FillsStarted, Is.EqualTo(1));
            Assert.That(noise.NeedsRefill, Is.False);

            listener.State = SenseState.Asleep; // the threshold went up: the field is big enough, no refill
            World.Tick();
            Assert.That(noise.FillsStarted, Is.EqualTo(1));
        }

        [Test]
        public void SetLevelAboveTheSizedLevel_RefillsAndReachesFarther()
        {
            NoiseListener far = AddListener(P("A far"), Threshold); // 13 m straight from the source in B, a bit more through the doorway
            NoiseEvent noise = World.EmitContinuous(P("B") + Feet, Continuous(40f));
            Assert.That(noise.FieldSizedDb, Is.EqualTo(40f));
            Assert.That(Hears(far), Is.False, "40 dB over 13 m is below the threshold");

            World.SetLevel(noise, 70f);
            Assert.That(noise.NeedsRefill);
            Assert.That(Hears(far), Is.False, "the level would carry, but the old field stops short of the listener");

            World.Tick();
            Assert.That(noise.FieldVersion, Is.EqualTo(2));
            Assert.That(noise.FieldSizedDb, Is.EqualTo(70f));
            Assert.That(noise.NeedsRefill, Is.False);
            Assert.That(Hears(far, out HeardNoise heard), "the refilled field reaches the listener");
            Assert.That(heard.LevelDb, Is.InRange(35f, 70f - 20f * Mathf.Log10(13f)));

            World.SetLevel(noise, 60f); // quieter than the sized level: no refill
            World.Tick();
            Assert.That(noise.FieldVersion, Is.EqualTo(2));
        }

        [Test]
        public void ListenerWakingUp_RefillsForTheLowerThreshold()
        {
            NoiseListener sleeper = AddListener(P("A far"), Threshold);
            sleeper.AsleepExtraDb = 20f; // the test's own numbers; the component default is 30
            sleeper.State = SenseState.Asleep; // effective threshold 40
            NoiseEvent noise = World.EmitContinuous(P("B") + Feet, Continuous(60f));
            Assert.That(noise.FieldThresholdDb, Is.EqualTo(40f), "sized for what the only listener can hear");
            Assert.That(Hears(sleeper), Is.False);

            sleeper.State = SenseState.Awake;
            Assert.That(Hears(sleeper), Is.False, "awake, but the field was sized for the sleeping threshold and does not reach it");
            World.Tick();
            Assert.That(noise.FieldVersion, Is.EqualTo(2), "a listener woke up below the sized threshold: refilled");
            Assert.That(noise.FieldThresholdDb, Is.EqualTo(Threshold));
            Assert.That(Hears(sleeper, out HeardNoise heard));
            Assert.That(heard.LevelDb, Is.GreaterThan(Threshold));

            World.Tick();
            Assert.That(noise.FillsStarted, Is.EqualTo(2), "once is enough");
        }

        [Test]
        public void ADeafListener_DoesNotSizeTheFill_UntilItCanHear()
        {
            NoiseListener sensitive = AddListener(P("A far"), 0f);
            sensitive.State = SenseState.Deaf;
            NoiseListener normal = AddListener(P("B"), Threshold);
            NoiseEvent noise = World.EmitContinuous(P("B") + Feet, Continuous(60f));
            Assert.That(noise.FieldThresholdDb, Is.EqualTo(Threshold), "a deaf listener does not make the fill bigger");

            World.Tick();
            Assert.That(noise.FillsStarted, Is.EqualTo(1));

            sensitive.State = SenseState.Awake;
            World.Tick();
            Assert.That(noise.FillsStarted, Is.EqualTo(2), "the sensitive ear can hear now: refilled for 0 dB");
            Assert.That(noise.FieldThresholdDb, Is.EqualTo(0f));
            Assert.That(normal.EffectiveThresholdDb, Is.EqualTo(Threshold));
        }

        // ---- double buffering ------------------------------------------------------------------------------------------------------

        [Test]
        public void RefillHeldBack_ListenersKeepHearingTheOldField_AndNothingBlocks()
        {
            NoiseListener inA = AddListener(P("A far"), Threshold);
            NoiseListener inB = AddListener(P("B"), Threshold);
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            Assert.That(Hears(inB, out HeardNoise before));
            Vector3 oldField = noise.FieldPosition;
            World.Mode = HearingWorld.FillMode.Scheduled;

            // Warm up scheduling and sampling once (first scheduled job pays one-time JIT / Burst setup).
            World.MoveContinuous(noise, P("B") + Feet);
            World.Tick();
            TickUntilVersion(noise, 2);
            World.MoveContinuous(noise, P("A") + Feet);
            World.Tick();
            TickUntilVersion(noise, 3);
            Assert.That(Hears(inB, out before));
            oldField = noise.FieldPosition;
            int version = noise.FieldVersion;

            CloseTheGate();
            double ms;
            try
            {
                World.MoveContinuous(noise, P("B") + Feet);
                var timer = Stopwatch.StartNew();
                World.Tick();
                bool heardB = Hears(inB, out HeardNoise during);
                bool heardA = Hears(inA);
                World.Tick();
                ms = timer.Elapsed.TotalMilliseconds;

                Assert.That(noise.IsRefilling, "the refill is held back");
                Assert.That(noise.FieldVersion, Is.EqualTo(version), "not swapped yet");
                Assert.That(noise.FieldPosition, Is.EqualTo(oldField));
                Assert.That(heardB && heardA, "listeners keep hearing the old field");
                Assert.That(during.LevelDb, Is.EqualTo(before.LevelDb).Within(0.001f));
                Assert.That(ms, Is.LessThan(500.0), "tick + two samples must not wait for the held job (the gate holds for up to 5 s)");
                Assert.That(noise.FillsStarted, Is.EqualTo(4), "first fill + three refills; the second tick started no other one");
            }
            finally
            {
                OpenTheGateNow();
            }

            TickUntilVersion(noise, version + 1);
            Assert.That(Vector3.Distance(noise.FieldPosition, P("B") + Feet), Is.LessThan(0.001f));
            Assert.That(Hears(inB, out HeardNoise after));
            Assert.That(after.LevelDb, Is.GreaterThan(before.LevelDb + 10f));
        }

        [Test]
        public void AtMostOneRefillInFlight_AndARefillFollowsWhenItMovedAgainMeanwhile()
        {
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            World.Mode = HearingWorld.FillMode.Scheduled;
            CloseTheGate();
            try
            {
                World.MoveContinuous(noise, P("B") + Feet);
                World.Tick();
                Assert.That(noise.FillsStarted, Is.EqualTo(2));
                Assert.That(noise.IsRefilling);

                World.MoveContinuous(noise, P("C") + Feet);
                for (int i = 0; i < 4; i++)
                    World.Tick();
                Assert.That(noise.FillsStarted, Is.EqualTo(2), "one refill in flight at most");
                Assert.That(noise.NeedsRefill, "it moved again meanwhile: remembered");
                Assert.That(noise.FieldVersion, Is.EqualTo(1));
            }
            finally
            {
                OpenTheGateNow();
            }

            TickUntilVersion(noise, 2);
            Assert.That(Vector3.Distance(noise.FieldPosition, P("B") + Feet), Is.LessThan(0.001f), "the first refill is what got swapped in");
            Assert.That(noise.FillsStarted, Is.EqualTo(3), "after the swap the refill for the newer position started");
            TickUntilVersion(noise, 3);
            Assert.That(Vector3.Distance(noise.FieldPosition, P("C") + Feet), Is.LessThan(0.001f));
            World.Tick();
            Assert.That(noise.FillsStarted, Is.EqualTo(3));
            Assert.That(noise.NeedsRefill, Is.False);
        }

        [Test]
        public void ExactPositionAndWavePath_UseTheFieldPosition_UntilTheRefillIsIn()
        {
            NoiseListener listener = AddListener(P("B"), Threshold);
            NoiseProfile profile = Continuous(70f);
            profile.PropagationSpeed = 10f;
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, profile);
            World.SetManualTime(5f);
            Assert.That(Hears(listener, out HeardNoise heard));
            Assert.That(heard.ExactPosition, Is.EqualTo(noise.FieldPosition));
            Assert.That(heard.ArrivalTime, Is.EqualTo(noise.StartTime + heard.PathLength / 10f).Within(0.001f));

            World.MoveContinuous(noise, P("A") + Feet + new Vector3(3f, 0f, 0f));
            Assert.That(Hears(listener, out HeardNoise between));
            Assert.That(between.ExactPosition, Is.EqualTo(heard.ExactPosition), "between refills the field position is reported");
            Assert.That(between.PathLength, Is.EqualTo(heard.PathLength).Within(0.001f));
            Assert.That(between.StraightLineDb, Is.EqualTo(heard.StraightLineDb).Within(0.001f));
            Assert.That(noise.Position, Is.Not.EqualTo(noise.FieldPosition));

            World.Tick();
            Assert.That(Hears(listener, out HeardNoise after));
            Assert.That(after.ExactPosition, Is.EqualTo(noise.Position), "refilled: the field is where the source is");
            Assert.That(after.PathLength, Is.LessThan(heard.PathLength), "3 m nearer the doorway");
        }

        [Test]
        public void RequestRefillTouching_MarksOnlyContinuousEventsWhoseBricksOverlap()
        {
            AddListener(P("B"), Threshold);
            NoiseEvent continuous = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            NoiseEvent pulse = World.Emit(P("A") + Feet, 70f, 60f, 5f);
            Assert.That(pulse.IsComplete);

            Assert.That(World.RequestRefillTouching(new int3(500), new int3(600)), Is.Zero, "far from every reached brick");
            Assert.That(continuous.NeedsRefill, Is.False);

            int3 brick = continuous.ReachedMin;
            Assert.That(World.RequestRefillTouching(brick, brick), Is.EqualTo(1), "the continuous event only");
            Assert.That(continuous.NeedsRefill);
            Assert.That(pulse.NeedsRefill, Is.False);

            World.Tick();
            Assert.That(continuous.FieldVersion, Is.EqualTo(2));
            Assert.That(pulse.FieldVersion, Is.EqualTo(1));
        }

        [Test]
        public void RequestRefillTouching_MarksAnEventWithARefillInFlight()
        {
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            World.Mode = HearingWorld.FillMode.Scheduled;
            CloseTheGate();
            try
            {
                World.MoveContinuous(noise, P("B") + Feet);
                World.Tick();
                Assert.That(noise.IsRefilling);
                Assert.That(World.RequestRefillTouching(new int3(500), new int3(600)), Is.EqualTo(1),
                    "the fill in flight started before the change: refill again after the swap");
            }
            finally
            {
                OpenTheGateNow();
            }

            TickUntilVersion(noise, 3);
        }

        // ---- review findings ---------------------------------------------------------------------------------------------------

        [Test]
        public void PerceivedPosition_FollowsTheListenerIntoAnotherRoom_WithoutARefill()
        {
            NoiseListener listener = AddListener(P("A far"), Threshold);
            NoiseEvent noise = World.EmitContinuous(P("C") + Feet, Continuous(95f));
            Assert.That(Hears(listener, out HeardNoise inA), "heard in room A");
            Assert.That(inA.SourceInPlainLine, Is.False);

            listener.transform.position = P("B");
            Assert.That(Hears(listener, out HeardNoise inB), "heard in room B");
            Assert.That(noise.FieldVersion, Is.EqualTo(1), "no refill happened");
            Assert.That(Vector3.Distance(inA.PerceivedPosition, inB.PerceivedPosition), Is.GreaterThan(2f),
                $"the perceived position was recomputed for the new room: A {inA.PerceivedPosition}, B {inB.PerceivedPosition}");
            Assert.That(Flat(inB.PerceivedPosition - P("Doorway A-B")), Is.GreaterThan(Flat(inA.PerceivedPosition - P("Doorway A-B"))),
                "in room B the doorway to A is no longer where the noise seems to come from");

            listener.transform.position = P("A far");
            Assert.That(Hears(listener, out HeardNoise backInA));
            Assert.That(Vector3.Distance(backInA.PerceivedPosition, inA.PerceivedPosition), Is.LessThan(0.01f));
        }

        [Test]
        public void WakeUpCheck_RunsOnceForAListenerThatCannotHearTheEvent_NotEveryTick()
        {
            Faction guards = Own(ScriptableObject.CreateInstance<Faction>());
            NoiseListener sensitive = AddListener(P("A far"), 0f);
            sensitive.IgnoreFaction(guards);
            AddListener(P("B"), Threshold);
            NoiseEvent noise = World.EmitContinuous(P("B") + Feet, Continuous(60f), faction: guards);
            Assert.That(noise.FieldThresholdDb, Is.EqualTo(Threshold), "the faction-ignoring ear does not size the fill");

            for (int i = 0; i < 10; i++)
                World.Tick();
            Assert.That(World.EligibilityChecks, Is.LessThanOrEqualTo(1), "nothing changed: no per-frame re-evaluation");
            Assert.That(noise.FillsStarted, Is.EqualTo(1));

            int before = World.EligibilityChecks;
            sensitive.ThresholdDb = 1f; // a listener changed: looked at once more
            for (int i = 0; i < 10; i++)
                World.Tick();
            Assert.That(World.EligibilityChecks, Is.EqualTo(before + 1));
            Assert.That(noise.FillsStarted, Is.EqualTo(1), "it still cannot hear this faction");

            sensitive.StopIgnoringFaction(guards);
            World.Tick();
            Assert.That(noise.FillsStarted, Is.EqualTo(2), "now it can: refilled for its threshold");
            Assert.That(noise.FieldThresholdDb, Is.EqualTo(1f));
        }

        [Test]
        public void AdHocEmit_ClampsTheDurationLikeAProfile()
        {
            NoiseListener listener = AddListener(P("A far"), Threshold);
            NoiseEvent noise = World.Emit(P("A") + Feet, 70f, 60f, 0f);
            Assert.That(noise, Is.Not.Null);
            Assert.That(noise.EnvelopeSeconds, Is.EqualTo(0.05f));
            Assert.That(Hears(listener), "a zero duration is no longer a silent noise");

            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.IsActive(noise.Id), Is.False);
            Assert.That(World.Emit(P("A") + Feet, 70f, 60f, -3f).EnvelopeSeconds, Is.EqualTo(0.05f));
        }

        [Test]
        public void EnvelopeTables_OfDestroyedProfiles_ArePruned_AndUnusedOnesStayWhileUsed()
        {
            AddListener(P("B"), Threshold);
            NoiseProfile pulse = NoiseProfile.Create(70f, 60f, 0.2f, 0.5f);
            Assert.That(World.Emit(P("A") + Feet, pulse), Is.Not.Null);
            Assert.That(World.EnvelopeTableCount, Is.EqualTo(1));

            Object.DestroyImmediate(pulse);
            World.Tick();
            Assert.That(World.EnvelopeTableCount, Is.EqualTo(1), "the event still plays: its table is kept");

            World.AdvanceManualTime(1f);
            World.Tick();
            Assert.That(World.ActiveEvents, Is.Empty);
            Assert.That(World.EnvelopeTableCount, Is.Zero, "the destroyed profile's table went with its last event");
        }

        [Test]
        public void ChangedCurve_GetsANewTable_AndPlayingEventsKeepTheOldOne()
        {
            AddListener(P("B"), Threshold);
            NoiseProfile profile = Continuous(70f);
            NoiseEvent first = World.EmitContinuous(P("A") + Feet, profile);
            long oldTable = first.EnvelopeTableAddress;
            float oldLen = first.EnvelopeSeconds;
            float oldGain = first.EnvelopeGainAt(0);

            profile.Envelope = new AnimationCurve(new Keyframe(0f, 0.25f), new Keyframe(2f, 1f));
            NoiseEvent second = World.EmitContinuous(P("A") + Feet, profile);
            Assert.That(second.EnvelopeTableAddress, Is.Not.EqualTo(oldTable), "a changed curve is a new table");
            Assert.That(World.EnvelopeTableCount, Is.EqualTo(2));
            Assert.That(first.EnvelopeGainAt(0), Is.EqualTo(oldGain), "the playing event still reads its own table");
            Assert.That(first.EnvelopeSeconds, Is.EqualTo(oldLen));
            Assert.That(second.EnvelopeGainAt(0), Is.EqualTo(0.25f));

            World.StopContinuous(first);
            World.AdvanceManualTime(1f);
            World.Tick();
            Assert.That(World.IsActive(first.Id), Is.False);
            Assert.That(World.EnvelopeTableCount, Is.EqualTo(1), "the replaced table is freed once its last event ended");
        }

        // ---- pools ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void Pool_200FootstepEmitsAfterWarmUp_AllocateNoNativeMemory()
        {
            World.ListenerFields = ListenerFieldsMode.Off; // per-event fields (listener fields: ListenerFieldTests)
            NoiseListener listener = AddListener(P("B"), Threshold);
            NoiseProfile footstep = Own(NoiseProfile.Create(55f, 40f, 0.3f, 0.5f));
            footstep.PropagationSpeed = 0f;
            Vector3[] spots = { P("A") + Feet, P("A far") + Feet, P("B") + Feet, P("Doorway A-B") };

            void Run(int emits)
            {
                for (int i = 0; i < emits; i++)
                {
                    Assert.That(World.Emit(spots[i % spots.Length], footstep), Is.Not.Null);
                    listener.Refresh();
                    World.AdvanceManualTime(0.1f);
                    World.Tick();
                }
            }

            Run(200); // warm-up: a few events live at once (0.3 s long, one every 0.1 s)
            int allocations = World.NativeAllocations;
            Assert.That(allocations, Is.GreaterThan(0));
            Run(200);
            Assert.That(World.NativeAllocations, Is.EqualTo(allocations), "emitting after warm-up must not allocate native memory");
            Assert.That(World.PooledFieldsInUse, Is.EqualTo(World.ActiveEvents.Count));
            Assert.That(World.PooledFieldsInUse, Is.LessThanOrEqualTo(5), "ended events give their field back");

            World.AdvanceManualTime(5f);
            World.Tick();
            Assert.That(World.ActiveEvents, Is.Empty);
            Assert.That(World.PooledFieldsInUse, Is.Zero, "everything went back to the pool");
            Assert.That(World.PooledFieldsFree, Is.GreaterThan(0));
        }

        [Test]
        public void Pool_RefillsReuseThePooledFieldOfTheSwappedOutOne()
        {
            AddListener(P("B"), Threshold);
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            Vector3[] spots = { P("B") + Feet, P("A") + Feet };
            for (int i = 0; i < 4; i++) // warm up both fields of the double buffer
            {
                World.MoveContinuous(noise, spots[i % 2]);
                World.Tick();
            }

            int allocations = World.NativeAllocations;
            for (int i = 0; i < 100; i++)
            {
                World.MoveContinuous(noise, spots[i % 2]);
                World.Tick();
            }

            Assert.That(noise.FieldVersion, Is.EqualTo(105));
            Assert.That(World.NativeAllocations, Is.EqualTo(allocations), "a refill swaps two pooled fields back and forth");
            Assert.That(World.PooledFieldsInUse, Is.EqualTo(1), "only the current field is out; the old one went back at every swap");
        }

        [Test]
        public void Pool_ClearEvents_GivesEverythingBack_EvenWithAFillInFlight()
        {
            World.Mode = HearingWorld.FillMode.Scheduled;
            CloseTheGate();
            NoiseEvent pulse = World.Emit(P("A") + Feet, 55f, 40f, 1f);
            Assert.That(pulse, Is.Not.Null);
            Assert.That(World.PooledFieldsInUse, Is.EqualTo(1));
            OpenTheGateNow();
            World.ClearEvents(); // waits for the job, then returns the buffers
            Assert.That(World.PooledFieldsInUse, Is.Zero);
            Assert.That(World.PooledFieldsFree, Is.EqualTo(1));
            Assert.That(World.IsActive(pulse.Id), Is.False);
        }

        [Test]
        public void EventEndingWhileItsFillRuns_IsReturnedOnlyAfterTheJob()
        {
            World.Mode = HearingWorld.FillMode.Scheduled;
            CloseTheGate();
            NoiseEvent pulse = World.Emit(P("A") + Feet, 55f, 40f, 0.1f);
            Assert.That(pulse, Is.Not.Null);
            World.AdvanceManualTime(1f); // far past its end

            double ms;
            var timer = Stopwatch.StartNew();
            World.Tick();
            ms = timer.Elapsed.TotalMilliseconds;
            Assert.That(ms, Is.LessThan(500.0), "tick does not wait for the running job");
            Assert.That(World.IsActive(pulse.Id), "kept until the job is done");
            Assert.That(pulse.IsComplete, Is.False);
            Assert.That(World.PooledFieldsInUse, Is.EqualTo(1), "its buffers are not returned while the job runs");

            OpenTheGateNow();
            TickUntilGone(pulse);
            Assert.That(World.PooledFieldsInUse, Is.Zero);
            Assert.That(World.PooledFieldsFree, Is.EqualTo(1));
        }

        [Test]
        public void ContinuousStoppedWhileARefillRuns_IsReturnedOnlyAfterTheRefillJob()
        {
            NoiseEvent noise = World.EmitContinuous(P("A") + Feet, Continuous(70f));
            World.Mode = HearingWorld.FillMode.Scheduled;
            CloseTheGate();
            World.MoveContinuous(noise, P("B") + Feet);
            World.Tick();
            Assert.That(noise.IsRefilling);
            Assert.That(World.PooledFieldsInUse, Is.EqualTo(2), "the current field and the one being filled");

            World.StopContinuous(noise);
            World.AdvanceManualTime(1f);
            World.Tick();
            Assert.That(World.IsActive(noise.Id), "the refill is still running");
            Assert.That(World.PooledFieldsInUse, Is.EqualTo(2));

            OpenTheGateNow();
            TickUntilGone(noise);
            Assert.That(World.PooledFieldsInUse, Is.Zero, "both fields went back");
            Assert.That(World.PooledFieldsFree, Is.EqualTo(2));
        }

        [Test]
        public void LoadingNoGrid_DisposesThePools()
        {
            World.EmitContinuous(P("A") + Feet, Continuous(70f));
            World.ClearEvents();
            Assert.That(World.PooledFieldsFree, Is.GreaterThan(0));
            World.LoadGrid(null);
            Assert.That(World.PooledFieldsFree, Is.Zero);
            Assert.That(World.NativeAllocations, Is.Zero);
            World.LoadGrid(Grid); // and it works again
            Assert.That(World.EmitContinuous(P("A") + Feet, Continuous(70f)), Is.Not.Null);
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
