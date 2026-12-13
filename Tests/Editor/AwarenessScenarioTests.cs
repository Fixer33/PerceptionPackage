using System.Collections.Generic;
using Fixer33.Perception.Awareness;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Hearing;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Believability of the awareness layer on real vision (design 9): a <see cref="StagedMeter"/> on a viewer built by <see cref="VisionTestRoom"/> (at the
    /// origin looking along +Z, default cones, a scan every tick, manual clocks for the world and the awareness). A clear player in front of the civilian
    /// alarms it in about a second, a head over a crate takes about four, and out of sight the meter holds five seconds, then drains over eight.
    /// </summary>
    public class AwarenessVisionScenarios
    {
        private VisionWorld _world;
        private VisionTestRoom _room;
        private VisionConeProfile _profile;
        private VisionViewer _viewer;
        private PerceptionAwareness _awareness;
        private StagedMeter _meter;

        [SetUp]
        public void SetUp()
        {
            _world = new GameObject("Vision World (test)").AddComponent<VisionWorld>();
            _world.Mode = VisionWorld.ScanMode.Immediate;
            _world.MakeCurrent();
            _world.SetManualTime(0f);
            _room = VisionTestRoom.Build(Vector3.zero);
            _profile = _room.CreateProfile();
            VisionDebugDraw.Enabled = false;
            VisionDebugDraw.DrawInGameView = false;
            _viewer = _room.AddViewer(Vector3.zero, 0f, _profile, "Civilian");
            _awareness = _viewer.gameObject.AddComponent<PerceptionAwareness>();
            _meter = new StagedMeter();
            _awareness.Model = _meter;
            _awareness.SetManualTime(0f);
            Assert.That(_awareness.Plug(), Is.EqualTo(1), "the viewer; there is no listener on this object");
        }

        [TearDown]
        public void TearDown()
        {
            _awareness.Unplug();
            VisionDebugDraw.Enabled = false;
            _room.Dispose();
            _world.ReleaseBuffers();
            Object.DestroyImmediate(_world.gameObject);
        }

        /// <summary>One frame: the world scans and collects (the stimuli reach the sink), then the awareness ticks, both on the same clock.</summary>
        private void Step(float dt)
        {
            _world.AdvanceManualTime(dt);
            _world.Tick();
            _world.Collect();
            _awareness.AdvanceManualTime(dt);
            _awareness.Tick();
        }

        private void Register()
        {
            _room.Register();
            _awareness.Tick(); // starts the awareness clock
        }

        /// <summary>Steps until stage <paramref name="stage"/> is reached (or <paramref name="limit"/> seconds pass); the time of the first frame at that stage, or -1.</summary>
        private float TimeToStage(int stage, float dt, float limit = 12f)
        {
            float at = -1f;
            void OnChange(AwarenessChange change)
            {
                if (change.Stage >= stage && at < 0f)
                    at = _awareness.Now;
            }

            _awareness.StageChanged += OnChange;
            try
            {
                for (float t = 0f; t < limit && at < 0f; t += dt)
                    Step(dt);
            }
            finally
            {
                _awareness.StageChanged -= OnChange;
            }

            return at;
        }

        [TestCase(30f)]
        [TestCase(60f)]
        [TestCase(144f)]
        public void PlayerInFront_AtFullClarity_AlarmsInAboutASecond_AtAnyFrameRate(float hz)
        {
            VisionTarget player = _room.AddHumanoid(new Vector3(0f, 0f, 3f), "Player");
            Register();
            float dt = 1f / hz;

            Step(dt);
            Assert.That(_viewer.TryGetVisible(player, out VisibleTarget seen), Is.True);
            Assert.That(seen.Clarity, Is.GreaterThan(0.8f), "a clear view");
            float expected = _meter.FillSeconds(_meter.Vision, seen.Clarity); // 1 s at clarity 1, a little more below
            Assert.That(expected, Is.InRange(1f, 1.7f));

            float alarmedAt = TimeToStage(2, dt);
            Assert.That(alarmedAt, Is.GreaterThan(0f), "alarmed");
            Assert.That(alarmedAt, Is.EqualTo(dt + expected).Within(dt + 0.04f), "the first sighting is the first frame; the rest is the fill time");
            Assert.That(_awareness.TryGet(player, out AwarenessEntry entry), Is.True);
            Assert.That(entry.LastKind, Is.EqualTo(StimulusKind.Seen));
            Assert.That(entry.Value, Is.EqualTo(1f));
        }

        [Test]
        public void OnlyTheHeadOverACrate_FarFromClear_TakesAboutFourSeconds()
        {
            _room.AddCrate(2f, 1.5f);
            VisionTarget player = _room.AddHumanoid(new Vector3(0f, 0f, 3f), "Player");
            Register();
            const float dt = 0.05f;

            Step(dt);
            Assert.That(_viewer.TryGetVisible(player, out VisibleTarget seen), Is.True);
            Assert.That(seen.Clarity, Is.InRange(0.05f, 0.3f), "only the head shows");
            float expected = _meter.FillSeconds(_meter.Vision, seen.Clarity);
            Assert.That(expected, Is.InRange(3f, 3.9f), "nearly the worst case");

            float alarmedAt = TimeToStage(2, dt);
            Assert.That(alarmedAt, Is.EqualTo(dt + expected).Within(dt + 0.05f));
            Assert.That(alarmedAt, Is.GreaterThan(3f));
        }

        [Test]
        public void OutOfSight_TheMeterHoldsFiveSeconds_ThenDrainsOverEight()
        {
            VisionTarget player = _room.AddHumanoid(new Vector3(0f, 0f, 3f), "Player");
            Register();
            const float dt = 0.05f;
            Assert.That(TimeToStage(2, dt), Is.GreaterThan(0f));
            for (int i = 0; i < 10; i++)
                Step(dt); // still in view, the meter is full

            // The player steps behind the civilian: nothing is seen from now on.
            player.transform.position = new Vector3(0f, 0f, -3f);
            Physics.SyncTransforms();
            Step(dt);
            Assert.That(_viewer.TryGetVisible(player, out _), Is.False);
            Assert.That(_awareness.TryGet(player, out AwarenessEntry entry), Is.True);
            float end = entry.LastStimulusTime + _meter.StimulusTimeout; // the last sighting runs out

            RunTo(end + 4.8f, dt);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Value, Is.GreaterThan(0.999f), "held while the last sighting is fresh in mind");
            Assert.That(entry.Stage, Is.EqualTo(2));

            RunTo(end + 5f + 4f, dt);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Value, Is.EqualTo(0.5f).Within(0.03f), "half drained after 4 of the 8 seconds");

            RunTo(end + 13.3f, dt);
            Assert.That(_awareness.TryGet(player, out _), Is.False, "forgotten");
            Assert.That(_awareness.HighestStage, Is.EqualTo(0));
        }

        private void RunTo(float time, float dt)
        {
            while (_awareness.Now < time - dt * 0.5f)
                Step(dt);
        }

        [Test]
        public void ALampInView_FillsNothingByDefault_ABeamOnTheEyeFillsTheMeter()
        {
            // The kinds reach the model through the viewer's stimuli: a lit-by-beam stimulus is not a character in view.
            var beam = new SeenLight { IsBeam = true, InView = true, Strength = 1f, Time = 0.1f }.ToStimulus();
            var lamp = new SeenLight { IsBeam = false, InView = true, Strength = 1f, Time = 0.1f }.ToStimulus();
            GameObject flashlight = new("Flashlight");
            GameObject streetLamp = new("Street lamp");
            try
            {
                beam.Source = flashlight;
                lamp.Source = streetLamp;
                _awareness.Receive(in beam);
                _awareness.Receive(in lamp);
                Assert.That(_awareness.TryGet(flashlight, out AwarenessEntry lit), Is.True);
                Assert.That(lit.LastKind, Is.EqualTo(StimulusKind.LitByBeam));
                Assert.That(_awareness.TryGet(streetLamp, out _), Is.False, "light in view is off in the staged meter");
            }
            finally
            {
                Object.DestroyImmediate(flashlight);
                Object.DestroyImmediate(streetLamp);
            }
        }
    }

    /// <summary>
    /// Believability of awareness on real hearing: a listener with an awareness meter on the same object, noises from the world's straight-line backend
    /// (open air) in the world's manual time. A jump heard behind the listener raises the meter although nothing is seen.
    /// </summary>
    public sealed class AwarenessHearingScenarios : HearingTestBase
    {
        private PerceptionAwareness _awareness;
        private StagedMeter _meter;
        private NoiseListener _listener;

        [SetUp]
        public void Prepare()
        {
            BakeOpenAir(20f);
            _listener = AddListener(new Vector3(0f, -1.5f, 0f), 20f); // ear at the origin
            _awareness = _listener.gameObject.AddComponent<PerceptionAwareness>();
            _meter = new StagedMeter();
            _awareness.Model = _meter;
            _awareness.SetManualTime(0f);
            Assert.That(_awareness.Plug(), Is.EqualTo(1), "the listener");
            _awareness.Tick();
        }

        [TearDown]
        public void Unplug()
        {
            if (_awareness != null)
                _awareness.Unplug();
        }

        private void Step(float dt)
        {
            World.AdvanceManualTime(dt);
            _listener.Refresh();
            _awareness.AdvanceManualTime(dt);
            _awareness.Tick();
        }

        private void RunTo(float time, float dt)
        {
            while (World.Now < time - dt * 0.5f)
                Step(dt);
        }

        [Test]
        public void AJumpHeardBehind_RaisesTheMeter_AndASecondOneMakesTheListenerSuspicious()
        {
            var player = Own(new GameObject("Player"));
            Vector3 behind = new(0f, 0f, -6f);
            const float dt = 0.05f;

            // 80 dB at 6 m: 64 dB at the ear, 44 above the threshold: a full-strength noise, salience 0.8 (a jump).
            World.Emit(behind, 80f, 200f, 1f, 0.8f, player);
            RunTo(1.5f, dt);

            Assert.That(_awareness.TryGet(player, out AwarenessEntry entry), Is.True, "heard");
            Assert.That(entry.LastKind, Is.EqualTo(StimulusKind.Heard));
            Assert.That(entry.LastSalience, Is.EqualTo(0.8f).Within(1e-4f));
            // Quality 0.8: hearing fills in lerp(2, 8, 0.2) = 3.2 s. The noise is heard for 1 s, each sample counts 0.3 s more.
            float rate = 1f / _meter.FillSeconds(_meter.Hearing, 0.8f);
            Assert.That(entry.Value, Is.EqualTo(rate * 1.3f).Within(0.04f));
            Assert.That(entry.Value, Is.GreaterThan(0.2f));
            Assert.That(entry.Stage, Is.EqualTo(0), "one jump does not alert anyone");
            Assert.That((entry.Position - behind).magnitude, Is.LessThan(0.5f), "it knows where it came from");

            // A second jump from the same player, and the meter passes Suspicious (0.5).
            World.Emit(behind, 80f, 200f, 1f, 0.8f, player);
            RunTo(3f, dt);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Value, Is.EqualTo(rate * 2.6f).Within(0.06f));
            Assert.That(entry.Stage, Is.EqualTo(1));
            Assert.That(_awareness.Model.StageName(entry.Stage), Is.EqualTo("Suspicious"));
        }

        [Test]
        public void ANoiseTooFaintToHear_LeavesNoTrace()
        {
            var player = Own(new GameObject("Player"));
            World.Emit(new Vector3(0f, 0f, -40f), 40f, 200f, 1f, 0.8f, player); // 40 dB at 40 m: 8 dB at the ear, under the 20 dB threshold
            RunTo(1.5f, 0.05f);
            Assert.That(_awareness.Count, Is.EqualTo(0));
        }
    }
}
