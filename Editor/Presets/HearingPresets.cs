using System.Collections.Generic;
using Fixer33.Perception.Hearing;
using UnityEngine;

namespace Fixer33.Perception.Editor
{
    /// <summary>
    /// The calibrated values of design 6.9 as a code table: noise profiles, materials, listeners, with the real-world reference each was
    /// set from. The tests build their scenarios from it and the "Create Hearing Presets" command turns it into assets.
    /// Levels are A-weighted peaks at 1 m, game-scaled. A material loses <c>25 s / (1 - s)</c> dB per metre, so a preset is picked by
    /// the loss of the whole element at its usual thickness (<see cref="MaterialPreset.LossDb"/>).
    /// </summary>
    internal static class HearingPresets
    {
        /// <summary>Background noise of a quiet house (fridge hum), dB: the world's AmbientDb the presets are calibrated for.</summary>
        public const float QuietHouseAmbientDb = 30f;

        public const float MaskingMarginDb = 10f;

        public readonly struct ProfilePreset
        {
            public readonly string Name;
            public readonly float LevelDb;
            public readonly float MaxRadius;
            public readonly NoiseMode Mode;

            /// <summary>Pulse: its length. Continuous: the attack (0 = full level at once).</summary>
            public readonly float EnvelopeSeconds;

            public readonly float ReleaseSeconds;
            public readonly float Salience;
            public readonly float HabituationHalfLife;
            public readonly string Note;

            /// <summary>Share of each face's loss the noise pays (1 = all, airborne only).</summary>
            public readonly float MaterialLossScale;

            /// <summary>The scale applies only to faces crossed going down.</summary>
            public readonly bool DownwardOnly;

            public ProfilePreset(string name, float levelDb, float maxRadius, NoiseMode mode, float envelopeSeconds, float releaseSeconds,
                float salience, float habituationHalfLife, string note, float materialLossScale = 1f, bool downwardOnly = true)
            {
                MaterialLossScale = materialLossScale;
                DownwardOnly = downwardOnly;
                Name = name;
                LevelDb = levelDb;
                MaxRadius = maxRadius;
                Mode = mode;
                EnvelopeSeconds = envelopeSeconds;
                ReleaseSeconds = releaseSeconds;
                Salience = salience;
                HabituationHalfLife = habituationHalfLife;
                Note = note;
            }

            public bool IsContinuous => Mode == NoiseMode.Continuous;

            /// <summary>A new profile (a transient object: save it or destroy it). Pulses are flat at full level for their length.</summary>
            public NoiseProfile Create()
            {
                NoiseProfile profile = ScriptableObject.CreateInstance<NoiseProfile>();
                profile.name = Name;
                Apply(profile);
                return profile;
            }

            public void Apply(NoiseProfile profile)
            {
                profile.LevelDb = LevelDb;
                profile.MaxRadius = MaxRadius;
                profile.Mode = Mode;
                profile.Envelope = IsContinuous
                    ? (EnvelopeSeconds > 0f ? AnimationCurve.Linear(0f, 0f, EnvelopeSeconds, 1f) : AnimationCurve.Constant(0f, 0f, 1f))
                    : AnimationCurve.Constant(0f, EnvelopeSeconds, 1f);
                profile.ReleaseSeconds = ReleaseSeconds;
                profile.Salience = Salience;
                profile.HabituationHalfLife = HabituationHalfLife;
                profile.MaterialLossScale = MaterialLossScale;
                profile.DownwardOnly = DownwardOnly;
                profile.Notes = Note;
            }
        }

        public readonly struct MaterialPreset
        {
            public readonly string Name;
            public readonly float Suppression;

            /// <summary>The usual thickness of the element, m (the box a level designer draws).</summary>
            public readonly float Thickness;

            public readonly string Note;

            public MaterialPreset(string name, float suppression, float thickness, string note)
            {
                Name = name;
                Suppression = suppression;
                Thickness = thickness;
                Note = note;
            }

            /// <summary>Loss of the whole element at its usual thickness, dB.</summary>
            public float LossDb => HearingGridData.DbPerMetre(Suppression, HearingGridData.DefaultReferenceDbPerMetre) * Thickness;

            public PerceptionMaterialData Create()
            {
                PerceptionMaterialData data = PerceptionMaterialData.Create(Suppression, Name);
                data.Notes = Note;
                return data;
            }

            public void Apply(PerceptionMaterialData data)
            {
                data.SoundSuppression = Suppression;
                data.Notes = Note;
            }
        }

