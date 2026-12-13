using System;
using System.Collections.Generic;
using Fixer33.Perception.Awareness;
using Fixer33.Perception.Hearing;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// The awareness layer (design 9) on injected stimuli, with a manual clock: the shipped models (accumulate and forget, staged meter, aggression), stages
    /// and their events, hold and drain, panic, keys, Set / Forget / Clear, frame-rate independence, the stimulus memory and its ring buffer, sink wiring and
    /// allocations. Scans are simulated: a stimulus every <c>scanInterval</c> seconds with the time of the scan, delivered in the frame it falls in, before
    /// that frame's tick (the way the vision world delivers).
    /// </summary>
    public class AwarenessTests
    {
        private readonly List<Object> _owned = new();
        private PerceptionAwareness _awareness;

        [SetUp]
        public void SetUp()
        {
            var go = Own(new GameObject("Awareness (test)"));
            _awareness = go.AddComponent<PerceptionAwareness>();
            _awareness.SetManualTime(0f);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (Object owned in _owned)
            {
                if (owned != null)
                    Object.DestroyImmediate(owned);
            }

            _owned.Clear();
        }

        private T Own<T>(T obj) where T : Object
        {
            _owned.Add(obj);
            return obj;
        }

        private GameObject Source(string name = "Source") => Own(new GameObject(name));

        private static Stimulus Seen(Object source, float clarity, float time) => new()
        {
            Sense = StimulusSense.Vision, Kind = StimulusKind.Seen, Source = source, Strength = clarity, Time = time,
        };

        private static Stimulus Heard(Object source, float dbAbove, float salience, float time) => new()
        {
            Sense = StimulusSense.Hearing, Kind = StimulusKind.Heard, Source = source, Strength = dbAbove, Salience = salience, Time = time,
        };

        private static Stimulus Of(StimulusKind kind, Object source, float strength, float time) => new()
        {
            Sense = kind == StimulusKind.Heard ? StimulusSense.Hearing : StimulusSense.Vision, Kind = kind, Source = source, Strength = strength, Salience = 1f, Time = time,
        };

        /// <summary>Runs the clock and the ticks at <c>hz</c>, with a scan every <c>scanInterval</c> seconds, from where it stopped.</summary>
        private sealed class Driver
        {
            private readonly PerceptionAwareness _awareness;
            private readonly float _hz;
            private readonly float _scanInterval;
            private int _frame;
            private int _scan = 1;

            public Driver(PerceptionAwareness awareness, float hz, float scanInterval = 0.1f)
            {
                _awareness = awareness;
                _hz = hz;
                _scanInterval = scanInterval;
                awareness.SetManualTime(0f);
                awareness.Tick(); // starts the clock
            }

            public float Time => _frame / _hz;

            /// <summary>Ticks until <paramref name="until"/> seconds; <paramref name="scan"/> is called with the time of every scan that falls in (it may send stimuli).</summary>
            public void RunUntil(float until, Action<float> scan)
            {
                while ((_frame + 1) / _hz <= until + 1e-4f)
                {
                    _frame++;
                    float t = _frame / _hz;
                    _awareness.SetManualTime(t);
                    while (_scan * _scanInterval <= t + 1e-5f)
                    {
                        scan?.Invoke(_scan * _scanInterval);
                        _scan++;
                    }

                    _awareness.Tick();
                }
            }
        }

        private static StagedMeter Staged(Action<StagedMeter> setup = null)
        {
            var model = new StagedMeter();
            setup?.Invoke(model);
            return model;
        }

        // ---- accumulate and forget ---------------------------------------------------------------------------------------------------------

        [TestCase(30f)]
        [TestCase(60f)]
        [TestCase(144f)]
        public void AccumulateAndForget_RisesByGainTimesClarityPerSecond_HoldsThenForgets(float hz)
        {
            _awareness.Model = new AccumulateAndForget(); // vision 0.5 / s, hold 2 s, forget 0.1 / s
            GameObject player = Source("Player");
            var driver = new Driver(_awareness, hz);

            // Seen at clarity 1 by scans 0.1 .. 1.0: each counts for 0.3 s, so the input runs 0.1 .. 1.3 = 1.2 s of 0.5 / s.
            driver.RunUntil(1.3f, t => { if (t <= 1.001f) _awareness.Receive(Seen(player, 1f, t)); });
            Assert.That(_awareness.TryGet(player, out AwarenessEntry entry), Is.True);
            Assert.That(entry.Value, Is.EqualTo(0.6f).Within(0.004f));
            Assert.That(_awareness.Highest, Is.EqualTo(entry.Value));

            driver.RunUntil(3.3f, null);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Value, Is.EqualTo(0.6f).Within(0.004f), "held for 2 s");

            driver.RunUntil(6.3f, null);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Value, Is.EqualTo(0.3f).Within(0.004f), "then 0.1 per second");

            driver.RunUntil(9.4f, null);
            Assert.That(_awareness.Count, Is.EqualTo(0), "forgotten and dropped");
            Assert.That(_awareness.Highest, Is.EqualTo(0f));
        }

        [TestCase(30f)]
        [TestCase(144f)]
        public void AccumulateAndForget_Hearing_UsesDbAboveThresholdTimesSalience_NotRawDb(float hz)
        {
            _awareness.Model = new AccumulateAndForget(); // hearing 0.5 / s, scale 30 dB
            GameObject noise = Source("Noise");
            var driver = new Driver(_awareness, hz);

            // 15 dB above the threshold = 0.5 of the scale, salience 0.5: quality 0.25. One sample at 1.0 counts 0.3 s.
            driver.RunUntil(1.5f, t => { if (Mathf.Abs(t - 1f) < 1e-3f) _awareness.Receive(Heard(noise, 15f, 0.5f, t)); });
            _awareness.TryGet(noise, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(0.5f * 0.25f * 0.3f).Within(0.002f));
            Assert.That(entry.LastKind, Is.EqualTo(StimulusKind.Heard));
            Assert.That(entry.LastStrength, Is.EqualTo(15f));

            // A far louder noise is capped by the scale: 100 dB above counts like 30.
            GameObject loud = Source("Loud");
            _awareness.Receive(Heard(loud, 100f, 1f, driver.Time));
            driver.RunUntil(driver.Time + 0.5f, null);
            _awareness.TryGet(loud, out AwarenessEntry capped);
            Assert.That(capped.Value, Is.EqualTo(0.5f * 1f * 0.3f).Within(0.003f));
        }

        [Test]
        public void SameSampleStimuli_KeepTheLargerQuality()
        {
            _awareness.Model = new AccumulateAndForget();
            GameObject source = Source();
            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(0.1f, _ =>
            {
                _awareness.Receive(Seen(source, 0.2f, 0.1f));
                _awareness.Receive(Seen(source, 0.8f, 0.1f));
            });
            driver.RunUntil(0.6f, null);
            _awareness.TryGet(source, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(0.5f * 0.8f * 0.3f).Within(0.003f), "two stimuli of one sample are one input, the stronger");
        }

        [Test]
        public void ObjectNoticed_AddsAtOnce_WhereTheModelListens()
        {
            GameObject body = Source("Body");
            _awareness.Model = new AccumulateAndForget();
            _awareness.Receive(Of(StimulusKind.ObjectNoticed, body, 0.9f, 1f));
            _awareness.TryGet(body, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(0.5f).Within(1e-5f));
            Assert.That(entry.Stage, Is.EqualTo(1));

            _awareness.Model = new Aggression(); // gain 0 by default: ignored, no entry
            _awareness.Receive(Of(StimulusKind.ObjectNoticed, body, 0.9f, 1f));
            Assert.That(_awareness.Count, Is.EqualTo(0));

            _awareness.Model = new StagedMeter();
            _awareness.Receive(Of(StimulusKind.ObjectNoticed, body, 0.9f, 1f));
            Assert.That(_awareness.Highest, Is.EqualTo(0.5f).Within(1e-5f));
        }

        [Test]
        public void UnspecifiedKind_IsReadFromTheSense_AndOtherIsIgnored()
        {
            _awareness.Model = new AccumulateAndForget();
            GameObject a = Source("A");
            GameObject b = Source("B");
            GameObject c = Source("C");
            _awareness.Receive(new Stimulus { Sense = StimulusSense.Vision, Source = a, Strength = 1f, Time = 1f });
            _awareness.Receive(new Stimulus { Sense = StimulusSense.Hearing, Source = b, Strength = 30f, Salience = 1f, Time = 1f });
            _awareness.Receive(new Stimulus { Sense = StimulusSense.Other, Source = c, Strength = 1f, Time = 1f });
            Assert.That(_awareness.TryGet(a, out AwarenessEntry ea) && ea.LastKind == StimulusKind.Seen, Is.True);
            Assert.That(_awareness.TryGet(b, out AwarenessEntry eb) && eb.LastKind == StimulusKind.Heard, Is.True);
            Assert.That(_awareness.TryGet(c, out _), Is.False);
        }

        [Test]
        public void Entries_AreKeyedBySource_ThenInstigator_ThenUnknown()
        {
            _awareness.Model = new AccumulateAndForget();
            GameObject source = Source("Source");
            GameObject instigator = Source("Instigator");
            _awareness.Receive(new Stimulus { Sense = StimulusSense.Hearing, Source = source, Instigator = instigator, Strength = 30f, Salience = 1f, Time = 1f });
            _awareness.Receive(new Stimulus { Sense = StimulusSense.Hearing, Instigator = instigator, Strength = 30f, Salience = 1f, Time = 1f });
            _awareness.Receive(new Stimulus { Sense = StimulusSense.Hearing, Strength = 30f, Salience = 1f, Time = 1f });

            Assert.That(_awareness.Count, Is.EqualTo(3));
            Assert.That(_awareness.TryGet(source, out AwarenessEntry byEmitter), Is.True);
            Assert.That(byEmitter.Instigator, Is.SameAs(instigator));
            Assert.That(_awareness.TryGet(instigator, out _), Is.True, "no source: filed under who is to blame");
            Assert.That(_awareness.TryGet(StimulusSources.Unknown, out _), Is.True, "neither: the unknown source");
            Assert.That(_awareness.TryGetHighest(out _), Is.True);
        }

        [Test]
        public void DestroyedSources_AreDropped_AtTheNextTick()
        {
            _awareness.Model = new AccumulateAndForget();
            GameObject gone = Source("Gone");
            GameObject stays = Source("Stays");
            var changes = new List<AwarenessChange>();
            _awareness.StageChanged += changes.Add;
            _awareness.Set(gone, 0.8f);
            _awareness.Set(stays, 0.8f);
            Assert.That(_awareness.Count, Is.EqualTo(2));
            changes.Clear();

            Object.DestroyImmediate(gone);
            _awareness.AdvanceManualTime(0.1f);
            _awareness.Tick();
            Assert.That(_awareness.Count, Is.EqualTo(1));
            Assert.That(_awareness.TryGet(stays, out _), Is.True);
            Assert.That(changes, Has.Count.EqualTo(1), "its stage ended");
            Assert.That(changes[0].Stage, Is.EqualTo(0));
        }

        // ---- set, forget, clear and events -----------------------------------------------------------------------------------------------

        [Test]
        public void SetForgetClear_RaiseStageEvents_AndKeepTheIndexesRight()
        {
            _awareness.Model = new AccumulateAndForget(); // stages at 0.5 and 1
            var changes = new List<AwarenessChange>();
            _awareness.StageChanged += changes.Add;
            GameObject a = Source("A");
            GameObject b = Source("B");
            GameObject c = Source("C");

            _awareness.Set(a, 0.6f);
            _awareness.Set(b, 1f);
            _awareness.Set(c, 0.2f);
            Assert.That(changes.Count, Is.EqualTo(2), "a reached stage 1, b stage 2; c has none");
            Assert.That(changes[0].Source, Is.SameAs(a));
            Assert.That(changes[0].Rose, Is.True);
            Assert.That(changes[1].PreviousStage, Is.EqualTo(0));
            Assert.That(changes[1].Stage, Is.EqualTo(2));
            Assert.That(_awareness.HighestStage, Is.EqualTo(2));
            Assert.That(_awareness.Highest, Is.EqualTo(1f));

            changes.Clear();
            Assert.That(_awareness.Forget(a), Is.True, "swaps the last entry into its place");
            Assert.That(changes, Has.Count.EqualTo(1));
            Assert.That(changes[0].Stage, Is.EqualTo(0));
            Assert.That(changes[0].PreviousStage, Is.EqualTo(1));
            Assert.That(_awareness.TryGet(a, out _), Is.False);
            Assert.That(_awareness.TryGet(b, out AwarenessEntry eb) && Mathf.Approximately(eb.Value, 1f), Is.True);
            Assert.That(_awareness.TryGet(c, out AwarenessEntry ec) && Mathf.Approximately(ec.Value, 0.2f), Is.True);
            Assert.That(_awareness.Forget(a), Is.False);

            changes.Clear();
            _awareness.Clear();
            Assert.That(_awareness.Count, Is.EqualTo(0));
            Assert.That(changes, Has.Count.EqualTo(1), "only b had a stage left");
            Assert.That(changes[0].Source, Is.SameAs(b));
        }

        [Test]
        public void StageChanged_HandlerMayForgetTheSource()
        {
            _awareness.Model = new AccumulateAndForget();
            GameObject a = Source("A");
            _awareness.StageChanged += change =>
            {
                if (change.Rose)
                    _awareness.Forget(change.Source);
            };
            _awareness.Set(a, 1f);
            Assert.That(_awareness.Count, Is.EqualTo(0));
        }

        // ---- staged meter ----------------------------------------------------------------------------------------------------------------

        [TestCase(30f)]
        [TestCase(60f)]
        [TestCase(144f)]
        public void StagedMeter_FullClarity_IsSuspiciousInHalfASecondAndAlarmedInOne(float hz)
        {
            _awareness.Model = Staged();
            GameObject player = Source("Player");
            float suspiciousAt = -1f;
            float alarmedAt = -1f;
            _awareness.StageChanged += change =>
            {
                if (change.Stage == 1 && suspiciousAt < 0f)
                    suspiciousAt = _awareness.Now;
                if (change.Stage == 2 && alarmedAt < 0f)
                    alarmedAt = _awareness.Now;
            };

            var driver = new Driver(_awareness, hz);
            driver.RunUntil(3f, t => _awareness.Receive(Seen(player, 1f, t)));

            // The first scan is at 0.1: a full meter takes 1 s of it.
            Assert.That(suspiciousAt, Is.EqualTo(0.6f).Within(1.5f / hz + 0.01f));
            Assert.That(alarmedAt, Is.EqualTo(1.1f).Within(1.5f / hz + 0.01f));
            _awareness.TryGet(player, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(1f));
            Assert.That(entry.Stage, Is.EqualTo(2));
            Assert.That(_awareness.Model.StageName(entry.Stage), Is.EqualTo("Alarmed"));
        }

        [TestCase(1f, 1f)]
        [TestCase(0.5f, 2.5f)]
        [TestCase(0.05f, 3.85f)]
        public void StagedMeter_FillTimeFollowsClarity_OneSecondBestFourSecondsWorst(float clarity, float expectedSeconds)
        {
            var model = Staged();
            Assert.That(model.FillSeconds(model.Vision, clarity), Is.EqualTo(expectedSeconds).Within(0.001f));
            _awareness.Model = model;
            GameObject player = Source("Player");
            float alarmedAt = -1f;
            _awareness.StageChanged += change =>
            {
                if (change.Stage == 2 && alarmedAt < 0f)
                    alarmedAt = _awareness.Now;
            };

            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(6f, t => _awareness.Receive(Seen(player, clarity, t)));
            Assert.That(alarmedAt, Is.EqualTo(0.1f + expectedSeconds).Within(0.04f));
        }

        [Test]
        public void StagedMeter_CustomDifficultyCurve_ChangesTheFillTime()
        {
            var model = Staged(m => m.DifficultyCurve = AnimationCurve.Constant(0f, 1f, 0.5f)); // always halfway
            Assert.That(model.FillSeconds(model.Vision, 1f), Is.EqualTo(2.5f).Within(0.001f));
            Assert.That(model.FillSeconds(model.Vision, 0.1f), Is.EqualTo(2.5f).Within(0.001f));
            model.DifficultyCurve = null;
            Assert.That(model.FillSeconds(model.Vision, 0.25f), Is.EqualTo(Mathf.Lerp(1f, 4f, 0.75f)).Within(0.001f), "no curve: 1 - quality");
        }

        [Test]
        public void StagedMeter_AfterTheLastInput_HoldsFiveSeconds_ThenDrainsInEight()
        {
            _awareness.Model = Staged();
            GameObject player = Source("Player");
            var changes = new List<AwarenessChange>();
            _awareness.StageChanged += changes.Add;
            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(2f, t => { if (t <= 1.55f) _awareness.Receive(Seen(player, 1f, t)); });
            float end = 1.5f + 0.3f; // the last scan's input runs out
            _awareness.TryGet(player, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(1f));

            driver.RunUntil(end + 4.9f, null);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Value, Is.GreaterThan(0.999f), "held");
            Assert.That(entry.Phase, Is.EqualTo(AwarenessPhase.Holding));

            driver.RunUntil(end + 5f + 4f, null);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Value, Is.EqualTo(0.5f).Within(0.01f), "half of the 8 s drain");
            Assert.That(entry.Phase, Is.EqualTo(AwarenessPhase.Draining));
            Assert.That(entry.Stage, Is.EqualTo(2), "Alarmed is kept until the meter is empty");

            driver.RunUntil(end + 13.2f, null);
            Assert.That(_awareness.Count, Is.EqualTo(0), "drained, dropped");
            Assert.That(changes[changes.Count - 1].Stage, Is.EqualTo(0));
            Assert.That(changes[changes.Count - 1].Rose, Is.False);
        }

        [Test]
        public void StagedMeter_SeeingAgainDuringTheHold_StartsTheHoldOver()
        {
            _awareness.Model = Staged();
            GameObject player = Source("Player");
            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(2f, t => { if (t <= 1.55f) _awareness.Receive(Seen(player, 1f, t)); });
            driver.RunUntil(5f, null);
            // Seen for a moment at 5.1 s (the input runs to 5.4): the hold starts again from there; without it the meter would be falling since 6.8 s.
            driver.RunUntil(5.2f, t => { if (Mathf.Abs(t - 5.1f) < 1e-3f) _awareness.Receive(Seen(player, 1f, t)); });
            driver.RunUntil(5.4f + 4.9f, null);
            _awareness.TryGet(player, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.GreaterThan(0.999f));
        }

        [Test]
        public void StagedMeter_NoiseFillsToo_ButOnlyWhenSwitchedOn()
        {
            GameObject noise = Source("Noise");
            _awareness.Model = Staged(m => m.Hearing.Enabled = false);
            _awareness.Receive(Heard(noise, 30f, 1f, 1f));
            Assert.That(_awareness.Count, Is.EqualTo(0), "off: no entry");

            _awareness.Model = Staged(); // hearing: 2 s at quality 1
            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(1.3f, t => { if (t <= 1.001f) _awareness.Receive(Heard(noise, 30f, 1f, t)); });
            _awareness.TryGet(noise, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(1.2f / 2f).Within(0.006f));
        }

        [Test]
        public void StagedMeter_LightIsOffByDefault_BeamIsOn()
        {
            GameObject lamp = Source("Lamp");
            GameObject beam = Source("Flashlight");
            _awareness.Model = Staged();
            _awareness.Receive(Of(StimulusKind.LightSeen, lamp, 1f, 1f));
            Assert.That(_awareness.Count, Is.EqualTo(0));

            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(1.3f, t => { if (t <= 1.001f) _awareness.Receive(Of(StimulusKind.LitByBeam, beam, 1f, t)); });
            _awareness.TryGet(beam, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(1.2f / 2f).Within(0.006f), "beam: 2 s to fill at full strength");
            Assert.That(entry.LastKind, Is.EqualTo(StimulusKind.LitByBeam));
        }

        [Test]
        public void StagedMeter_Panic_FillsFromSightInTheTopStage_Latches_AndResets()
        {
            var model = Staged(m => m.PanicEnabled = true);
            _awareness.Model = model;
            GameObject player = Source("Player");
            GameObject heard = Source("Noise");
            float alarmedAt = -1f;
            float panicAt = -1f;
            _awareness.StageChanged += change =>
            {
                if (change.Source != (Object)player)
                    return;
                if (change.Stage == 2 && alarmedAt < 0f)
                    alarmedAt = _awareness.Now;
                if (change.Stage == 3 && panicAt < 0f)
                    panicAt = _awareness.Now;
            };

            Assert.That(model.StageCount, Is.EqualTo(3));
            Assert.That(model.StageName(3), Is.EqualTo("Panic"));

            var driver = new Driver(_awareness, 60f);
            // Sight: alarmed after 1 s, then panic in 0.3 s more.
            driver.RunUntil(3f, t =>
            {
                if (t <= 2.55f)
                    _awareness.Receive(Seen(player, 1f, t));
            });
            Assert.That(alarmedAt, Is.EqualTo(1.1f).Within(0.04f));
            Assert.That(panicAt, Is.EqualTo(1.4f).Within(0.05f), "0.3 s of sight at clarity 1 after Alarmed");

            // Latched: nothing drains, however long it is out of sight.
            driver.RunUntil(40f, null);
            _awareness.TryGet(player, out AwarenessEntry entry);
            Assert.That(entry.Panic, Is.EqualTo(1f));
            Assert.That(entry.Value, Is.EqualTo(1f));
            Assert.That(entry.Stage, Is.EqualTo(3));

            Assert.That(model.ResetPanic(player), Is.True);
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Panic, Is.EqualTo(0f));
            Assert.That(entry.Stage, Is.EqualTo(2), "back to Alarmed");

            driver.RunUntil(40f + 5f + 8.2f, null);
            Assert.That(_awareness.Count, Is.EqualTo(0), "then the awareness drains as usual");

            // A loud noise alone fills the meter, but never panics.
            for (int i = 0; i < 30; i++)
                _awareness.Receive(Heard(heard, 30f, 1f, driver.Time + i * 0.1f));
            driver.RunUntil(driver.Time + 4.1f, null);
            _awareness.TryGet(heard, out AwarenessEntry noiseEntry);
            Assert.That(noiseEntry.Value, Is.EqualTo(1f), "the noise alone filled the meter");
            Assert.That(noiseEntry.Stage, Is.EqualTo(2));
            Assert.That(noiseEntry.Panic, Is.EqualTo(0f), "panic comes from sight only");
        }

        [Test]
        public void StagedMeter_UnlatchedPanic_DrainsWhenNothingIsSeen()
        {
            var model = Staged(m =>
            {
                m.PanicEnabled = true;
                m.LatchPanic = false;
            });
            _awareness.Model = model;
            GameObject player = Source("Player");
            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(2f, t => { if (t <= 2.05f) _awareness.Receive(Seen(player, 1f, t)); });
            _awareness.TryGet(player, out AwarenessEntry entry);
            Assert.That(entry.Panic, Is.EqualTo(1f));
            Assert.That(entry.Stage, Is.EqualTo(3));

            driver.RunUntil(2.3f + 2.5f, null); // the last input ends at 2.3: 2.5 s of the 5 s panic drain
            _awareness.TryGet(player, out entry);
            Assert.That(entry.Panic, Is.EqualTo(0.5f).Within(0.02f));
            Assert.That(entry.Stage, Is.EqualTo(2));
        }

        // ---- aggression ------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Aggression_RisesWithClarityTimesRate_AndNeverDecays()
        {
            _awareness.Model = new Aggression { VisionRate = 0.1f };
            GameObject victim = Source("Victim");
            var changes = new List<AwarenessChange>();
            _awareness.StageChanged += changes.Add;
            var driver = new Driver(_awareness, 60f);

            // Clarity 0.5 x 0.1 per second = 0.05 per second, seen from 0.1 to 10 (the last scan counts 0.3 s more).
            driver.RunUntil(10.4f, t => { if (t <= 10.05f) _awareness.Receive(Seen(victim, 0.5f, t)); });
            _awareness.TryGet(victim, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.EqualTo(0.05f * 10.2f).Within(0.006f));
            Assert.That(entry.Stage, Is.EqualTo(2), "0.25 and 0.5 crossed");
            Assert.That(changes, Has.Count.EqualTo(2));
            Assert.That(changes, Has.All.Matches<AwarenessChange>(c => c.Rose));

            float before = entry.Value;
            driver.RunUntil(10.4f + 2000f, null);
            _awareness.TryGet(victim, out entry);
            Assert.That(entry.Value, Is.EqualTo(before), "never decays");
            Assert.That(_awareness.Count, Is.EqualTo(1));
            Assert.That(changes, Has.Count.EqualTo(2), "and no event falls back");
        }

        [Test]
        public void Aggression_FloorRaisesNewAndOldEntries_AndOptionalCoolOffStopsAtIt()
        {
            var model = new Aggression { CoolOffPerSecond = 0.1f, CoolOffDelay = 1f };
            _awareness.Model = model;
            GameObject a = Source("A");
            GameObject b = Source("B");
            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(1f, t => _awareness.Receive(Seen(a, 1f, t)));
            _awareness.TryGet(a, out AwarenessEntry entry);
            Assert.That(entry.Value, Is.GreaterThan(0.015f));

            model.MinValue = 0.3f; // the game raises the minimum
            driver.RunUntil(1.1f, null);
            _awareness.TryGet(a, out entry);
            Assert.That(entry.Value, Is.EqualTo(0.3f).Within(0.01f), "lifted to the floor");

            _awareness.Receive(Seen(b, 1f, driver.Time));
            _awareness.TryGet(b, out AwarenessEntry fresh);
            Assert.That(fresh.Value, Is.GreaterThanOrEqualTo(0.3f), "a new entry starts at the floor");

            model.MinValue = 0.2f;
            driver.RunUntil(1.1f + 30f, null);
            _awareness.TryGet(a, out entry);
            Assert.That(entry.Value, Is.EqualTo(0.2f).Within(1e-4f), "cooled off, but not below the floor");
        }

        // ---- frame-rate independence -----------------------------------------------------------------------------------------------------

        [Test]
        public void EveryModel_GivesTheSameValues_At30_60_And144Ticks()
        {
            Func<IAwarenessModel>[] makers =
            {
                () => new AccumulateAndForget(),
                () => Staged(m => m.PanicEnabled = true),
                () => new Aggression { VisionRate = 0.2f, HearingRate = 0.1f, CoolOffPerSecond = 0.05f, CoolOffDelay = 1f },
            };

            foreach (Func<IAwarenessModel> make in makers)
            {
                var results = new List<float[]>();
                foreach (float hz in new[] { 30f, 60f, 144f })
                {
                    var go = Own(new GameObject("Awareness at " + hz));
                    PerceptionAwareness awareness = go.AddComponent<PerceptionAwareness>();
                    awareness.Model = make();
                    GameObject player = Source("Player");
                    GameObject noise = Source("Noise");
                    var driver = new Driver(awareness, hz);
                    var samples = new List<float>();
                    // Seen 0.5 .. 2.4 at clarity 0.7, a noise 3.0 .. 3.5, seen again at 6.0 .. 6.2, read at times every rate has a frame at.
                    foreach (float at in new[] { 1.5f, 3f, 4f, 6.5f, 9f, 20f })
                    {
                        driver.RunUntil(at, t =>
                        {
                            if (t >= 0.5f && t <= 2.45f)
                                awareness.Receive(Seen(player, 0.7f, t));
                            if (t >= 2.95f && t <= 3.55f)
                                awareness.Receive(Heard(noise, 24f, 0.9f, t));
                            if (t >= 5.95f && t <= 6.25f)
                                awareness.Receive(Seen(player, 0.4f, t));
                        });
                        samples.Add(awareness.TryGet(player, out AwarenessEntry p) ? p.Value : 0f);
                        samples.Add(awareness.TryGet(noise, out AwarenessEntry n) ? n.Value : 0f);
                    }

                    results.Add(samples.ToArray());
                }

                for (int i = 0; i < results[0].Length; i++)
                {
                    Assert.That(results[1][i], Is.EqualTo(results[0][i]).Within(0.006f), $"60 Hz vs 30 Hz, sample {i}");
                    Assert.That(results[2][i], Is.EqualTo(results[0][i]).Within(0.006f), $"144 Hz vs 30 Hz, sample {i}");
                }
            }
        }

        [Test]
        public void ALateStimulus_IsNotLostToTheOrderOfUpdates()
        {
            // Both stimuli are from 0.95 s. One reaches the model before the tick of 1.0 s, the other a frame after it.
            _awareness.Model = new AccumulateAndForget();
            GameObject early = Source("Early");
            GameObject late = Source("Late");
            _awareness.SetManualTime(0.9f);
            _awareness.Tick();
            _awareness.Receive(Seen(early, 1f, 0.95f));
            _awareness.SetManualTime(1.0f);
            _awareness.Tick();
            _awareness.Receive(Seen(late, 1f, 0.95f));
            _awareness.SetManualTime(1.5f);
            _awareness.Tick();

            _awareness.TryGet(early, out AwarenessEntry a);
            _awareness.TryGet(late, out AwarenessEntry b);
            Assert.That(a.Value, Is.EqualTo(0.5f * 0.3f).Within(0.002f));
            Assert.That(b.Value, Is.EqualTo(a.Value).Within(0.002f), "the part of the late one that was already over is added when it arrives");
        }

        // ---- wiring, kinds, switching ------------------------------------------------------------------------------------------------------

        private sealed class CountingSink : IStimulusSink
        {
            public int Count;
            public void Receive(in Stimulus stimulus) => Count++;
        }

        [Test]
        public void Plug_ConnectsTheViewerAndTheListener_WithoutReplacingASink_AndUnplugRestores()
        {
            var go = Own(new GameObject("AI"));
            var viewer = go.AddComponent<VisionViewer>();
            var listener = go.AddComponent<NoiseListener>();
            var existing = new CountingSink();
            viewer.Sink = existing;
            PerceptionAwareness awareness = go.AddComponent<PerceptionAwareness>();
            awareness.SetManualTime(0f);
            var memory = go.AddComponent<StimulusMemory>();
            memory.SetManualTime(0f);

            Assert.That(awareness.Plug(), Is.EqualTo(2));
            Assert.That(awareness.Plug(), Is.EqualTo(0), "already plugged");
            Assert.That(memory.Plug(), Is.EqualTo(2));
            Assert.That(viewer.Sink, Is.InstanceOf<StimulusTee>(), "existing sink, awareness and memory");
            Assert.That(((StimulusTee)viewer.Sink).Count, Is.EqualTo(3));
            Assert.That(listener.Sink, Is.InstanceOf<StimulusTee>());

            Stimulus s = Seen(go, 1f, 1f);
            viewer.Sink.Receive(in s);
            Assert.That(existing.Count, Is.EqualTo(1));
            Assert.That(awareness.TryGet(go, out _), Is.True);
            Assert.That(memory.Count, Is.EqualTo(1));

            memory.Unplug();
            awareness.Unplug();
            Assert.That(viewer.Sink, Is.SameAs(existing));
            Assert.That(listener.Sink, Is.Null);
        }

        [Test]
        public void StimuliOfTheSenses_CarryTheirKind()
        {
            Assert.That(new VisibleTarget { Kind = VisionTargetKind.Character }.ToStimulus().Kind, Is.EqualTo(StimulusKind.Seen));
            Assert.That(new VisibleTarget { Kind = VisionTargetKind.Object }.ToStimulus().Kind, Is.EqualTo(StimulusKind.ObjectNoticed));
            Assert.That(new SeenLight { InView = true }.ToStimulus().Kind, Is.EqualTo(StimulusKind.LightSeen));
            Assert.That(new SeenLight { InView = true, IsBeam = true }.ToStimulus().Kind, Is.EqualTo(StimulusKind.LitByBeam));
            Assert.That(new HeardNoise().ToStimulus().Kind, Is.EqualTo(StimulusKind.Heard));
            Assert.That(default(Stimulus).Kind, Is.EqualTo(StimulusKind.Unspecified), "game code that does not care keeps working");
        }

        [Test]
        public void SwappingTheModel_DropsTheOldEntries_AndKeepsTheEvents()
        {
            _awareness.Model = new AccumulateAndForget();
            GameObject a = Source();
            int events = 0;
            _awareness.StageChanged += _ => events++;
            _awareness.Set(a, 1f);
            Assert.That(events, Is.EqualTo(1));

            _awareness.Model = new Aggression();
            Assert.That(_awareness.Count, Is.EqualTo(0));
            _awareness.Set(a, 0.3f);
            Assert.That(events, Is.GreaterThan(1), "the new model raises through the same event");
        }

        // ---- stimulus memory -------------------------------------------------------------------------------------------------------------

        private StimulusMemory NewMemory(Action<StimulusMemory> setup = null)
        {
            var memory = Own(new GameObject("Memory (test)")).AddComponent<StimulusMemory>();
            memory.SetManualTime(0f);
            setup?.Invoke(memory);
            memory.Prepare();
            return memory;
        }

        private static Stimulus PointStimulus(Object source, Vector3 position, float clarity, float time)
        {
            Stimulus s = Seen(source, clarity, time);
            s.Position = position;
            return s;
        }

        [Test]
        public void Memory_RecordsEveryHalfSecond_WhileTheSourceStandsStill()
        {
            StimulusMemory memory = NewMemory();
            GameObject player = Source("Player");
            player.transform.position = new Vector3(3f, 0f, 3f);
            for (int k = 1; k <= 16; k++) // 2.0 s, a stimulus every 0.125 s
            {
                memory.SetManualTime(k * 0.125f);
                memory.Receive(Seen(player, 0.8f, k * 0.125f));
            }

            var points = new List<MemoryPoint>();
            memory.GetAll(points);
            Assert.That(points, Has.Count.EqualTo(4), "at 0.125, 0.625, 1.125, 1.625");
            Assert.That(points[1].Time - points[0].Time, Is.EqualTo(0.5f).Within(1e-4f));
            Assert.That(points[0].Intensity, Is.EqualTo(0.8f).Within(1e-5f), "intensity is the clarity");
            Assert.That(points[0].Source, Is.SameAs(player));
        }

        [Test]
        public void Memory_RecordsEveryTwoMetres_WhileTheSourceMoves()
        {
            StimulusMemory memory = NewMemory();
            GameObject player = Source("Player");
            for (int k = 1; k <= 8; k++) // 1 m per 0.125 s
            {
                memory.SetManualTime(k * 0.125f);
                Stimulus s = PointStimulus(player, new Vector3(k, 0f, 0f), 0.8f, k * 0.125f);
                memory.Receive(in s);
            }

            var points = new List<MemoryPoint>();
            memory.GetAll(points);
            Assert.That(points, Has.Count.EqualTo(4), "at x = 1, 3, 5, 7");
            Assert.That(points[3].Position.x, Is.EqualTo(7f));
        }

        [Test]
        public void Memory_PointsFadeAndExpireAfterTheirLifetime()
        {
            StimulusMemory memory = NewMemory();
            GameObject player = Source("Player");
            memory.SetManualTime(1f);
            memory.Receive(Seen(player, 0.8f, 1f));
            memory.TryGetNewest(out MemoryPoint point);
            Assert.That(point.Lifetime, Is.EqualTo(10f));
            Assert.That(point.CurrentIntensity(6f), Is.EqualTo(0.4f).Within(1e-4f), "half way: half the intensity");

            memory.SetManualTime(10.9f);
            Assert.That(memory.Count, Is.EqualTo(1));
            Assert.That(memory.TryGetStrongest(out MemoryPoint faint) && faint.CurrentIntensity(10.9f) > 0f, Is.True);
            memory.SetManualTime(11f);
            Assert.That(memory.Count, Is.EqualTo(0), "expired after 10 s");
            Assert.That(memory.TryGetNewest(out _), Is.False);
        }

        [Test]
        public void Memory_Queries_Newest_Strongest_Near_PerSource()
        {
            StimulusMemory memory = NewMemory();
            GameObject a = Source("A");
            GameObject b = Source("B");
            memory.SetManualTime(1f);
            memory.Receive(PointStimulus(a, new Vector3(0f, 0f, 0f), 0.9f, 1f));
            memory.SetManualTime(2f);
            memory.Receive(PointStimulus(b, new Vector3(10f, 0f, 0f), 0.3f, 2f));
            memory.SetManualTime(3f);
            memory.Receive(PointStimulus(a, new Vector3(20f, 0f, 0f), 0.5f, 3f));

            Assert.That(memory.Count, Is.EqualTo(3));
            Assert.That(memory.TryGetNewest(out MemoryPoint newest), Is.True);
            Assert.That(newest.Position.x, Is.EqualTo(20f));
            Assert.That(memory.TryGetNewest(out MemoryPoint newestB, b) && newestB.Position.x == 10f, Is.True);

            // At 3 s the faded intensities are 0.9 x 0.8 = 0.72, 0.3 x 0.9 = 0.27 and 0.5 (just recorded).
            Assert.That(memory.TryGetStrongest(out MemoryPoint strongest), Is.True);
            Assert.That(strongest.Position.x, Is.EqualTo(0f));
            Assert.That(memory.TryGetStrongest(out MemoryPoint strongestB, b) && strongestB.Position.x == 10f, Is.True);

            Assert.That(memory.TryGetNearest(new Vector3(12f, 0f, 0f), 5f, out MemoryPoint near), Is.True);
            Assert.That(near.Position.x, Is.EqualTo(10f));
            Assert.That(memory.TryGetNearest(new Vector3(12f, 0f, 0f), 1f, out _), Is.False);
            Assert.That(memory.TryGetNearest(new Vector3(12f, 0f, 0f), 50f, out MemoryPoint nearA, a) && nearA.Position.x == 20f, Is.True, "nearest of source A");

            var results = new List<MemoryPoint>();
            memory.GetNear(new Vector3(5f, 0f, 0f), 6f, results);
            Assert.That(results, Has.Count.EqualTo(2), "x = 0 and x = 10, not 20");
            Assert.That(results[0].Position.x, Is.EqualTo(0f), "oldest first");
        }

        [Test]
        public void Memory_HearingIntensityIsWeighted_NotRawDb_AndFaintStimuliLeaveNothing()
        {
            StimulusMemory memory = NewMemory();
            GameObject noise = Source("Noise");
            GameObject faint = Source("Faint");
            memory.SetManualTime(1f);
            memory.Receive(Heard(noise, 15f, 0.5f, 1f));
            memory.Receive(Heard(faint, 0.1f, 1f, 1f));
            Assert.That(memory.Count, Is.EqualTo(1), "a faint noise (below MinIntensity) leaves no point");
            memory.TryGetNewest(out MemoryPoint point);
            Assert.That(point.Intensity, Is.EqualTo(0.25f).Within(1e-5f), "15 dB of 30, salience 0.5");
            Assert.That(point.Sense, Is.EqualTo(StimulusSense.Hearing));
        }

        [Test]
        public void Memory_RingBuffer_OverwritesTheOldest_AndForgetKeepsTheOrder()
        {
            StimulusMemory memory = NewMemory(m => m.Capacity = 4);
            var sources = new List<GameObject>();
            for (int i = 0; i < 6; i++)
            {
                GameObject source = Source("S" + i);
                sources.Add(source);
                memory.SetManualTime(1f + i * 0.1f);
                memory.Receive(PointStimulus(source, new Vector3(i, 0f, 0f), 0.9f, 1f + i * 0.1f));
            }

            Assert.That(memory.Count, Is.EqualTo(4));
            var points = new List<MemoryPoint>();
            memory.GetAll(points);
            Assert.That(points[0].Position.x, Is.EqualTo(2f), "S0 and S1 were overwritten");
            Assert.That(points[3].Position.x, Is.EqualTo(5f));

            Assert.That(memory.Forget(sources[3]), Is.True);
            memory.GetAll(points);
            Assert.That(points, Has.Count.EqualTo(3));
            Assert.That(points[0].Position.x, Is.EqualTo(2f));
            Assert.That(points[1].Position.x, Is.EqualTo(4f));
            Assert.That(points[2].Position.x, Is.EqualTo(5f));
            memory.Clear();
            Assert.That(memory.Count, Is.EqualTo(0));
        }

        // ---- edge cases -------------------------------------------------------------------------------------------------------------------

        private sealed class RemovingSink : IStimulusSink
        {
            public StimulusTee Tee;
            public IStimulusSink Victim;
            public int Count;

            public void Receive(in Stimulus stimulus)
            {
                Count++;
                Tee.Remove(Victim);
            }
        }

        [Test]
        public void Tee_ASinkThatRemovesALaterSink_IsNotCalledTwice()
        {
            var tee = new StimulusTee();
            var later = new CountingSink();
            var first = new RemovingSink { Tee = tee, Victim = later };
            var last = new CountingSink();
            tee.Add(first);
            tee.Add(later);
            tee.Add(last);

            Stimulus s = Seen(Source(), 1f, 1f);
            tee.Receive(in s);
            Assert.That(first.Count, Is.EqualTo(1), "one stimulus, one call");
            Assert.That(later.Count, Is.EqualTo(0), "removed before its turn");
            Assert.That(last.Count, Is.EqualTo(1));

            first.Victim = null;
            var second = new RemovingSink { Tee = tee };
            second.Victim = second;
            tee.Add(second);
            tee.Add(later);
            tee.Receive(in s); // first, last, second (removes itself), later
            Assert.That(first.Count, Is.EqualTo(2));
            Assert.That(last.Count, Is.EqualTo(2));
            Assert.That(second.Count, Is.EqualTo(1));
            Assert.That(later.Count, Is.EqualTo(1), "the sink after one that removed itself is not skipped");
        }

        [Test]
        public void ALateStimulus_InsideTheEndedWindow_IsNotCountedTwice()
        {
            // Both sources: a scan at 1.0 and one at 1.2. "OnTime" gets the second before the tick of 1.4, "Late" after it, when the first window
            // (1.0 .. 1.3) is already integrated: the 1.2 .. 1.3 part must not be added again.
            _awareness.Model = new AccumulateAndForget();
            GameObject onTime = Source("OnTime");
            GameObject late = Source("Late");
            _awareness.SetManualTime(1f);
            _awareness.Tick();
            _awareness.Receive(Seen(onTime, 1f, 1f));
            _awareness.Receive(Seen(late, 1f, 1f));
            _awareness.Receive(Seen(onTime, 1f, 1.2f));
            _awareness.SetManualTime(1.4f);
            _awareness.Tick();
            _awareness.Receive(Seen(late, 1f, 1.2f));
            _awareness.SetManualTime(1.6f);
            _awareness.Tick();

            _awareness.TryGet(onTime, out AwarenessEntry a);
            _awareness.TryGet(late, out AwarenessEntry b);
            Assert.That(a.Value, Is.EqualTo(0.5f * 0.5f).Within(0.002f), "fed 1.0 .. 1.5");
            Assert.That(b.Value, Is.EqualTo(a.Value).Within(0.002f));
        }

        [Test]
        public void StagedMeter_UnlatchedPanic_GoesWithAnEmptyMeter()
        {
            _awareness.Model = Staged(m =>
            {
                m.PanicEnabled = true;
                m.LatchPanic = false;
                m.PanicFillSecondsBest = 10f;
                m.PanicFillSecondsWorst = 10f;
                m.PanicDrainSeconds = 100f;
                m.Hold = 0f;
                m.DrainSeconds = 1f;
            });
            GameObject player = Source("Player");
            var driver = new Driver(_awareness, 60f);
            driver.RunUntil(1.5f, t => _awareness.Receive(Seen(player, 1f, t)));
            _awareness.TryGet(player, out AwarenessEntry entry);
            Assert.That(entry.Stage, Is.EqualTo(2));
            Assert.That(entry.Panic, Is.GreaterThan(0f).And.LessThan(1f));

            driver.RunUntil(3.5f, null); // the window ends at 1.8, the meter is empty at 2.8
            Assert.That(_awareness.TryGet(player, out entry), Is.False, "panic left with the stage (CrimeGame: back to Unaware sets it to 0), the entry is dropped");
        }

        [Test]
        public void SwappingTheModel_RaisesStageZero_ForTheOldSources()
        {
            _awareness.Model = new AccumulateAndForget();
            GameObject a = Source("A");
            _awareness.Set(a, 1f);
            var changes = new List<AwarenessChange>();
            _awareness.StageChanged += change =>
            {
                changes.Add(change);
                _ = _awareness.Model; // reading the model from a handler while it is swapped binds nothing twice
            };

            _awareness.Model = new StagedMeter();
            Assert.That(changes, Has.Count.EqualTo(1));
            Assert.That(changes[0].Source, Is.SameAs(a));
            Assert.That(changes[0].Stage, Is.EqualTo(0));

            changes.Clear();
            _awareness.Set(a, 1f);
            Assert.That(changes, Has.Count.EqualTo(1), "the new model is hooked once");
        }

        [Test]
        public void Memory_DestroyedSources_AreNotAWildcard_AndCanBeForgotten()
        {
            StimulusMemory memory = NewMemory();
            GameObject a = Source("A");
            GameObject b = Source("B");
            memory.SetManualTime(1f);
            memory.Receive(PointStimulus(a, Vector3.zero, 0.9f, 1f));
            Object.DestroyImmediate(b);
            Assert.That(memory.TryGetNewest(out _, b), Is.False, "a destroyed filter matches nothing, not every source");
            Assert.That(memory.TryGetStrongest(out _, b), Is.False);

            Object.DestroyImmediate(a);
            Assert.That(memory.Forget(a), Is.True);
            Assert.That(memory.Count, Is.EqualTo(0));
        }

        // ---- allocations -------------------------------------------------------------------------------------------------------------------

        /// <summary>Sources come and go: each has its own period of being perceived, by sight, noise, lamp or beam. One delegate for the whole run.</summary>
        private Action<float> SourcesComingAndGoing(List<GameObject> sources, Action<Stimulus> deliver) => scanTime =>
        {
            for (int s = 0; s < sources.Count; s++)
            {
                if (Mathf.Sin(scanTime * (0.4f + s * 0.13f) + s) <= 0.1f)
                    continue;
                Stimulus stimulus = (s % 4) switch
                {
                    0 => Seen(sources[s], 0.2f + 0.1f * s, scanTime),
                    1 => Heard(sources[s], 12f + s, 0.8f, scanTime),
                    2 => Of(StimulusKind.LightSeen, sources[s], 0.7f, scanTime),
                    _ => Of(StimulusKind.LitByBeam, sources[s], 0.9f, scanTime),
                };
                stimulus.Position = new Vector3(scanTime * (s + 1) % 40f, 0f, s);
                deliver(stimulus);
            }
        };

        /// <summary>
        /// The editor allocates a few hundred KB on other threads for the first second or two after a test run starts (the profiler's counter is process-wide),
        /// then nothing: waits, at most 30 s, until a short allocation-free busy loop reads zero five times in a row.
        /// </summary>
        private static void WaitUntilTheEditorIsQuiet(ProfilerRecorder gc)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int quiet = 0;
            float sink = 0f;
            while (quiet < 5 && clock.Elapsed.TotalSeconds < 30.0)
            {
                long before = gc.CurrentValue;
                for (int k = 0; k < 5000; k++)
                    sink += Mathf.Sin(k * 0.01f);
                quiet = gc.CurrentValue == before ? quiet + 1 : 0;
                System.Threading.Thread.Sleep(100);
            }

            if (sink > 1e12f)
                Debug.Log("never");
        }

        /// <summary>
        /// Runs 60 Hz frames, 600 to warm up, then ten windows of 60, and checks the quietest window of the profiler's "GC Allocated In Frame" (process-wide:
        /// a few hundred bytes of the editor's other threads land in some windows; a per-tick or per-event allocation lands in all of them).
        /// </summary>
        private static void AssertNoAllocation(Driver driver, Action<float> scan, Action<float> perFrame, Func<int> activity)
        {
            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            WaitUntilTheEditorIsQuiet(gc);

            // Control: the counter sees a deliberate allocation of 60 x 64 bytes, so a quiet result means something.
            long controlBefore = gc.CurrentValue;
            for (int i = 0; i < 60; i++)
                GC.KeepAlive(new byte[64]);
            Assert.That(gc.CurrentValue - controlBefore, Is.GreaterThan(3000), "the profiler counter sees allocations");

            long allocated = 0;
            int frame = 0;

            void Frames(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    frame++;
                    float t = (frame + 1) / 60f;
                    perFrame?.Invoke(t);
                    long before = gc.CurrentValue;
                    driver.RunUntil(t, scan);
                    allocated += gc.CurrentValue - before;
                }
            }

            Frames(600); // warm-up: every source has been in and out, the lists have their size
            int warm = activity();
            Frames(600);
            Assert.That(activity(), Is.GreaterThan(warm + 3), "stages kept changing and points kept being made");

            long quietest = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                allocated = 0;
                Frames(60);
                windows.Append(allocated).Append(' ');
                quietest = Math.Min(quietest, allocated);
            }

            Assert.That(quietest, Is.LessThan(128), $"no managed allocation per frame in steady state (bytes per window of 60 frames: {windows})");
        }

        [Test]
        public void NoManagedAllocation_AfterWarmUp_Awareness()
        {
            _awareness.Model = Staged(m =>
            {
                m.PanicEnabled = true;
                m.LatchPanic = false;
                m.Light.Enabled = true;
            });
            var sources = new List<GameObject>();
            for (int i = 0; i < 8; i++)
                sources.Add(Source("S" + i));

            int changes = 0;
            _awareness.StageChanged += _ => changes++;
            Action<float> scan = SourcesComingAndGoing(sources, stimulus => _awareness.Receive(in stimulus));
            AssertNoAllocation(new Driver(_awareness, 60f), scan, null, () => changes);
            Assert.That(_awareness.Model.Count, Is.GreaterThan(0));
        }

        [Test]
        public void NoManagedAllocation_AfterWarmUp_Memory()
        {
            StimulusMemory memory = NewMemory();
            var sources = new List<GameObject>();
            for (int i = 0; i < 8; i++)
                sources.Add(Source("S" + i));

            Action<float> scan = SourcesComingAndGoing(sources, stimulus => memory.Receive(in stimulus));
            AssertNoAllocation(new Driver(_awareness, 60f), scan, memory.SetManualTime, () => memory.RecordedCount);
            Assert.That(memory.Count, Is.GreaterThan(0));
        }
    }
}
