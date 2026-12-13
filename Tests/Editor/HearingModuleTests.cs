using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// The hearing module on top of the grid: wave arrival, envelopes, continuous noises, masking, ambient floor, sense states,
    /// factions and categories, habituation, listener events, stimulus sinks and the emitter's Released event. Everything runs outdoors
    /// (a tiny volume far away) so sound travels in an exact straight line, on the world's manual clock (never real time).
    /// </summary>
    public sealed class HearingModuleTests : HearingTestBase
    {
        private const float Threshold = 20f;

        private static float Db(float level, float distance) => level - 20f * Mathf.Log10(Mathf.Max(1f, distance));

        [SetUp]
        public void OpenAir() => BakeOpenAir(Threshold);

        private void At(float seconds) => World.SetManualTime(seconds);

        /// <summary>A listener whose ear is exactly <paramref name="distance"/> metres along +x from the origin.</summary>
        private NoiseListener ListenerAt(float distance, float threshold = Threshold) =>
            AddListener(new Vector3(distance, -1.5f, 0f), threshold);

        private NoiseProfile Pulse(float level, float seconds = 1f, float speed = 0f)
        {
            NoiseProfile profile = Own(NoiseProfile.Create(level, 200f, seconds, 0.5f));
            profile.PropagationSpeed = speed;
            return profile;
        }

        /// <summary>A continuous profile with an attack of <paramref name="attack"/> seconds (0 = full level at once).</summary>
        private NoiseProfile Continuous(float level, float attack = 0f, float release = 0f, float speed = 0f)
        {
            NoiseProfile profile = Own(NoiseProfile.Create(level, 200f, 1f, 0.5f));
            profile.Mode = NoiseMode.Continuous;
            profile.Envelope = attack > 0f ? AnimationCurve.Linear(0f, 0f, attack, 1f) : new AnimationCurve(new Keyframe(0f, 1f));
            profile.ReleaseSeconds = release;
            profile.PropagationSpeed = speed;
            return profile;
        }

        private NoiseEmitter AddEmitter(Vector3 position, NoiseProfile profile, Faction faction = null)
        {
            var emitter = Own(new GameObject("Emitter (test)")).AddComponent<NoiseEmitter>();
            emitter.transform.position = position;
            emitter.Offset = Vector3.zero;
            emitter.Profile = profile;
            emitter.Faction = faction;
            return emitter;
        }

        private static bool Hears(NoiseListener listener, out HeardNoise heard)
        {
            listener.Refresh();
            heard = listener.Heard.Count > 0 ? listener.Heard[0] : default;
            return listener.Heard.Count > 0;
        }

        private static bool Hears(NoiseListener listener) => Hears(listener, out _);

        // ---- wave ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void Wave_ArrivesAfterDistanceOverSpeed_NearerListenerEarlier()
        {
            // 10 m/s: 5 m away at 0.5 s, 20 m away at 2 s. The pulse lasts 1 s at each ear.
            NoiseListener near = ListenerAt(5f);
            NoiseListener far = ListenerAt(20f);
            Assert.That(World.Emit(Vector3.zero, Pulse(80f, 1f, 10f)), Is.Not.Null);

            At(0.4f);
            Assert.That(Hears(near), Is.False, "5 m, wave not there yet");
            Assert.That(Hears(far), Is.False);

            At(1.0f);
            Assert.That(Hears(near, out HeardNoise nearHeard), "5 m at 1.0 s");
            Assert.That(Hears(far), Is.False, "20 m must hear nothing before 2 s");
            Assert.That(nearHeard.ArrivalTime, Is.EqualTo(0.5f).Within(0.001f));
            Assert.That(nearHeard.LevelDb, Is.EqualTo(Db(80f, 5f)).Within(0.01f));

            At(1.9f);
            Assert.That(Hears(near), Is.False, "the pulse is over at the near ear");
            Assert.That(Hears(far), Is.False, "20 m, still 0.1 s to go");

            At(2.1f);
            Assert.That(Hears(far, out HeardNoise farHeard), "20 m must hear it after 2 s");
            Assert.That(farHeard.ArrivalTime, Is.EqualTo(2f).Within(0.001f));
            Assert.That(farHeard.PathLength, Is.EqualTo(20f).Within(0.01f));

            At(3.1f);
            Assert.That(Hears(far), Is.False, "over at the far ear too");
        }

        [Test]
        public void ZeroSpeed_IsInstant()
        {
            NoiseListener far = ListenerAt(100f);
            World.Emit(Vector3.zero, Pulse(100f, 1f, 0f));
            Assert.That(Hears(far), "speed 0 = the wave arrives at once");
        }

        // ---- envelope -----------------------------------------------------------------------------------------------------------

        [Test]
        public void PulseEnvelope_HalfGain_IsMinusSixDb_AndThePulseEndsAfterEnvelopePlusTravelTime()
        {
            NoiseProfile profile = Pulse(80f, 1f, 100f);
            profile.MaxRadius = 50f;
            profile.Envelope = AnimationCurve.Linear(0f, 1f, 1f, 0f); // gain falls 1 -> 0 over 1 s
            NoiseListener listener = ListenerAt(10f);
            NoiseEvent noise = World.Emit(Vector3.zero, profile);
            Assert.That(noise, Is.Not.Null);
            Assert.That(noise.EndTime, Is.EqualTo(1f + 50f / 100f).Within(0.0001f), "envelope length + MaxRadius / speed");

            At(0.2f); // the wave arrives at 0.1 s: 0.1 s in, gain 0.9
            Assert.That(Hears(listener, out HeardNoise start));
            float full = Db(80f, 10f);
            Assert.That(start.LevelDb, Is.EqualTo(full + 20f * Mathf.Log10(0.9f)).Within(0.05f));

            At(0.6f); // 0.5 s into the wave at the ear: gain 0.5
            Assert.That(Hears(listener, out HeardNoise half));
            Assert.That(half.LevelDb, Is.EqualTo(full - 6.02f).Within(0.1f), "half gain is -6 dB");

            World.Tick();
            Assert.That(World.ActiveEvents, Has.Count.EqualTo(1));
            At(1.4f);
            World.Tick();
            Assert.That(World.ActiveEvents, Has.Count.EqualTo(1), "still travelling to the edge of its radius");
            At(1.6f);
            World.Tick();
            Assert.That(World.ActiveEvents, Is.Empty, "ended after envelope + travel time");
            Assert.That(World.IsActive(noise.Id), Is.False);
        }

        [Test]
        public void ProfileChange_RefreshesTheTable()
        {
            NoiseProfile profile = Pulse(80f, 1f, 0f);
            profile.Envelope = AnimationCurve.Linear(0f, 0.5f, 1f, 0.5f);
            NoiseListener listener = ListenerAt(10f);
            World.Emit(Vector3.zero, profile);
            Assert.That(Hears(listener, out HeardNoise first));
            Assert.That(first.LevelDb, Is.EqualTo(Db(80f, 10f) - 6.02f).Within(0.1f));

            profile.Envelope = AnimationCurve.Linear(0f, 0.25f, 1f, 0.25f);
            World.ClearEvents();
            World.Emit(Vector3.zero, profile);
            Assert.That(Hears(listener, out HeardNoise second));
            Assert.That(second.LevelDb, Is.EqualTo(Db(80f, 10f) - 12.04f).Within(0.1f));
        }

        [Test]
        public void Profile_Create_KeepsAFlatEnvelopeOfTheGivenDuration()
        {
            NoiseProfile profile = Own(NoiseProfile.Create(60f, 30f, 2f, 0.7f));
            Assert.That(profile.Duration, Is.EqualTo(2f).Within(0.0001f));
            Assert.That(profile.EnvelopeSeconds, Is.EqualTo(2f).Within(0.0001f));
            Assert.That(profile.Envelope.Evaluate(1f), Is.EqualTo(1f).Within(0.0001f));
            Assert.That(profile.PropagationSpeed, Is.EqualTo(343f));
            Assert.That(profile.Mode, Is.EqualTo(NoiseMode.Pulse));
        }

        // ---- continuous ---------------------------------------------------------------------------------------------------------

        [Test]
        public void Continuous_AttackHoldRelease()
        {
            NoiseProfile generator = Continuous(80f, attack: 1f, release: 2f);
            NoiseEmitter emitter = AddEmitter(Vector3.zero, generator);
            NoiseListener listener = ListenerAt(10f);
            float full = Db(80f, 10f);

            At(0f);
            Assert.That(emitter.StartContinuous(), Is.Not.Null);
            Assert.That(emitter.IsPlaying);
            Assert.That(Hears(listener), Is.False, "gain 0 at the very start of the attack");

            At(0.5f);
            Assert.That(Hears(listener, out HeardNoise attack));
            Assert.That(attack.LevelDb, Is.EqualTo(full - 6.02f).Within(0.15f), "half way up the attack");
            Assert.That(attack.IsContinuous);

            At(2f);
            Assert.That(Hears(listener, out HeardNoise hold));
            Assert.That(hold.LevelDb, Is.EqualTo(full).Within(0.01f), "attack done: gain 1 holds");

            At(100f);
            World.Tick();
            Assert.That(World.ActiveEvents, Has.Count.EqualTo(1), "a playing noise never ends");
            Assert.That(Hears(listener, out hold));
            Assert.That(hold.LevelDb, Is.EqualTo(full).Within(0.01f));

            emitter.StopContinuous();
            Assert.That(emitter.IsPlaying, Is.False);
            At(101f); // one second into a 2 s linear fade: gain 0.5
            Assert.That(Hears(listener, out HeardNoise release));
            Assert.That(release.LevelDb, Is.EqualTo(full - 6.02f).Within(0.1f));

            At(101.9f);
            World.Tick();
            Assert.That(World.ActiveEvents, Has.Count.EqualTo(1), "release not over yet");
            Assert.That(Hears(listener), Is.True, "still fading");
            At(102.1f);
            Assert.That(Hears(listener), Is.False, "release is over");
            World.Tick();
            Assert.That(World.ActiveEvents, Is.Empty, "the event ends after the release");
        }

        [Test]
        public void Continuous_StopReachesTheEarAfterTheWave()
        {
            // 10 m/s, ear at 20 m: it starts at 2 s and the stop (at 5 s) reaches the ear at 7 s, then fades over 2 s.
            NoiseProfile generator = Continuous(90f, release: 2f, speed: 10f);
            NoiseEmitter emitter = AddEmitter(Vector3.zero, generator);
            NoiseListener listener = ListenerAt(20f);
            emitter.StartContinuous();

            At(1.9f);
            Assert.That(Hears(listener), Is.False);
            At(2.1f);
            Assert.That(Hears(listener));

            At(5f);
            emitter.StopContinuous();
            At(6.9f);
            Assert.That(Hears(listener, out HeardNoise before), "the stop has not reached the ear yet");
            Assert.That(before.LevelDb, Is.EqualTo(Db(90f, 20f)).Within(0.01f));
            At(8f);
            Assert.That(Hears(listener, out HeardNoise fading), "1 s into the fade");
            Assert.That(fading.LevelDb, Is.EqualTo(Db(90f, 20f) - 6.02f).Within(0.1f));
            At(9.1f);
            Assert.That(Hears(listener), Is.False);
            Assert.That(emitter.ContinuousEvent, Is.Null);
        }

        [Test]
        public void Continuous_SetLevel_ChangesTheHeardLevel_AndFlagsARefillAboveTheSizedLevel()
        {
            NoiseEmitter emitter = AddEmitter(Vector3.zero, Continuous(70f));
            NoiseListener listener = ListenerAt(10f);
            NoiseEvent noise = emitter.StartContinuous();
            Assert.That(noise.FieldSizedDb, Is.EqualTo(70f));
            Assert.That(emitter.CurrentLevelDb, Is.EqualTo(70f));

            Assert.That(Hears(listener, out HeardNoise heard));
            Assert.That(heard.LevelDb, Is.EqualTo(Db(70f, 10f)).Within(0.01f));

            emitter.SetLevel(60f);
            Assert.That(emitter.CurrentLevelDb, Is.EqualTo(60f));
            Assert.That(noise.NeedsRefill, Is.False, "quieter than the field was sized for");
            Assert.That(Hears(listener, out heard));
            Assert.That(heard.LevelDb, Is.EqualTo(Db(60f, 10f)).Within(0.01f), "the live level is used");

            emitter.SetLevel(80f);
            Assert.That(noise.NeedsRefill, Is.True, "above the sized level: the next Tick refills the field");
            Assert.That(Hears(listener, out heard));
            Assert.That(heard.LevelDb, Is.EqualTo(Db(80f, 10f)).Within(0.01f));
        }

        [Test]
        public void Continuous_FieldIsSizedForTheLoudestOfProfileAndCurrentLevel()
        {
            NoiseEvent quiet = World.EmitContinuous(Vector3.zero, Continuous(70f), levelOverrideDb: 50f);
            Assert.That(quiet.SourceDb, Is.EqualTo(50f));
            Assert.That(quiet.FieldSizedDb, Is.EqualTo(70f), "max(profile level, current level)");
            NoiseEvent loud = World.EmitContinuous(Vector3.zero, Continuous(70f), levelOverrideDb: 90f);
            Assert.That(loud.FieldSizedDb, Is.EqualTo(90f));
        }

        [Test]
        public void Continuous_PushesItsPosition_AndFlagsARefillOnACellChange()
        {
            NoiseEmitter emitter = AddEmitter(Vector3.zero, Continuous(70f));
            NoiseEvent noise = emitter.StartContinuous();
            emitter.transform.position = new Vector3(0.2f, 0f, 0f);
            emitter.PushPosition();
            Assert.That(noise.Position.x, Is.EqualTo(0.2f).Within(0.0001f), "the live position is stored");
            Assert.That(noise.NeedsRefill, Is.False, "same cell");

            emitter.transform.position = new Vector3(8f, 0f, 0f);
            emitter.PushPosition();
            Assert.That(noise.Position.x, Is.EqualTo(8f).Within(0.0001f));
            Assert.That(noise.NeedsRefill, Is.True, "another cell");
            Assert.That(noise.FieldPosition.x, Is.EqualTo(0f).Within(0.0001f), "the field is refilled by the next Tick, not by the push");
        }

        // ---- masking and ambient ------------------------------------------------------------------------------------------------

        [Test]
        public void Masking_ContinuousNextToTheEar_HidesAFootstep_UntilItStopsOrTheMarginAllowsIt()
        {
            NoiseEmitter generator = AddEmitter(Vector3.zero, Continuous(70f));
            NoiseListener listener = ListenerAt(1f); // 70 dB at the ear
            NoiseProfile footstep = Pulse(60f, 5f);
            At(0f);
            generator.StartContinuous();
            World.Emit(new Vector3(11f, 0f, 0f), footstep); // 40 dB at the ear

            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(1), "only the generator: the footstep is masked (70 - 10 = 60 > 40)");
            Assert.That(listener.Heard[0].IsContinuous);
            Assert.That(listener.Heard[0].EffectiveThresholdDb, Is.EqualTo(Threshold).Within(0.01f), "the generator itself is never masked by itself");

            listener.MaskingMarginDb = 40f; // threshold 70 - 40 = 30 < 40
            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(2), "a wider margin lets the footstep through");
            Assert.That(listener.Heard[1].LevelDb, Is.EqualTo(40f).Within(0.01f));
            Assert.That(listener.Heard[1].EffectiveThresholdDb, Is.EqualTo(30f).Within(0.01f));
            Assert.That(listener.Heard[1].DbAboveThreshold, Is.EqualTo(10f).Within(0.01f));

            listener.MaskingMarginDb = 10f;
            generator.StopContinuous(); // release 0: gone at once
            At(0.1f);
            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(1), "the generator stopped: the footstep is heard");
            Assert.That(listener.Heard[0].LevelDb, Is.EqualTo(40f).Within(0.01f));
            Assert.That(listener.Heard[0].IsContinuous, Is.False);
        }

        [Test]
        public void Masking_TheLoudestContinuousMasksTheQuieterOne()
        {
            NoiseEmitter loud = AddEmitter(Vector3.zero, Continuous(80f));
            NoiseEmitter quiet = AddEmitter(new Vector3(2f, 0f, 0f), Continuous(50f));
            NoiseListener listener = ListenerAt(1f);
            loud.StartContinuous(); // 80 dB at the ear
            quiet.StartContinuous(); // 50 - 0 = 50 dB at the ear (1 m)
            listener.Refresh();
            Assert.That(listener.Heard, Has.Count.EqualTo(1), "50 dB < 80 - 10");
            Assert.That(listener.Heard[0].LevelDb, Is.EqualTo(80f).Within(0.01f));
        }

        [Test]
        public void Ambient_FloorHidesNoisesQuieterThanAmbientMinusMargin()
        {
            NoiseListener listener = ListenerAt(10f);
            World.AmbientDb = 50f; // floor 40
            World.Emit(Vector3.zero, Pulse(55f, 5f)); // 35 dB at the ear
            Assert.That(Hears(listener), Is.False, "35 dB is below the 40 dB floor");

            World.ClearEvents();
            World.Emit(Vector3.zero, Pulse(65f, 5f)); // 45 dB
            Assert.That(Hears(listener, out HeardNoise heard));
            Assert.That(heard.EffectiveThresholdDb, Is.EqualTo(40f).Within(0.01f));

            World.AmbientDb = 0f;
            World.ClearEvents();
            World.Emit(Vector3.zero, Pulse(55f, 5f));
            Assert.That(Hears(listener), "off again");
        }

        // ---- sense state --------------------------------------------------------------------------------------------------------

        [Test]
        public void Asleep_AddsExtraDbToTheThreshold()
        {
            NoiseListener listener = ListenerAt(10f);
            World.Emit(Vector3.zero, Pulse(55f, 5f)); // 35 dB at the ear
            Assert.That(Hears(listener), "awake: 35 > 20");

            listener.AsleepExtraDb = 20f; // the test's own numbers; the component default is 30
            listener.State = SenseState.Asleep;
            Assert.That(listener.EffectiveThresholdDb, Is.EqualTo(40f));
            Assert.That(Hears(listener), Is.False, "asleep: 35 < 40");

            World.ClearEvents();
            World.Emit(Vector3.zero, Pulse(65f, 5f)); // 45 dB
            Assert.That(Hears(listener, out HeardNoise heard), "a loud noise wakes the ear");
            Assert.That(heard.DbAboveThreshold, Is.EqualTo(5f).Within(0.01f));
        }

        [Test]
        public void Asleep_SizesFillsByTheEffectiveThreshold()
        {
            // 60 dB reaches 100 m for a 20 dB threshold (here a 10 m radius for 40 dB): an asleep listener 50 m away does not count.
            NoiseListener listener = ListenerAt(50f);
            Assert.That(World.Emit(Vector3.zero, Pulse(60f, 1f)), Is.Not.Null, "awake: 60 - 34 = 26 > 20");
            listener.State = SenseState.Asleep;
            World.ClearEvents();
            Assert.That(World.Emit(Vector3.zero, Pulse(60f, 1f)), Is.Null, "asleep: needs more than 40 dB at the ear, nobody can hear it");
        }

        [Test]
        public void Deaf_HearsNothing_AndDoesNotSizeFills()
        {
            NoiseListener listener = ListenerAt(10f);
            World.Emit(Vector3.zero, Pulse(80f, 5f));
            Assert.That(Hears(listener));

            listener.State = SenseState.Deaf;
            Assert.That(listener.Heard, Is.Empty, "going deaf clears Heard at once");
            Assert.That(Hears(listener), Is.False);

            World.ClearEvents();
            Assert.That(World.Emit(Vector3.zero, Pulse(80f, 5f)), Is.Null, "the only listener is deaf: nothing can hear it");

            listener.State = SenseState.Awake;
            Assert.That(World.Emit(Vector3.zero, Pulse(80f, 5f)), Is.Not.Null);
            Assert.That(Hears(listener), "hears again");
        }

        [Test]
        public void Deaf_DoesNotMakeAFillBiggerForAnotherListener()
        {
            NoiseListener awake = ListenerAt(10f, 40f);
            NoiseListener deafSensitive = ListenerAt(30f, 0f); // a very sensitive ear that is deaf
            deafSensitive.State = SenseState.Deaf;
            World.StopAtListeners = false; // the fill is sized to the lowest threshold of the listeners that count
            NoiseEvent noise = World.Emit(Vector3.zero, Pulse(50f, 1f));
            Assert.That(noise, Is.Not.Null);
            Assert.That(noise.FieldSizedDb, Is.EqualTo(50f));
            // 50 dB vs 40 dB threshold: 10 dB of attenuation. A deaf listener at 0 dB must not extend it to 50 dB.
            Assert.That(Hears(awake), Is.False, "10 m: 30 dB < 40 dB");
            Assert.That(NoiseListener.LowestThreshold(99f), Is.EqualTo(40f));
        }

        // ---- factions and categories ------------------------------------------------------------------------------------------

        [Test]
        public void IgnoredFaction_IsSkipped_UnlessTheCategoryIsAlwaysHeard()
        {
            Faction guards = Own(ScriptableObject.CreateInstance<Faction>());
            Faction civilians = Own(ScriptableObject.CreateInstance<Faction>());
            NoiseCategory footstep = Own(ScriptableObject.CreateInstance<NoiseCategory>());
            NoiseCategory shout = Own(ScriptableObject.CreateInstance<NoiseCategory>());
            Assert.That(guards.Id, Is.Not.EqualTo(civilians.Id));
            Assert.That(footstep.Id, Is.GreaterThan(0));
            Assert.That(footstep.Id, Is.Not.EqualTo(shout.Id));

            NoiseProfile steps = Pulse(70f, 5f);
            steps.Category = footstep;
            NoiseProfile yell = Pulse(70f, 5f);
            yell.Category = shout;

            NoiseListener guard = ListenerAt(10f);
            guard.IgnoreFaction(guards);
            NoiseEmitter guardSteps = AddEmitter(Vector3.zero, steps, guards);
            NoiseEmitter guardShout = AddEmitter(Vector3.zero, yell, guards);
            NoiseEmitter civilianSteps = AddEmitter(Vector3.zero, steps, civilians);

            Assert.That(guardSteps.Emit(), Is.Null, "the only listener ignores the faction: nobody can hear it, no fill");
            Assert.That(Hears(guard), Is.False);

            guard.AlwaysHear(shout);
            NoiseEvent shouted = guardShout.Emit();
            Assert.That(shouted, Is.Not.Null, "the shout category is always heard");
            Assert.That(Hears(guard, out HeardNoise heard));
            Assert.That(heard.EventId, Is.EqualTo(shouted.Id));
            Assert.That(heard.Faction, Is.SameAs(guards));
            Assert.That(heard.Category, Is.SameAs(shout));

            World.ClearEvents();
            Assert.That(civilianSteps.Emit(), Is.Not.Null);
            Assert.That(Hears(guard, out heard), "other factions are heard");
            Assert.That(heard.Faction, Is.SameAs(civilians));

            guard.StopIgnoringFaction(guards);
            World.ClearEvents();
            guardSteps.Emit();
            Assert.That(Hears(guard), "no longer ignored");
        }

        [Test]
        public void IgnoredFaction_StillSampledWhenTheEventAlreadyExists()
        {
            // The sampler filters too (an event sized by another listener is still skipped by the one that ignores it).
            Faction guards = Own(ScriptableObject.CreateInstance<Faction>());
            NoiseListener ignoring = ListenerAt(10f);
            NoiseListener other = ListenerAt(12f);
            ignoring.IgnoreFaction(guards);
            AddEmitter(Vector3.zero, Pulse(70f, 5f), guards).Emit();
            Assert.That(Hears(ignoring), Is.False);
            Assert.That(Hears(other), Is.True);
        }

        [Test]
        public void IdMasks_FitSixtyFour_AndNothingBeyondIsFiltered()
        {
            Assert.That(IdMask.Bit(0), Is.EqualTo(0UL));
            Assert.That(IdMask.Bit(1), Is.EqualTo(1UL));
            Assert.That(IdMask.Bit(64), Is.EqualTo(1UL << 63));
            Assert.That(IdMask.Bit(65), Is.EqualTo(0UL), "ids beyond 64 are never ignored");
        }

        [Test]
        public void Ids_AreStable_AndTheSlotOfADestroyedAssetIsReused()
        {
            var a = ScriptableObject.CreateInstance<Faction>();
            var b = Own(ScriptableObject.CreateInstance<Faction>());
            int idA = a.Id;
            Assert.That(idA, Is.GreaterThan(0));
            Assert.That(a.Id, Is.EqualTo(idA));
            Assert.That(b.Id, Is.Not.EqualTo(idA));
            Object.DestroyImmediate(a);
            var c = Own(ScriptableObject.CreateInstance<Faction>());
            Assert.That(c.Id, Is.EqualTo(idA), "ids of destroyed assets are reused so the 64 mask bits are not used up");
        }

        // ---- filters by reference (id reuse, ids above 64) -----------------------------------------------------------------------------

        private Faction FactionAbove64()
        {
            Faction faction;
            int guard = 0;
            do
            {
                faction = Own(ScriptableObject.CreateInstance<Faction>());
            }
            while (faction.Id <= 64 && ++guard < 200);

            Assert.That(faction.Id, Is.GreaterThan(64));
            return faction;
        }

        [Test]
        public void IgnoredFaction_DestroyedFactionsReusedId_DoesNotSilenceTheNewFaction()
        {
            var doomed = ScriptableObject.CreateInstance<Faction>();
            int doomedId = doomed.Id;
            NoiseListener listener = ListenerAt(10f);
            listener.IgnoreFaction(doomed);
            Assert.That(listener.Ignores(doomed, null), Is.True);

            Object.DestroyImmediate(doomed);
            Faction newcomer = Own(ScriptableObject.CreateInstance<Faction>());
            Assert.That(newcomer.Id, Is.EqualTo(doomedId), "the destroyed faction's slot is reused");

            Assert.That(listener.Ignores(newcomer, null), Is.False);
            Assert.That(AddEmitter(Vector3.zero, Pulse(70f, 5f), newcomer).Emit(), Is.Not.Null);
            Assert.That(Hears(listener, out HeardNoise heard), "the newcomer is heard");
            Assert.That(heard.Faction, Is.SameAs(newcomer));
        }

        [Test]
        public void IgnoredFaction_IdsAbove64_AreStillIgnoredExactly_InDirectAndBatchedSampling()
        {
            Faction high = FactionAbove64();
            Faction otherHigh = FactionAbove64();

            NoiseListener ignoring = ListenerAt(10f);
            NoiseListener other = ListenerAt(12f);
            ignoring.IgnoreFaction(high);
            Assert.That(ignoring.Ignores(high, null), Is.True);
            Assert.That(ignoring.Ignores(otherHigh, null), Is.False);
            Assert.That(ignoring.CanHear(high, null), Is.False);

            NoiseProfile pulse = Pulse(70f, 5f);
            AddEmitter(Vector3.zero, pulse, high).Emit();
            AddEmitter(Vector3.zero, pulse, otherHigh).Emit();
            Assert.That(Hears(other), Is.True);
            Assert.That(Hears(ignoring, out HeardNoise heard), "the other high faction is heard");
            Assert.That(ignoring.Heard.Count, Is.EqualTo(1), "the ignored high faction is dropped where the results are built");
            Assert.That(heard.Faction, Is.SameAs(otherHigh));
            Assert.That(other.Heard.Count, Is.EqualTo(2));

            World.BatchedSampling = BatchedSamplingMode.On;
            World.BatchedSamplingMinListeners = 1;
            World.Tick();
            World.CollectBatchedSamples();
            ignoring.Refresh();
            Assert.That(ignoring.Heard.Count, Is.EqualTo(1));
            Assert.That(ignoring.Heard[0].Faction, Is.SameAs(otherHigh));
        }

        [Test]
        public void Explain_IgnoredFaction_FollowsTheExactFilter()
        {
            Faction high = FactionAbove64();
            NoiseListener ignoring = ListenerAt(10f);
            NoiseListener other = ListenerAt(12f);
            ignoring.IgnoreFaction(high);
            NoiseEvent noise = AddEmitter(Vector3.zero, Pulse(70f, 5f), high).Emit();
            Assert.That(noise, Is.Not.Null);

            Assert.That(World.Explain(ignoring, noise).Verdict, Is.EqualTo(HearingVerdict.IgnoredFaction));
            Assert.That(World.Explain(other, noise).Verdict, Is.Not.EqualTo(HearingVerdict.IgnoredFaction));
        }

        [Test]
        public void AlwaysHearCategory_IdAbove64_IsStillHeardFromAnIgnoredFaction()
        {
            NoiseCategory high;
            int guard = 0;
            do
            {
                high = Own(ScriptableObject.CreateInstance<NoiseCategory>());
            }
            while (high.Id <= 64 && ++guard < 200);

            Assert.That(high.Id, Is.GreaterThan(64));
            Faction guards = Own(ScriptableObject.CreateInstance<Faction>());
            NoiseProfile shout = Pulse(70f, 5f);
            shout.Category = high;
            NoiseProfile steps = Pulse(70f, 5f);
            NoiseListener listener = ListenerAt(10f);
            NoiseListener other = ListenerAt(12f); // keeps fills sized for the ignored noise too
            listener.IgnoreFaction(guards);
            listener.AlwaysHear(high);
            Assert.That(listener.Ignores(guards, high), Is.False);
            Assert.That(listener.Ignores(guards, null), Is.True);

            Assert.That(AddEmitter(Vector3.zero, shout, guards).Emit(), Is.Not.Null);
            Assert.That(Hears(listener), "the job's cut lets it through, the exact check keeps it");

            World.ClearEvents();
            AddEmitter(Vector3.zero, steps, guards).Emit();
            Assert.That(Hears(listener), Is.False, "the ignored faction's other noises are skipped");
            Assert.That(Hears(other), Is.True);
        }

        // ---- habituation ----------------------------------------------------------------------------------------------------------

        [Test]
        public void Habituation_IsPerListener_CountedFromWhenItFirstHeardTheEvent()
        {
            NoiseProfile alarm = Continuous(90f);
            alarm.Salience = 1f;
            alarm.HabituationHalfLife = 10f;
            NoiseListener first = ListenerAt(10f);
            NoiseListener second = ListenerAt(12f);
            second.State = SenseState.Deaf; // arrives late (wakes up at 20 s)
            At(0f);
            AddEmitter(Vector3.zero, alarm).StartContinuous();

            Assert.That(Hears(first, out HeardNoise t0));
            Assert.That(t0.Salience, Is.EqualTo(1f).Within(0.001f), "startled at once");

            At(10f);
            Hears(first, out HeardNoise t10);
            Assert.That(t10.Salience, Is.EqualTo(0.5f).Within(0.001f), "one half-life later");

            At(20f);
            Hears(first, out HeardNoise t20);
            Assert.That(t20.Salience, Is.EqualTo(0.25f).Within(0.001f));

            second.State = SenseState.Awake;
            Assert.That(Hears(second, out HeardNoise late));
            Assert.That(late.Salience, Is.EqualTo(1f).Within(0.001f), "a listener that arrives later is startled again");

            At(30f);
            Hears(second, out late);
            Assert.That(late.Salience, Is.EqualTo(0.5f).Within(0.001f), "counted from its own first hearing");
        }

        [Test]
        public void NoHabituation_KeepsTheProfileSalience()
        {
            NoiseProfile profile = Pulse(80f, 100f);
            profile.Salience = 0.8f;
            NoiseListener listener = ListenerAt(10f);
            World.Emit(Vector3.zero, profile);
            At(0f);
            Hears(listener, out HeardNoise a);
            At(50f);
            Hears(listener, out HeardNoise b);
            Assert.That(a.Salience, Is.EqualTo(0.8f).Within(0.0001f));
            Assert.That(b.Salience, Is.EqualTo(0.8f).Within(0.0001f));
        }

        // ---- listener events and sink --------------------------------------------------------------------------------------------

        [Test]
        public void NoiseStartedAndEnded_FireOncePerEvent()
        {
            NoiseListener listener = ListenerAt(10f);
            var started = new List<int>();
            var ended = new List<int>();
            listener.NoiseStarted += heard => started.Add(heard.EventId);
            listener.NoiseEnded += ended.Add;

            NoiseEvent noise = World.Emit(Vector3.zero, Pulse(80f, 1f));
            Hears(listener);
            Hears(listener);
            At(0.5f);
            Hears(listener);
            Assert.That(started, Is.EqualTo(new[] { noise.Id }), "started once");
            Assert.That(ended, Is.Empty);

            At(1.5f);
            Hears(listener);
            Hears(listener);
            Assert.That(started, Has.Count.EqualTo(1));
            Assert.That(ended, Is.EqualTo(new[] { noise.Id }), "ended once");
        }

        [Test]
        public void NoiseEnded_FiresWhenTheListenerGoesDeaf()
        {
            NoiseListener listener = ListenerAt(10f);
            var ended = new List<int>();
            listener.NoiseEnded += ended.Add;
            NoiseEvent noise = World.Emit(Vector3.zero, Pulse(80f, 5f));
            Hears(listener);
            listener.State = SenseState.Deaf;
            Assert.That(ended, Is.EqualTo(new[] { noise.Id }));
            Hears(listener);
            Assert.That(ended, Has.Count.EqualTo(1));
        }

        private sealed class RecordingSink : IStimulusSink
        {
            public readonly List<Stimulus> Received = new();
            public void Receive(in Stimulus stimulus) => Received.Add(stimulus);
        }

        [Test]
        public void StimulusSink_ReceivesEveryHeardNoiseOnEverySample()
        {
            Faction guards = Own(ScriptableObject.CreateInstance<Faction>());
            NoiseCategory steps = Own(ScriptableObject.CreateInstance<NoiseCategory>());
            NoiseProfile profile = Pulse(80f, 100f);
            profile.Category = steps;
            profile.Salience = 0.6f;
            NoiseListener listener = ListenerAt(10f);
            var sink = new RecordingSink();
            listener.Sink = sink;
            NoiseEmitter emitter = AddEmitter(Vector3.zero, profile, guards);
            At(3f);
            NoiseEvent noise = emitter.Emit();

            Hears(listener, out HeardNoise heard);
            Hears(listener);
            Assert.That(sink.Received, Has.Count.EqualTo(2), "every sample");
            Stimulus s = sink.Received[0];
            Assert.That(s.Sense, Is.EqualTo(StimulusSense.Hearing));
            Assert.That(s.EventId, Is.EqualTo(noise.Id));
            Assert.That(s.Source, Is.SameAs(emitter));
            Assert.That(s.Faction, Is.SameAs(guards));
            Assert.That(s.Category, Is.SameAs(steps));
            Assert.That(s.Strength, Is.EqualTo(heard.DbAboveThreshold).Within(0.0001f));
            Assert.That(s.Strength, Is.GreaterThan(0f));
            Assert.That(s.Salience, Is.EqualTo(0.6f).Within(0.0001f));
            Assert.That(s.Time, Is.EqualTo(3f));
            Assert.That((s.Position - heard.PerceivedPosition).sqrMagnitude, Is.LessThan(0.0001f));

            Stimulus direct = heard.ToStimulus();
            Assert.That(direct.EventId, Is.EqualTo(s.EventId));
        }

        // ---- sampling interval ---------------------------------------------------------------------------------------------------

        [Test]
        public void SampleInterval_SkipsSamples_RefreshAlwaysSamples()
        {
            NoiseListener every = ListenerAt(10f);
            NoiseListener slow = ListenerAt(11f);
            slow.SampleInterval = 1f;

            int firstAt = -1;
            for (int step = 0; step < 25; step++) // 2.5 s in 0.1 s frames
            {
                At(step * 0.1f);
                every.UpdateSampling();
                if (slow.UpdateSampling() && firstAt < 0)
                    firstAt = step;
            }

            Assert.That(every.SamplesTaken, Is.EqualTo(25), "interval 0 samples every frame");
            Assert.That(slow.SamplesTaken, Is.InRange(2, 3), "about one sample per second");
            Assert.That(firstAt, Is.InRange(0, 10), "the first sample comes within the first interval (staggered phase)");

            int before = slow.SamplesTaken;
            Assert.That(slow.UpdateSampling(), Is.False, "not due again in the same frame");
            slow.Refresh();
            Assert.That(slow.SamplesTaken, Is.EqualTo(before + 1), "Refresh samples now");
        }

        [Test]
        public void SampleInterval_PhasesAreSpreadByInstance()
        {
            NoiseListener a = ListenerAt(1f);
            NoiseListener b = ListenerAt(2f);
            NoiseListener c = ListenerAt(3f);
            Assert.That(a.StaggerPhase(), Is.InRange(0f, 1f));
            Assert.That(new HashSet<float> { a.StaggerPhase(), b.StaggerPhase(), c.StaggerPhase() }, Has.Count.GreaterThan(1), "not all in step");
        }

        // ---- emitter Released -----------------------------------------------------------------------------------------------------

        [Test]
        public void Released_FiresWithoutAWorld()
        {
            // No world in this scene: take the one the fixture built out of the picture.
            World.LoadGrid(null);
            Object.DestroyImmediate(World.gameObject);
            World = null;
            Assert.That(HearingWorld.Instance == null, "no world");

            Faction guards = Own(ScriptableObject.CreateInstance<Faction>());
            NoiseCategory category = Own(ScriptableObject.CreateInstance<NoiseCategory>());
            NoiseProfile pulse = Pulse(60f);
            pulse.Category = category;
            NoiseProfile generator = Continuous(70f);
            NoiseEmitter emitter = AddEmitter(new Vector3(1f, 2f, 3f), pulse, guards);
            var releases = new List<NoiseRelease>();
            emitter.Released += releases.Add;

            Assert.That(emitter.Emit(55f), Is.Null, "no world: no event");
            Assert.That(releases, Has.Count.EqualTo(1));
            NoiseRelease r = releases[0];
            Assert.That(r.Emitter, Is.SameAs(emitter));
            Assert.That(r.Profile, Is.SameAs(pulse));
            Assert.That(r.LevelDb, Is.EqualTo(55f));
            Assert.That(r.Position, Is.EqualTo(new Vector3(1f, 2f, 3f)));
            Assert.That(r.Faction, Is.SameAs(guards));
            Assert.That(r.Category, Is.SameAs(category));
            Assert.That(r.IsContinuous, Is.False);
            Assert.That(r.Event, Is.Null);

            emitter.Profile = generator;
            Assert.That(emitter.StartContinuous(), Is.Null);
            Assert.That(emitter.IsPlaying, "plays (silently) without a world");
            Assert.That(releases, Has.Count.EqualTo(2));
            Assert.That(releases[1].IsContinuous);
            Assert.That(releases[1].LevelDb, Is.EqualTo(70f));
            emitter.SetLevel(75f);
            Assert.That(emitter.CurrentLevelDb, Is.EqualTo(75f));
            emitter.StopContinuous();
            Assert.That(emitter.IsPlaying, Is.False);
            Assert.That(emitter.CurrentLevelDb, Is.EqualTo(0f));
        }

        [Test]
        public void Released_CarriesTheEventWhenAWorldHearsIt()
        {
            NoiseListener listener = ListenerAt(10f);
            NoiseEmitter emitter = AddEmitter(Vector3.zero, Pulse(80f));
            var releases = new List<NoiseRelease>();
            emitter.Released += releases.Add;
            NoiseEvent noise = emitter.Emit();
            Assert.That(noise, Is.Not.Null);
            Assert.That(releases[0].Event, Is.SameAs(noise));
            Assert.That(noise.Emitter, Is.SameAs(emitter));
            Assert.That(noise.Instigator, Is.SameAs(emitter.gameObject), "the instigator defaults to the emitter's object");

            emitter.Profile = Continuous(80f);
            NoiseEvent playing = emitter.StartContinuous();
            Assert.That(releases[1].Event, Is.SameAs(playing));
            Assert.That(releases[1].IsContinuous);
            Assert.That(emitter.ContinuousEvent, Is.SameAs(playing));
            Assert.That(Hears(listener));
        }

        [Test]
        public void Emitter_OnlyEmitsItsOwnMode()
        {
            NoiseEmitter emitter = AddEmitter(Vector3.zero, Continuous(80f));
            UnityEngine.TestTools.LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("Emit\\(\\) does not apply"));
            Assert.That(emitter.Emit(), Is.Null, "a continuous profile is not a pulse");
            emitter.Profile = Pulse(80f);
            Assert.That(emitter.StartContinuous(), Is.Null);
            Assert.That(emitter.IsPlaying, Is.False);
        }

        // ---- world ----------------------------------------------------------------------------------------------------------------

        [Test]
        public void Tick_EndsExpiredPulses_OnTheManualClock()
        {
            NoiseListener listener = ListenerAt(10f);
            NoiseEvent noise = World.Emit(Vector3.zero, Pulse(80f, 2f));
            Assert.That(noise.EndTime, Is.EqualTo(2f).Within(0.0001f));
            At(1.9f);
            World.Tick();
            Assert.That(World.ActiveEvents, Has.Count.EqualTo(1));
            At(2.1f);
            World.Tick();
            Assert.That(World.ActiveEvents, Is.Empty);
            Assert.That(Hears(listener), Is.False);
        }

        [Test]
        public void ManualClock_DoesNotFollowRealTime()
        {
            At(5f);
            Assert.That(World.IsManualClock);
            Assert.That(World.Now, Is.EqualTo(5f));
            World.AdvanceManualTime(1.5f);
            Assert.That(World.Now, Is.EqualTo(6.5f));
            World.UseRealTime();
            Assert.That(World.IsManualClock, Is.False);
        }
    }
}