        public readonly struct ListenerPreset
        {
            public readonly string Name;
            public readonly float ThresholdDb;
            public readonly float AsleepExtraDb;
            public readonly SenseState State;
            public readonly string Note;

            public ListenerPreset(string name, float thresholdDb, float asleepExtraDb, SenseState state, string note)
            {
                Name = name;
                ThresholdDb = thresholdDb;
                AsleepExtraDb = asleepExtraDb;
                State = state;
                Note = note;
            }

            public void Apply(NoiseListener listener)
            {
                listener.ThresholdDb = ThresholdDb;
                listener.AsleepExtraDb = AsleepExtraDb;
                listener.State = State;
            }

            /// <summary>The threshold a noise has to beat in a quiet house (ambient 30, margin 10), dB.</summary>
            public float EffectiveDb => Mathf.Max(ThresholdDb + (State == SenseState.Asleep ? AsleepExtraDb : 0f), QuietHouseAmbientDb - MaskingMarginDb);
        }

        // ---- noise profiles -----------------------------------------------------------------------------------------------------

        private static ProfilePreset Pulse(string name, float db, float radius, float length, float salience, string note, float lossScale = 1f) =>
            new(name, db, radius, NoiseMode.Pulse, length, 0f, salience, 0f, note, lossScale);

        /// <summary>
        /// Impacts that also travel through the structure (slab, frame) pay 0.8 of a face's loss when they cross it going down (DownwardOnly):
        /// a slab of 55 dB airborne costs them 44 dB. Going up or sideways they pay all of it, like a voice. Structure-borne impact sound is
        /// carried best downward from the impact point, and a floor's impact rating (IIC / Lnw) is a downward figure.
        /// </summary>
        private const float ImpactLossScale = 0.8f;

        // Pulses have no habituation: every footstep or impact is a new event. MaxRadius is a performance cap only.
        public static readonly ProfilePreset Walk = Pulse("Walk", 50f, 40f, 0.15f, 0.15f, "Shoed footfall on wood or tile, 45-55 dBA at 1 m.");
        public static readonly ProfilePreset Sneak = Pulse("Sneak", 35f, 10f, 0.20f, 0.05f, "Soft-soled or careful step, 30-40 dBA.");
        public static readonly ProfilePreset Run = Pulse("Run", 62f, 60f, 0.15f, 0.30f, "Running steps, 60-70 dBA.");
        public static readonly ProfilePreset JumpLanding = Pulse("Jump Landing", 85f, 80f, 0.35f, 0.60f, "Heavy landing on a hard floor, 80-90 dBA. Structure-borne: pays 0.8 of the loss of every face it crosses going down (a slab 55 dB airborne = 44 dB), all of it up or sideways.", ImpactLossScale);
        public static readonly ProfilePreset ThrownImpact = Pulse("Thrown Object Impact", 80f, 80f, 0.25f, 0.60f, "Bottle, can or brick hitting a floor, 75-85 dBA. Structure-borne: 0.8 of the loss of faces crossed going down, full loss otherwise.", ImpactLossScale);
        public static readonly ProfilePreset DoorOpen = Pulse("Door Open", 45f, 25f, 0.60f, 0.30f, "Latch click and hinge, 40-50 dBA.");
        public static readonly ProfilePreset DoorClose = Pulse("Door Close", 60f, 50f, 0.30f, 0.40f, "Normal close, 55-65 dBA.");
        public static readonly ProfilePreset DoorSlam = Pulse("Door Slam", 98f, 100f, 0.40f, 0.90f, "Hard slam, 90-100 dBA. Shakes the frame: 0.8 of the loss of faces crossed going down, full loss otherwise.", ImpactLossScale);
        public static readonly ProfilePreset GlassBreak = Pulse("Glass Break", 100f, 120f, 1.20f, 0.90f, "Bottle 90-100 dBA, a window pane up to 105 dBA.");
        public static readonly ProfilePreset Shout = Pulse("Shout", 100f, 150f, 1.00f, 1.00f, "Shouting, 90-100 dBA at 1 m.");
        public static readonly ProfilePreset Gunshot = Pulse("Gunshot", 140f, 300f, 0.50f, 1.00f, "Pistol about 160 dB peak, about 140 dBA; game-scaled, not literal.");

