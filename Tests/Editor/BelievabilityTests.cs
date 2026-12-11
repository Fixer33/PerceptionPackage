using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using NUnit.Framework;
using Unity.Jobs;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Design 6.9: the reference scenarios with the preset values, in the test house (preset materials, AmbientDb 30, attentive listener).
    /// When the AI hears the player the player understands why, and when it does not the player understands that too: a jump in the next
    /// room through the open doorway that goes unheard is a tuning bug. Every assertion prints the <see cref="HearingExplanation"/>.
    /// Each scenario runs at 1 m / 0.2 m and 0.5 m / 0.1 m, with listener fields (design 6.8) and with the noises' own fields, and
    /// every explanation is checked against what the sampler really reports (<see cref="NoiseListener.Heard"/>).
    /// </summary>
    [TestFixture(1f, 5, true)]
    [TestFixture(1f, 5, false)]
    [TestFixture(0.5f, 5, true)]
    [TestFixture(0.5f, 5, false)]
    public sealed class BelievabilityTests : HearingTestBase
    {
        private readonly float _cellSize;
        private readonly int _subdivisions;
        private readonly bool _listenerFields;
        private HearingTestHouse _house;

        public BelievabilityTests(float cellSize, int subdivisions, bool listenerFields)
        {
            _cellSize = cellSize;
            _subdivisions = subdivisions;
            _listenerFields = listenerFields;
        }

        private Vector3 P(string name) => _house.Points[name];

        private void Build(bool capVent = false, bool closeDoorway = false)
        {
            _house = BuildHouse(Vector3.zero, BelievabilityFixture.PresetHouse(capVent, closeDoorway));
            BakeAndLoad(new[] { _house.Volume }, _cellSize, _subdivisions, 20f);
            World.AmbientDb = HearingPresets.QuietHouseAmbientDb;
            World.ListenerFields = _listenerFields ? ListenerFieldsMode.On : ListenerFieldsMode.Off;
        }

        private NoiseListener Listener(Vector3 feet, HearingPresets.ListenerPreset preset)
        {
            NoiseListener listener = AddListener(feet, preset.ThresholdDb);
            preset.Apply(listener);
            return listener;
        }

        /// <summary>Not heard and the reason is the level: below the threshold, or (with an own fill sized by that threshold) no route inside the budget.</summary>
        private static void AssertNotHeardBelow(HearingExplanation x)
        {
            Assert.That(x.IsHeard, Is.False, x.ToString());
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.BelowThreshold).Or.EqualTo(HearingVerdict.NoPath), x.ToString());
        }

        private HearingExplanation Release(HearingPresets.ProfilePreset preset, Vector3 feet, NoiseListener listener) =>
            BelievabilityFixture.Release(World, Own, preset, feet, listener, listener.Heard);

        // ---- 1. same room -------------------------------------------------------------------------------------------------------

        [Test]
        public void SameRoom_Walking_IsHeard()
        {
            Build();
            NoiseListener ai = Listener(P("A far"), HearingPresets.Attentive);
            HearingExplanation x = Release(HearingPresets.Walk, P("A") + Feet, ai);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Heard), x.ToString());
            Assert.That(x.MarginDb, Is.GreaterThan(10f), x.ToString());
            Assert.That(x.MaterialLossDb, Is.LessThan(1f), x.ToString());
            Assert.That(x.EffectiveThresholdDb, Is.EqualTo(20f).Within(0.01f), "a quiet house (ambient 30, margin 10) must not raise an attentive threshold");
        }

        // ---- 2. next room through the open doorway ---------------------------------------------------------------------------------

        [Test]
        public void NextRoom_OpenDoorway_WalkingIsHeard_FromTheDoorway()
        {
            Build();
            NoiseListener ai = Listener(P("B"), HearingPresets.Attentive);
            HearingExplanation x = Release(HearingPresets.Walk, P("A") + Feet, ai);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Heard), x.ToString());
            Assert.That(x.MarginDb, Is.GreaterThan(3f), x.ToString());

            Assert.That(ai.Heard, Has.Count.GreaterThan(0), x.ToString());
            Vector3 perceived = ai.Heard[0].PerceivedPosition;
            Vector3 doorway = P("Doorway A-B");
            Assert.That(new Vector2(perceived.x - doorway.x, perceived.z - doorway.z).magnitude, Is.LessThan(1.6f),
                $"perceived at {perceived}, the doorway is at {doorway}\n{x}");
            Assert.That(ai.Heard[0].SourceInPlainLine, Is.False);
        }

        [TestCase("Jump")]
        [TestCase("Throw")]
        public void NextRoom_OpenDoorway_JumpAndThrow_AreHeardClearly(string which)
        {
            Build();
            NoiseListener ai = Listener(P("B"), HearingPresets.Attentive);
            HearingExplanation x = Release(which == "Jump" ? HearingPresets.JumpLanding : HearingPresets.ThrownImpact, P("A") + Feet, ai);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Heard), x.ToString());
            Assert.That(x.MarginDb, Is.GreaterThanOrEqualTo(15f), x.ToString());
        }

        // ---- 3. behind a closed wooden door ---------------------------------------------------------------------------------------

        [Test]
        public void BehindAClosedDoor_WalkingIsNotHeard_RunningIsFaint_JumpIsHeard()
        {
            Build();
            NoiseListener ai = Listener(P("C"), HearingPresets.Attentive);

            HearingExplanation walk = Release(HearingPresets.Walk, P("B") + Feet, ai);
            AssertNotHeardBelow(walk);
            Assert.That(walk.MarginDb, Is.LessThan(-2f), "not borderline\n" + walk);

            HearingExplanation run = Release(HearingPresets.Run, P("B") + Feet, ai);
            Assert.That(run.MarginDb, Is.LessThan(12f), "running behind a door is at most faint\n" + run);
            Assert.That(run.MarginDb, Is.GreaterThan(-6f), "running behind a door is not far off audible\n" + run);

            HearingExplanation jump = Release(HearingPresets.JumpLanding, P("B") + Feet, ai);
            Assert.That(jump.Verdict, Is.EqualTo(HearingVerdict.Heard), jump.ToString());
            Assert.That(jump.MarginDb, Is.GreaterThan(15f), jump.ToString());

            // The door is the one thing on the path that costs: about its 19 dB, at the door.
            PathFace biggest = jump.Faces.OrderByDescending(f => f.Db).First();
            Assert.That(biggest.Db, Is.InRange(14f, 25f), jump.ToString());
            Assert.That(Vector3.Distance(biggest.Position, new Vector3(6.5f, biggest.Position.y, 2f)), Is.LessThan(1.6f), jump.ToString());
        }

        // ---- 4. two barriers in a row ----------------------------------------------------------------------------------------------

        [Test]
        public void TwoClosedDoors_WalkingIsNotHeard_DoorSlamIsHeard()
        {
            Build(closeDoorway: true);
            NoiseListener ai = Listener(P("C"), HearingPresets.Attentive);

            HearingExplanation walk = Release(HearingPresets.Walk, P("A") + Feet, ai);
            AssertNotHeardBelow(walk);
            if (walk.Verdict == HearingVerdict.BelowThreshold) Assert.That(walk.MaterialLossDb, Is.GreaterThan(30f), "two doors\n" + walk);

            HearingExplanation slam = Release(HearingPresets.DoorSlam, P("A") + Feet, ai);
            Assert.That(slam.Verdict, Is.EqualTo(HearingVerdict.Heard), slam.ToString());
            Assert.That(slam.MarginDb, Is.GreaterThan(10f), slam.ToString());
        }

        [Test]
        public void ThroughAPartition_WalkingIsNotHeard_DoorSlamIsHeard()
        {
            // Upstairs, rooms D and E are split by the solid wall D-E (a drywall partition): no door, no opening. The vent is capped so
            // the way round through the floor hole does not beat the wall.
            Build(capVent: true);
            NoiseListener ai = Listener(P("E"), HearingPresets.Attentive);

            HearingExplanation walk = Release(HearingPresets.Walk, P("D") + Feet, ai);
            AssertNotHeardBelow(walk);
            if (walk.Verdict == HearingVerdict.BelowThreshold) Assert.That(walk.MaterialLossDb, Is.GreaterThan(25f), "the partition\n" + walk);

            HearingExplanation slam = Release(HearingPresets.DoorSlam, P("D") + Feet, ai);
            Assert.That(slam.Verdict, Is.EqualTo(HearingVerdict.Heard), slam.ToString());
            Assert.That(slam.MarginDb, Is.GreaterThan(7f), slam.ToString());
        }

        // ---- 5. the floor above and below -------------------------------------------------------------------------------------------

        [Test]
        public void FloorBelow_ThroughTheSlab_WalkingAndRunningUpstairsAreNotHeard_JumpIs()
        {
            Build(capVent: true);
            NoiseListener ai = Listener(P("A"), HearingPresets.Attentive); // downstairs

            HearingExplanation walk = Release(HearingPresets.Walk, P("D") + Feet, ai); // upstairs, straight above
            AssertNotHeardBelow(walk);
            Assert.That(walk.MarginDb, Is.LessThan(-10f), walk.ToString());
            Assert.That(walk.MaterialLossScale, Is.EqualTo(1f));

            HearingExplanation run = Release(HearingPresets.Run, P("D") + Feet, ai);
            AssertNotHeardBelow(run);

            // The real slab is 55 dB airborne; the landing pays 0.8 of it going down.
            HearingExplanation jump = Release(HearingPresets.JumpLanding, P("D") + Feet, ai);
            Assert.That(jump.Verdict, Is.EqualTo(HearingVerdict.Heard), jump.ToString());
            Assert.That(jump.MarginDb, Is.GreaterThan(3f), jump.ToString());
            Assert.That(jump.MaterialLossScale, Is.EqualTo(0.8f));
            Assert.That(jump.Faces.Sum(f => f.Db), Is.InRange(38f, 50f), "0.8 of the slab\n" + jump);
            Assert.That(jump.MaterialLossDb, Is.EqualTo(jump.Faces.Sum(f => f.Db)).Within(0.5f), jump.ToString());
        }

        [Test]
        public void FloorAbove_AJumpDownstairsPaysTheFullSlab_WhenDownwardOnly()
        {
            Build(capVent: true);
            NoiseListener ai = Listener(P("D"), HearingPresets.Attentive); // upstairs

            // Same position, same listener: the preset jump (0.8, downward only), the same jump at full loss, and a jump that scales every face.
            HearingExplanation preset = Impact(HearingPresets.JumpLanding, 0.8f, true, P("A") + Feet, ai);
            HearingExplanation full = Impact(HearingPresets.JumpLanding, 1f, true, P("A") + Feet, ai);
            HearingExplanation everyFace = Impact(HearingPresets.JumpLanding, 0.8f, false, P("A") + Feet, ai);

            // Whatever route wins (the slab, or round through the stairs on a fine grid), going up pays every face in full.
            Assert.That(preset.Verdict, Is.EqualTo(full.Verdict), preset.ToString());
            Assert.That(preset.MaterialLossDb, Is.EqualTo(full.MaterialLossDb).Within(0.1f), "going up pays everything\n" + preset);
            Assert.That(preset.LevelAtEarDb, Is.EqualTo(full.LevelAtEarDb).Within(0.1f), preset.ToString());
            Assert.That(preset.Faces.Sum(f => f.Db), Is.EqualTo(full.Faces.Sum(f => f.Db)).Within(0.1f), preset.ToString());
            Assert.That(everyFace.IsHeard, Is.True, "DownwardOnly off scales the faces going up too\n" + everyFace);
            Assert.That(everyFace.MaterialLossDb, Is.GreaterThan(20f), everyFace.ToString());
            if (full.Verdict == HearingVerdict.NoPath)
                Assert.That(preset.Verdict, Is.EqualTo(HearingVerdict.NoPath), "the whole slab is more than a jump has\n" + preset);
            else
                Assert.That(everyFace.MaterialLossDb, Is.LessThan(full.MaterialLossDb * 0.9f), everyFace.ToString());
        }

        [Test]
        public void ScaledNoise_FillsOnItsOwn_EvenWhenListenerFieldsCoverEveryone()
        {
            Build(capVent: true);
            NoiseListener ai = Listener(P("A"), HearingPresets.Attentive);
            World.CompleteListenerFields();
            World.AdvanceManualTime(1f);
            World.Tick();

            NoiseEvent walk = World.Emit(P("D") + Feet, Own(HearingPresets.Walk.Create()));
            NoiseEvent jump = World.Emit(P("D") + Feet, Own(HearingPresets.JumpLanding.Create()));
            Assert.That(jump, Is.Not.Null);
            Assert.That(jump.HasOwnField, Is.True, "scale 0.8: not read from the listener field (it is filled from the ear, shared by every noise)");
            Assert.That(jump.UsesListenerFields, Is.False);
            if (walk != null && _listenerFields)
                Assert.That(walk.UsesListenerFields, Is.True);
        }

        /// <summary>A preset's jump with its own loss scale, released and explained for <paramref name="listener"/>.</summary>
        private HearingExplanation Impact(HearingPresets.ProfilePreset preset, float scale, bool downwardOnly, Vector3 feet, NoiseListener listener)
        {
            NoiseProfile profile = Own(preset.Create());
            profile.MaterialLossScale = scale;
            profile.DownwardOnly = downwardOnly;
            World.AdvanceManualTime(1f);
            World.Tick();
            NoiseEvent noise = World.Emit(feet, profile);
            Assert.That(noise, Is.Not.Null);
            World.AdvanceManualTime(0.1f);
            return World.Explain(listener, noise);
        }

        // ---- 6. the street ---------------------------------------------------------------------------------------------------------------

        [Test]
        public void Street_WalkingIsNotHeardInside_GunshotIs()
        {
            Build();
            var street = new Vector3(2f, 0f, 16f); // 10 m from the north wall
            NoiseListener ai = Listener(new Vector3(2f, 0f, 3f), HearingPresets.Attentive);

            HearingExplanation walk = Release(HearingPresets.Walk, street + Feet, ai);
            AssertNotHeardBelow(walk);
            Assert.That(walk.MarginDb, Is.LessThan(-15f), walk.ToString());

            HearingExplanation shot = Release(HearingPresets.Gunshot, street + Feet, ai);
            Assert.That(shot.Verdict, Is.EqualTo(HearingVerdict.Heard), shot.ToString());
            Assert.That(shot.MarginDb, Is.GreaterThan(20f), shot.ToString());
            Assert.That(shot.Faces.Sum(f => f.Db), Is.InRange(40f, 70f), "the outer wall\n" + shot);
        }

        // ---- 7. a generator masks footsteps, not a jump --------------------------------------------------------------------------------

        [Test]
        public void NearAGenerator_WalkingIsMasked_JumpIsNot()
        {
            Build();
            NoiseListener ai = Listener(P("A far"), HearingPresets.Attentive); // ear at (-8, 1.5, 3)
            NoiseEvent generator = World.EmitContinuous(new Vector3(-6f, 0.25f, 1f), BelievabilityFixture.Profile(Own, HearingPresets.Generator));
            Assert.That(generator, Is.Not.Null);
            World.AdvanceManualTime(5f); // past the 2 s attack
            World.Tick();

            HearingExplanation walk = Release(HearingPresets.Walk, new Vector3(-4f, 0f, 3f) + Feet, ai); // 4 m from the ear
            Assert.That(walk.Verdict, Is.EqualTo(HearingVerdict.Masked), walk.ToString());
            Assert.That(walk.MaskedByName, Is.EqualTo("Generator"), walk.ToString());
            Assert.That(walk.EffectiveThresholdDb, Is.InRange(50f, 60f), walk.ToString());

            HearingExplanation jump = Release(HearingPresets.JumpLanding, new Vector3(-4f, 0f, 3f) + Feet, ai);
            Assert.That(jump.Verdict, Is.EqualTo(HearingVerdict.Heard), jump.ToString());
            Assert.That(jump.MarginDb, Is.GreaterThan(10f), jump.ToString());
        }

        // ---- 8. asleep ---------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Asleep_WalkingThreeMetresAwayIsNotHeard_DoorSlamNextRoomIs()
        {
            Build();
            NoiseListener sleeper = Listener(P("A far"), HearingPresets.Asleep);
            Assert.That(sleeper.EffectiveThresholdDb, Is.EqualTo(50f));

            HearingExplanation walk = Release(HearingPresets.Walk, new Vector3(-8f, 0f, 0f) + Feet, sleeper); // 3 m
            Assert.That(walk.Verdict, Is.EqualTo(HearingVerdict.BelowThreshold).Or.EqualTo(HearingVerdict.OutOfRange), "the noise is too quiet for a sleeper to be heard at all\n" + walk);
            Assert.That(walk.StraightLineDistance, Is.InRange(2.8f, 3.6f));
            Assert.That(walk.MarginDb, Is.LessThan(-5f), walk.ToString());

            HearingExplanation slam = Release(HearingPresets.DoorSlam, P("B") + Feet, sleeper);
            Assert.That(slam.Verdict, Is.EqualTo(HearingVerdict.Heard), slam.ToString());
            Assert.That(slam.MarginDb, Is.GreaterThan(10f), slam.ToString());
        }
    }

    /// <summary>What the scenario fixtures share: the preset house, releasing a preset noise and checking Explain against the sampler.</summary>
    internal static class BelievabilityFixture
    {
        /// <summary>The house with the preset materials (the test base destroys them after the test).</summary>
        public static HearingTestHouse.Options PresetHouse(bool capVent, bool closeDoorway) => new()
        {
            Concrete = HearingPresets.ConcreteWall.Create(),
            Drywall = HearingPresets.DrywallPartition.Create(),
            Door = HearingPresets.WoodenDoor.Create(),
            Slab = HearingPresets.FloorSlab.Create(),
            DoorThickness = HearingPresets.WoodenDoor.Thickness,
            CapVent = capVent,
            CloseDoorway = closeDoorway,
        };

        public static NoiseProfile Profile(System.Func<NoiseProfile, NoiseProfile> own, HearingPresets.ProfilePreset preset) => own(preset.Create());

        /// <summary>
        /// Releases a pulse preset, lets the wave arrive (0.1 s) and returns what Explain says. Also checks that the sampler agrees: the
        /// listener hears the event exactly when Explain says Heard, at the same level.
        /// </summary>
        public static HearingExplanation Release(HearingWorld world, System.Func<NoiseProfile, NoiseProfile> own, HearingPresets.ProfilePreset preset,
            Vector3 feet, NoiseListener listener, IReadOnlyList<HeardNoise> heard)
        {
            world.AdvanceManualTime(1f); // earlier pulses are over
            world.Tick();
            NoiseEvent noise = world.Emit(feet, own(preset.Create()));
            if (noise == null)
            {
                // Nobody could hear it at all (out of every listener's straight-line reach): no event is made. Report what the straight line gives.
                float straight = Vector3.Distance(listener.EarPosition, feet);
                float level = preset.LevelDb - 20f * Mathf.Log10(Mathf.Max(1f, straight));
                return new HearingExplanation
                {
                    Verdict = HearingVerdict.OutOfRange,
                    EventName = preset.Name + " (no event: nobody in reach)",
                    Listener = listener,
                    SourceDb = preset.LevelDb,
                    StraightLineDistance = straight,
                    LevelAtEarDb = level,
                    EffectiveThresholdDb = listener.EffectiveThresholdDb,
                    MarginDb = level - listener.EffectiveThresholdDb,
                };
            }

            world.AdvanceManualTime(0.1f);
            HearingExplanation x = world.Explain(listener, noise);

            listener.Refresh();
            HeardNoise? sampled = null;
            for (int i = 0; i < heard.Count; i++)
            {
                if (heard[i].EventId == noise.Id)
                    sampled = heard[i];
            }

            Assert.That(sampled.HasValue, Is.EqualTo(x.IsHeard), $"Explain and Sample disagree ({preset.Name})\n{x}");
            if (sampled.HasValue)
            {
                Assert.That(x.LevelAtEarDb, Is.EqualTo(sampled.Value.LevelDb).Within(0.05f), $"Explain and Sample give another level\n{x}");
                Assert.That(x.EffectiveThresholdDb, Is.EqualTo(sampled.Value.EffectiveThresholdDb).Within(0.05f), $"Explain and Sample give another threshold\n{x}");
                Assert.That(x.PathLength, Is.EqualTo(sampled.Value.PathLength).Within(0.05f), x.ToString());
                Assert.That(x.MaterialLossDb, Is.EqualTo(sampled.Value.MaterialLoss).Within(0.05f), x.ToString());
            }

            return x;
        }
    }

    /// <summary>The presets themselves: the values of the calibration sheet, the loss of every material at its usual thickness.</summary>
    public sealed class HearingPresetTests
    {
        [Test]
        public void MaterialPresets_LoseWhatTheirRealWorldReferenceSays()
        {
            AssertLoss(HearingPresets.DrywallPartition, 33.8f);
            AssertLoss(HearingPresets.ConcreteWall, 55f);
            AssertLoss(HearingPresets.FloorSlab, 55f);
            AssertLoss(HearingPresets.WoodenDoor, 19f);
            AssertLoss(HearingPresets.MetalDoor, 30f);
            AssertLoss(HearingPresets.GarageDoor, 21.5f);
            AssertLoss(HearingPresets.WindowGlass, 29.9f);
            AssertLoss(HearingPresets.Curtain, 3.9f);
        }

        private static void AssertLoss(HearingPresets.MaterialPreset preset, float expectedDb)
        {
            Assert.That(preset.LossDb, Is.EqualTo(expectedDb).Within(0.3f), preset.Name);
            PerceptionMaterialData data = preset.Create();
            try
            {
                Assert.That(data.LossDb(preset.Thickness), Is.EqualTo(preset.LossDb).Within(0.001f), "the inspector formula is the bake's");
                Assert.That(data.Notes, Is.Not.Empty, preset.Name);
                Assert.That(data.name, Is.EqualTo(preset.Name));
            }
            finally
            {
                Object.DestroyImmediate(data);
            }
        }

        [Test]
        public void MaterialFormula_IsTheBakes()
        {
            var grid = ScriptableObject.CreateInstance<HearingGridData>();
            try
            {
                foreach (float s in new[] { 0.5f, 0.9f, 0.95f, 0.995f, 0.999f })
                    Assert.That(HearingGridData.DbPerMetre(s, grid.ReferenceDbPerMetre), Is.EqualTo(grid.DbPerMetre(s)), $"s = {s}");
                Assert.That(float.IsPositiveInfinity(HearingGridData.DbPerMetre(0.999f, 25f)), "blocking");
            }
            finally
            {
                Object.DestroyImmediate(grid);
            }
        }

        [Test]
        public void NoiseProfilePresets_BuildTheCalibratedProfiles()
        {
            foreach (HearingPresets.ProfilePreset preset in HearingPresets.Profiles)
            {
                NoiseProfile profile = preset.Create();
                try
                {
                    Assert.That(profile.LevelDb, Is.EqualTo(preset.LevelDb), preset.Name);
                    Assert.That(profile.MaxRadius, Is.EqualTo(preset.MaxRadius), preset.Name);
                    Assert.That(profile.Mode, Is.EqualTo(preset.Mode), preset.Name);
                    Assert.That(profile.Salience, Is.EqualTo(preset.Salience).Within(0.001f), preset.Name);
                    Assert.That(profile.HabituationHalfLife, Is.EqualTo(preset.HabituationHalfLife), preset.Name);
                    Assert.That(profile.Notes, Is.Not.Empty, preset.Name);
                    if (preset.IsContinuous)
                    {
                        Assert.That(profile.ReleaseSeconds, Is.EqualTo(preset.ReleaseSeconds), preset.Name);
                        Assert.That(profile.EnvelopeSeconds, Is.EqualTo(preset.EnvelopeSeconds).Within(0.001f), preset.Name);
                    }
                    else
                    {
                        Assert.That(profile.EnvelopeSeconds, Is.EqualTo(preset.EnvelopeSeconds).Within(0.001f), preset.Name);
                    }
                }
                finally
                {
                    Object.DestroyImmediate(profile);
                }
            }

            Assert.That(HearingPresets.Profiles.Count, Is.EqualTo(14));
            Assert.That(HearingPresets.Materials.Count, Is.EqualTo(8));
        }

        [Test]
        public void ImpactPresets_PayEightyPercentOfTheLossGoingDown_EveryOtherPresetAllOfIt()
        {
            foreach (HearingPresets.ProfilePreset preset in HearingPresets.Profiles)
            {
                bool impact = preset.Name == "Jump Landing" || preset.Name == "Thrown Object Impact" || preset.Name == "Door Slam";
                Assert.That(preset.MaterialLossScale, Is.EqualTo(impact ? 0.8f : 1f), preset.Name);
                Assert.That(preset.DownwardOnly, Is.True, preset.Name);
                NoiseProfile profile = preset.Create();
                try
                {
                    Assert.That(profile.MaterialLossScale, Is.EqualTo(preset.MaterialLossScale), preset.Name);
                    Assert.That(profile.DownwardOnly, Is.EqualTo(preset.DownwardOnly), preset.Name);
                }
                finally
                {
                    Object.DestroyImmediate(profile);
                }
            }
        }

        [Test]
        public void SleepingListener_DefaultsToThirtyExtraDb()
        {
            var go = new GameObject("Listener (preset test)");
            try
            {
                var listener = go.AddComponent<NoiseListener>();
                Assert.That(listener.AsleepExtraDb, Is.EqualTo(30f));
                HearingPresets.Asleep.Apply(listener);
                Assert.That(listener.EffectiveThresholdDb, Is.EqualTo(50f));
                HearingPresets.Distracted.Apply(listener);
                Assert.That(listener.EffectiveThresholdDb, Is.EqualTo(30f));
                Assert.That(listener.State, Is.EqualTo(SenseState.Awake));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void AssetCommand_WritesEveryPreset_AndResetsThemInPlace()
        {
            const string folder = "Assets/Fixer33/Perception Presets Test";
            bool parentExisted = UnityEditor.AssetDatabase.IsValidFolder("Assets/Fixer33");
            try
            {
                int written = HearingPresetAssets.CreateAll(folder);
                Assert.That(written, Is.EqualTo(HearingPresets.Profiles.Count + HearingPresets.Materials.Count));

                var door = UnityEditor.AssetDatabase.LoadAssetAtPath<PerceptionMaterialData>($"{folder}/{HearingPresetAssets.MaterialsSubfolder}/Wooden Door.asset");
                Assert.That(door, Is.Not.Null);
                Assert.That(door.SoundSuppression, Is.EqualTo(0.95f));
                var gunshot = UnityEditor.AssetDatabase.LoadAssetAtPath<NoiseProfile>($"{folder}/{HearingPresetAssets.ProfilesSubfolder}/Gunshot.asset");
                Assert.That(gunshot, Is.Not.Null);
                Assert.That(gunshot.LevelDb, Is.EqualTo(140f));

                door.SoundSuppression = 0.5f; // tuned by hand, then the command is run again: reset in place
                HearingPresetAssets.CreateAll(folder);
                Assert.That(UnityEditor.AssetDatabase.LoadAssetAtPath<PerceptionMaterialData>($"{folder}/{HearingPresetAssets.MaterialsSubfolder}/Wooden Door.asset"), Is.SameAs(door));
                Assert.That(door.SoundSuppression, Is.EqualTo(0.95f));
            }
            finally
            {
                UnityEditor.AssetDatabase.DeleteAsset(folder);
                if (!parentExisted)
                    UnityEditor.AssetDatabase.DeleteAsset("Assets/Fixer33");
            }
        }
    }

    /// <summary>
    /// <see cref="HearingWorld.Explain"/>: one test per verdict, the numbers it reports, the faces, the recorded history, and that it never
    /// waits for a fill.
    /// </summary>
    public sealed class ExplainTests : HearingTestBase
    {
        private HearingTestHouse _house;

        private Vector3 P(string name) => _house.Points[name];

        private int _savedRequests;

        [SetUp]
        public void Build()
        {
            _savedRequests = HearingWorld.HistoryRequests; // a Hearing Debugger window left open would switch recording on
            HearingWorld.HistoryRequests = 0;
            _house = BuildHouse(Vector3.zero, BelievabilityFixture.PresetHouse(false, false));
            BakeAndLoad(new[] { _house.Volume }, 1f, 5, 20f);
            World.AmbientDb = HearingPresets.QuietHouseAmbientDb;
        }

        [TearDown]
        public void RestoreHistoryRequests() => HearingWorld.HistoryRequests = _savedRequests;

        private NoiseListener Attentive(Vector3 feet)
        {
            NoiseListener listener = AddListener(feet, 20f);
            HearingPresets.Attentive.Apply(listener);
            return listener;
        }

        private NoiseProfile Preset(HearingPresets.ProfilePreset preset) => Own(preset.Create());

        private HearingExplanation Emit(HearingPresets.ProfilePreset preset, Vector3 feet, NoiseListener listener, float wait = 0.1f, Faction faction = null)
        {
            NoiseEvent noise = World.Emit(feet, Preset(preset), null, null, float.NaN, faction);
            Assert.That(noise, Is.Not.Null, "no event");
            World.AdvanceManualTime(wait);
            return World.Explain(listener, noise);
        }

        [Test]
        public void Heard_ReportsTheWholeBreakdown()
        {
            NoiseListener ai = Attentive(P("A far"));
            HearingExplanation x = Emit(HearingPresets.Walk, P("A") + Feet, ai);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Heard), x.ToString());
            Assert.That(x.SourceDb, Is.EqualTo(50f));
            Assert.That(x.StraightLineDistance, Is.EqualTo(Vector3.Distance(P("A") + Feet, P("A far") + Ear)).Within(0.01f));
            Assert.That(x.PathLength, Is.InRange(x.StraightLineDistance - 0.8f, x.StraightLineDistance + 1.5f), x.ToString());
            Assert.That(x.LevelAtEarDb, Is.EqualTo(x.SourceDb - x.DistanceLossDb - x.MaterialLossDb + x.EnvelopeGainDb).Within(0.001f), x.ToString());
            Assert.That(x.DistanceLossDb, Is.EqualTo(20f * Mathf.Log10(x.PathLength)).Within(0.05f), x.ToString());
            Assert.That(x.ListenerThresholdDb, Is.EqualTo(20f));
            Assert.That(x.SleepDb, Is.EqualTo(0f));
            Assert.That(x.AmbientFloorDb, Is.EqualTo(20f).Within(0.001f));
            Assert.That(x.EffectiveThresholdDb, Is.EqualTo(20f));
            Assert.That(x.MarginDb, Is.EqualTo(x.LevelAtEarDb - 20f).Within(0.001f));
            Assert.That(x.PathKind, Is.Not.EqualTo(HearingPathKind.None));
            Assert.That(x.PathPoints.Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(x.ToString(), Does.Contain("Heard").And.Contain("Walk"));
        }

        [Test]
        public void BelowThreshold_AndTheClosedDoorShowsUpInTheFaces()
        {
            NoiseListener ai = Attentive(P("C"));
            HearingExplanation x = Emit(HearingPresets.Walk, P("B") + Feet, ai);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.BelowThreshold), x.ToString());
            Assert.That(x.MarginDb, Is.LessThan(0f));
            Assert.That(x.Faces, Is.Not.Empty, x.ToString());
            Assert.That(x.Faces.Sum(f => f.Db), Is.EqualTo(x.MaterialLossDb).Within(1f), "the faces add up to the material loss\n" + x);
            PathFace door = x.Faces.OrderByDescending(f => f.Db).First();
            Assert.That(door.Db, Is.InRange(14f, 25f), x.ToString());
            Assert.That(Mathf.Abs(door.Position.z - 2f), Is.LessThan(1.1f), $"the closed door is at z = 2\n{x}");
            Assert.That(door.Axis, Is.EqualTo(2), "sound crosses the wall along z\n" + x);
        }

        [Test]
        public void Masked_NamesTheGenerator()
        {
            NoiseListener ai = Attentive(P("A far"));
            World.EmitContinuous(new Vector3(-6f, 0.25f, 1f), Preset(HearingPresets.Generator));
            World.AdvanceManualTime(5f);
            HearingExplanation x = Emit(HearingPresets.Walk, new Vector3(-4f, 0f, 3f) + Feet, ai);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Masked), x.ToString());
            Assert.That(x.MaskedByEventId, Is.Not.Zero);
            Assert.That(x.MaskedByName, Is.EqualTo("Generator"));
            Assert.That(x.MaskerLevelDb, Is.InRange(60f, 70f), x.ToString());
            Assert.That(x.MaskingFloorDb, Is.EqualTo(x.MaskerLevelDb - 10f).Within(0.001f));
            Assert.That(x.EffectiveThresholdDb, Is.EqualTo(x.MaskingFloorDb).Within(0.001f));
            Assert.That(x.LevelAtEarDb, Is.GreaterThan(20f).And.LessThan(x.EffectiveThresholdDb), x.ToString());

            // The generator itself is never masked by itself.
            NoiseEvent generator = World.ActiveEvents.First(e => e.IsContinuous);
            HearingExplanation self = World.Explain(ai, generator);
            Assert.That(self.Verdict, Is.EqualTo(HearingVerdict.Heard), self.ToString());
            Assert.That(self.MaskedByEventId, Is.Zero, self.ToString());
        }

        [Test]
        public void AmbientFloor_RaisesTheThreshold_AndAMuchQuieterNoiseIsMasked()
        {
            World.AmbientDb = 50f; // a noisy room: floor 40
            NoiseListener ai = Attentive(P("A far"));
            HearingExplanation x = Emit(HearingPresets.Walk, P("A") + Feet, ai); // about 38 dB at the ear
            Assert.That(x.AmbientFloorDb, Is.EqualTo(40f));
            Assert.That(x.EffectiveThresholdDb, Is.EqualTo(40f));
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Masked), x.ToString());
            Assert.That(x.MaskedByEventId, Is.Zero, "by the ambient floor, not by an event\n" + x);
        }

        [Test]
        public void NotArrivedYet_ThenHeard()
        {
            NoiseListener ai = Attentive(P("B"));
            NoiseEvent noise = World.Emit(P("A") + Feet, Preset(HearingPresets.JumpLanding));
            HearingExplanation early = World.Explain(ai, noise);
            Assert.That(early.Verdict, Is.EqualTo(HearingVerdict.NotArrivedYet), early.ToString());
            Assert.That(early.ArrivalTime, Is.GreaterThan(early.Time), early.ToString());
            Assert.That(early.ArrivalTime - early.EventStartTime, Is.EqualTo(early.PathLength / 343f).Within(0.002f));

            World.SetManualTime(early.ArrivalTime + 0.05f);
            Assert.That(World.Explain(ai, noise).Verdict, Is.EqualTo(HearingVerdict.Heard));
        }

        [Test]
        public void Ended_WhenTheEnvelopeIsOver_AndWhenTheEventIsGone()
        {
            NoiseListener ai = Attentive(P("A far"));
            NoiseEvent noise = World.Emit(P("A") + Feet, Preset(HearingPresets.Walk));
            World.AdvanceManualTime(0.2f); // the 0.15 s pulse is over at the ear, the event waits for the wave to cover its radius
            HearingExplanation over = World.Explain(ai, noise);
            Assert.That(over.Verdict, Is.EqualTo(HearingVerdict.Ended), over.ToString());
            Assert.That(float.IsNegativeInfinity(over.EnvelopeGainDb), over.ToString());

            World.AdvanceManualTime(5f);
            World.Tick();
            Assert.That(World.IsActive(noise.Id), Is.False);
            HearingExplanation gone = World.Explain(ai, noise);
            Assert.That(gone.Verdict, Is.EqualTo(HearingVerdict.Ended));
            Assert.That(gone.EventEnded);
        }

        [Test]
        public void Deaf_And_IgnoredFaction()
        {
            NoiseListener ai = Attentive(P("A far"));
            NoiseListener second = Attentive(P("A far") + new Vector3(0.5f, 0f, 0f)); // keeps the event alive: it hears everything
            var guards = Own(ScriptableObject.CreateInstance<Faction>());
            ai.IgnoreFaction(guards);
            HearingExplanation ignored = Emit(HearingPresets.Walk, P("A") + Feet, ai, faction: guards);
            Assert.That(ignored.Verdict, Is.EqualTo(HearingVerdict.IgnoredFaction), ignored.ToString());

            NoiseEvent noise = World.LastEvent;
            Assert.That(World.Explain(second, noise).Verdict, Is.EqualTo(HearingVerdict.Heard));
            second.State = SenseState.Deaf;
            Assert.That(World.Explain(second, noise).Verdict, Is.EqualTo(HearingVerdict.Deaf));
        }

        [Test]
        public void OutOfRange_TooFarEvenInAStraightLine()
        {
            NoiseListener near = Attentive(P("A") + new Vector3(1f, 0f, 0f));
            NoiseListener far = Attentive(P("B"));
            NoiseEvent noise = World.Emit(P("A") + Feet, Preset(HearingPresets.Sneak)); // 35 dB, reaches about 5.6 m
            Assert.That(noise, Is.Not.Null);
            World.AdvanceManualTime(0.1f);
            Assert.That(World.Explain(near, noise).Verdict, Is.EqualTo(HearingVerdict.Heard));
            HearingExplanation x = World.Explain(far, noise);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.OutOfRange), x.ToString());
        }

        [Test]
        public void NoPath_WhenTheWallsCostMoreThanTheNoiseHas()
        {
            NoiseListener outside = Attentive(P("Outside"));
            NoiseEvent noise = World.Emit(P("A") + Feet, Preset(HearingPresets.JumpLanding)); // 85 dB: the street is 55 dB of wall away
            World.AdvanceManualTime(0.1f);
            HearingExplanation x = World.Explain(outside, noise);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.NoPath).Or.EqualTo(HearingVerdict.BelowThreshold), x.ToString());
        }

        [Test]
        public void NotFilledYet_InScheduledMode_NeverWaits()
        {
            NoiseListener ai = Attentive(P("B"));
            World.Mode = HearingWorld.FillMode.Scheduled;
            World.ListenerFields = ListenerFieldsMode.Off;
            // Warm up the first scheduled fill and explain of the domain (one-time setup).
            World.Emit(P("A") + Feet, Preset(HearingPresets.Walk));
            World.CompleteAllFills();
            World.ClearEvents();

            GateJob.Open = 0;
            World.FillDependency = new GateJob().Schedule();
            JobHandle.ScheduleBatchedJobs();
            try
            {
                NoiseEvent noise = World.Emit(P("A") + Feet, Preset(HearingPresets.JumpLanding));
                World.AdvanceManualTime(0.1f);
                var timer = Stopwatch.StartNew();
                HearingExplanation x = World.Explain(ai, noise);
                double ms = timer.Elapsed.TotalMilliseconds;
                Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.NotFilledYet), x.ToString());
                Assert.That(noise.IsComplete, Is.False, "Explain waited for the fill");
                Assert.That(ms, Is.LessThan(20.0), "Explain blocked");
            }
            finally
            {
                Interlocked.Exchange(ref GateJob.Open, 1);
                World.FillDependency = default;
            }

            World.CompleteAllFills();
            Assert.That(World.Explain(ai, World.LastEvent).Verdict, Is.EqualTo(HearingVerdict.Heard));
        }

        [Test]
        public void IndoorSource_OutdoorListener_LeavesThroughTheWall()
        {
            World.ListenerFields = ListenerFieldsMode.Off;
            NoiseListener street = Attentive(P("Outside"));
            HearingExplanation x = Emit(HearingPresets.Gunshot, new Vector3(2f, 0f, 3f) + Feet, street);
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Heard), x.ToString());
            Assert.That(x.PathKind, Is.EqualTo(HearingPathKind.Exit), x.ToString());
            PathFace wall = x.Faces.OrderByDescending(f => f.Db).First();
            Assert.That(wall.Kind, Is.EqualTo(PathFaceKind.ExitFace), x.ToString());
            Assert.That(wall.Db, Is.InRange(45f, 62f), x.ToString());
        }

        [Test]
        public void OutdoorSource_OutdoorListener_IsAStraightLine()
        {
            NoiseListener street = Attentive(P("Outside"));
            HearingExplanation x = Emit(HearingPresets.Run, new Vector3(0f, 0f, 14f) + Feet, street);
            Assert.That(x.PathKind, Is.EqualTo(HearingPathKind.OutdoorStraightLine), x.ToString());
            Assert.That(x.Verdict, Is.EqualTo(HearingVerdict.Heard), x.ToString());
            Assert.That(x.MaterialLossDb, Is.Zero);
            Assert.That(x.Faces, Is.Empty);
            Assert.That(x.PathLength, Is.EqualTo(x.StraightLineDistance).Within(0.01f));
        }

        [Test]
        public void ListenerField_And_OwnField_GiveTheSameAnswer()
        {
            NoiseListener ai = Attentive(P("C"));
            World.ListenerFields = ListenerFieldsMode.On;
            HearingExplanation viaListener = Emit(HearingPresets.Walk, P("B") + Feet, ai); // a walk fits inside the listener field
            Assert.That(viaListener.PathKind, Is.EqualTo(HearingPathKind.ListenerField), viaListener.ToString());

            World.ClearEvents();
            World.ListenerFields = ListenerFieldsMode.Off;
            World.Tick();
            HearingExplanation viaOwn = Emit(HearingPresets.Walk, P("B") + Feet, ai);
            Assert.That(viaOwn.PathKind, Is.EqualTo(HearingPathKind.EventField), viaOwn.ToString());
            if (viaOwn.Verdict == HearingVerdict.NoPath)
                Assert.That(viaListener.IsHeard, Is.False, $"{viaListener}\n{viaOwn}"); // the sized fill never reached the ear: nothing the listener field found is above the threshold either
            else
                Assert.That(viaOwn.LevelAtEarDb, Is.EqualTo(viaListener.LevelAtEarDb).Within(1.5f), $"{viaListener}\n{viaOwn}");
        }

        // ---- the recorded history ----------------------------------------------------------------------------------------------------------

        [Test]
        public void History_IsKeptOnlyWhileRecording_AndKeepsWhatWasHeardAfterTheEventEnds()
        {
            NoiseListener ai = Attentive(P("A far"));
            World.Emit(P("A") + Feet, Preset(HearingPresets.Walk));
            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.ExplainHistory(ai), Is.Empty, "not recording");

            World.RecordExplanations = true;
            World.AdvanceManualTime(1f);
            World.Tick();
            NoiseEvent noise = World.Emit(P("A") + Feet, Preset(HearingPresets.Walk));
            World.AdvanceManualTime(0.1f);
            World.Tick();
            Assert.That(World.ExplainHistory(ai), Has.Count.EqualTo(1));
            Assert.That(World.ExplainHistory(ai)[0].EventId, Is.EqualTo(noise.Id));
            Assert.That(World.ExplainHistory(ai)[0].Verdict, Is.EqualTo(HearingVerdict.Heard));

            World.AdvanceManualTime(5f);
            World.Tick();
            World.Tick();
            HearingExplanation kept = World.ExplainHistory(ai)[0];
            Assert.That(kept.Verdict, Is.EqualTo(HearingVerdict.Heard), "the last explanation that had a path is kept");
            Assert.That(kept.EventEnded);

            World.RecordExplanations = false;
            World.AdvanceManualTime(1f);
            World.Emit(P("A") + Feet, Preset(HearingPresets.Walk));
            World.Tick();
            Assert.That(World.ExplainHistory(ai), Has.Count.EqualTo(1), "recording off: nothing added");
        }

        [Test]
        public void History_IsABoundedRing_AndDroppedNoisesAreListed()
        {
            NoiseListener ai = Attentive(P("A far"));
            World.RecordExplanations = true;
            for (int i = 0; i < HearingWorld.ExplainHistoryCapacity + 5; i++)
            {
                World.AdvanceManualTime(1f);
                World.Tick();
                World.Emit(P("A") + Feet, Preset(HearingPresets.Walk));
                World.AdvanceManualTime(0.1f);
                World.Tick();
            }

            Assert.That(World.ExplainHistory(ai), Has.Count.EqualTo(HearingWorld.ExplainHistoryCapacity));

            // Nobody within reach of a sneak 60 m away: no event, but the debugger can list that it happened.
            Assert.That(World.Emit(P("A") + Feet + new Vector3(0f, 0f, 500f), Preset(HearingPresets.Sneak)), Is.Null);
            Assert.That(World.DroppedNoises, Has.Count.EqualTo(1));
            Assert.That(World.DroppedNoises[0].Name, Is.EqualTo("Sneak"));
            World.ClearExplainHistory();
            Assert.That(World.ExplainHistory(ai), Is.Empty);
            Assert.That(World.DroppedNoises, Is.Empty);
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