        /// <summary>Continuous: call SetLevel every frame with the voice amplitude.</summary>
        public static readonly ProfilePreset Voice = new("Normal Voice", 60f, 40f, NoiseMode.Continuous, 0.1f, 0.3f, 0.30f, 20f,
            "Conversation, 55-65 dBA. Continuous: SetLevel every frame with the amplitude.");

        public static readonly ProfilePreset Generator = new("Generator", 75f, 80f, NoiseMode.Continuous, 2.0f, 3.0f, 0.00f, 0f,
            "Portable generator, 60-70 dBA at 7 m = 75-85 dBA at 1 m. Salience 0: it never startles, it only masks.");

        public static readonly ProfilePreset AlarmClock = new("Alarm Clock", 80f, 60f, NoiseMode.Continuous, 0f, 0.2f, 1.00f, 8f,
            "Alarm clock, 75-85 dBA at 1 m. Startles the first AI that hears it, which then gets used to it (half-life 8 s).");

        public static readonly IReadOnlyList<ProfilePreset> Profiles = new[]
        {
            Walk, Sneak, Run, JumpLanding, ThrownImpact, DoorOpen, DoorClose, DoorSlam, GlassBreak, Shout, Voice, Gunshot, Generator, AlarmClock,
        };

        // ---- materials ----------------------------------------------------------------------------------------------------------
        // dB per metre = 25 s / (1 - s); the loss of the element is that times its real thickness. s >= 0.999 blocks.

        public static readonly MaterialPreset DrywallPartition = new("Drywall Partition", 0.90f, 0.15f,
            "Single-stud partition, two boards: STC 33-38 (insulated double stud 45). 15 cm = 33.8 dB.");

        public static readonly MaterialPreset ConcreteWall = new("Brick Concrete Wall", 0.88f, 0.30f,
            "300 mm plastered brick or 200 mm concrete: STC 55-58. 30 cm = 55 dB.");

        public static readonly MaterialPreset FloorSlab = new("Floor Slab", 0.88f, 0.30f,
            "Airborne STC 55 for concrete, the real value. Impacts (jump, thrown, door slam) also travel through the structure: their profiles pay 0.8 of it going down (44 dB), see Material Loss Scale. 30 cm = 55 dB.");

        public static readonly MaterialPreset WoodenDoor = new("Wooden Door", 0.95f, 0.04f,
            "Solid-core interior door STC 25-30, hollow-core 17-20; installed with gaps about 20. 4 cm = 19 dB.");

        public static readonly MaterialPreset MetalDoor = new("Metal Door", 0.96f, 0.05f, "Insulated steel door, STC 28-32. 5 cm = 30 dB.");

        public static readonly MaterialPreset GarageDoor = new("Garage Door", 0.945f, 0.05f, "Insulated sectional door, STC 20-25. 5 cm = 21.5 dB.");

        public static readonly MaterialPreset WindowGlass = new("Window Glass", 0.995f, 0.006f,
            "Single 6 mm pane, STC 28-31. The model is linear in thickness, so thicker glass is overstated (real 10 mm is about 33 dB): lower the suppression for thick panes. 6 mm = 30 dB.");

        public static readonly MaterialPreset Curtain = new("Curtain", 0.94f, 0.01f, "Heavy drapes, 3-8 dB. 1 cm = 3.9 dB.");

        public static readonly IReadOnlyList<MaterialPreset> Materials = new[]
        {
            DrywallPartition, ConcreteWall, FloorSlab, WoodenDoor, MetalDoor, GarageDoor, WindowGlass, Curtain,
        };

        // ---- listeners ----------------------------------------------------------------------------------------------------------

        public static readonly ListenerPreset Attentive = new("Attentive", 20f, NoiseListener.DefaultAsleepExtraDb, SenseState.Awake,
            "Alert listener in a 30 dBA room: the ambient floor (30 - 10) equals the threshold.");

        public static readonly ListenerPreset Distracted = new("Distracted", 30f, NoiseListener.DefaultAsleepExtraDb, SenseState.Awake,
            "Busy, a TV murmuring, headphones: 10 dB less sensitive.");

        public static readonly ListenerPreset Asleep = new("Asleep", 20f, 30f, SenseState.Asleep,
            "Awakening to noise at about 40-55 dBA LAmax (WHO 42): 20 + 30 = 50 dB at the ear.");

        public static readonly IReadOnlyList<ListenerPreset> Listeners = new[] { Attentive, Distracted, Asleep };
    }
}
