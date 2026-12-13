using System.Collections.Generic;
using Fixer33.Perception.Editor;
using Fixer33.Perception.Vision;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;

namespace Fixer33.Perception.Tests
{
    /// <summary>
    /// Object sighting (design 7.0, "Objects as built"): a <see cref="VisionTargetKind.Object"/> target goes through the same cones, rays,
    /// light and stealth zones and clarity as a character, is listed in <see cref="VisionViewer.Visible"/>, and is noticed once per viewer and
    /// <see cref="VisionTarget.StateVersion"/> when its clarity reaches <see cref="VisionTarget.NoticeThreshold"/>. Rooms come from
    /// <see cref="VisionTestRoom"/> (viewer at the origin looking +Z, eye 1.6 m, default cones, light off); a body lies on the floor with the
    /// humanoid's weights (total 7), at 4 m in plain view its clarity is about 0.9.
    /// </summary>
    public class VisionObjectTests
    {
        private static readonly Vector3 InView = new(0f, 0f, 4f);

        private VisionWorld _world;
        private VisionTestRoom _room;
        private VisionConeProfile _profile;
        private readonly List<Object> _owned = new();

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
        }

        [TearDown]
        public void TearDown()
        {
            VisionDebugDraw.Enabled = false;
            _room.Dispose();
            _world.ReleaseBuffers();
            Object.DestroyImmediate(_world.gameObject);
            foreach (Object owned in _owned)
            {
                if (owned != null)
                    Object.DestroyImmediate(owned);
            }

            _owned.Clear();
        }

        private VisionViewer Viewer(float x = 0f) => _room.AddViewer(new Vector3(x, 0f, 0f), 0f, _profile, "Viewer " + x);

        private VisionCategory NewCategory(string name)
        {
            var category = ScriptableObject.CreateInstance<VisionCategory>();
            category.name = name;
            _owned.Add(category);
            return category;
        }

        private Faction NewFaction()
        {
            var faction = ScriptableObject.CreateInstance<Faction>();
            _owned.Add(faction);
            return faction;
        }

        /// <summary>Registers everything and runs one tick (the clock moves a little first).</summary>
        private void Tick()
        {
            _room.Register();
            _world.AdvanceManualTime(0.05f);
            _world.Tick();
            _world.Collect();
        }

        private sealed class Counts
        {
            public int Noticed;
            public int Seen;
            public int Lost;
            public readonly List<VisibleTarget> Notices = new();
        }

        private static Counts Watch(VisionViewer viewer)
        {
            var counts = new Counts();
            viewer.ObjectNoticed += seen =>
            {
                counts.Noticed++;
                counts.Notices.Add(seen);
            };
            viewer.TargetSeen += _ => counts.Seen++;
            viewer.TargetLost += _ => counts.Lost++;
            return counts;
        }

        // ---- noticing --------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Object_InPlainView_IsNoticedOnce_AndStaysInVisible()
        {
            VisionViewer viewer = Viewer();
            VisionTarget body = _room.AddBody(InView, 0f, "Body");
            Counts counts = Watch(viewer);

            for (int i = 0; i < 4; i++)
                Tick();

            Assert.That(counts.Noticed, Is.EqualTo(1), "once, however long it stays in view");
            Assert.That(counts.Notices[0].Target, Is.SameAs(body));
            Assert.That(counts.Notices[0].Kind, Is.EqualTo(VisionTargetKind.Object));
            Assert.That(counts.Notices[0].Clarity, Is.GreaterThan(0.8f));
            Assert.That(viewer.HasNoticed(body), Is.True);
            Assert.That(viewer.NoticedCount, Is.EqualTo(1));
            Assert.That(viewer.TryGetVisible(body, out VisibleTarget seen), Is.True, "objects are in Visible while in view");
            Assert.That(seen.Kind, Is.EqualTo(VisionTargetKind.Object));
        }

        [Test]
        public void Object_FiresNoSeenOrLostEvents_ButCharactersStillDo()
        {
            VisionViewer viewer = Viewer();
            VisionTarget body = _room.AddBody(InView, 0f, "Body");
            VisionTarget human = _room.AddHumanoid(new Vector3(1f, 0f, 4f), "Guard");
            Counts counts = Watch(viewer);

            Tick();
            Assert.That(counts.Seen, Is.EqualTo(1), "only the character");
            Assert.That(counts.Noticed, Is.EqualTo(1));

            body.transform.position = new Vector3(0f, 0f, -6f); // out of the cones
            human.transform.position = new Vector3(0f, 0f, -6f);
            Tick();
            Assert.That(viewer.Visible.Count, Is.EqualTo(0));
            Assert.That(counts.Lost, Is.EqualTo(1), "the character is lost, the object is not reported lost");
        }

        [Test]
        public void Object_NoticedAgain_AfterMarkChanged()
        {
            VisionViewer viewer = Viewer();
            VisionTarget door = _room.AddDoor(new Vector3(0f, 0f, 4f), 90f);
            Counts counts = Watch(viewer);
            Assert.That(door.StateVersion, Is.EqualTo(0));

            Tick();
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(1));

            door.MarkChanged();
            Assert.That(door.StateVersion, Is.EqualTo(1));
            Assert.That(viewer.HasNoticed(door), Is.False, "the state it noticed is gone");
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(2));
            Assert.That(viewer.HasNoticed(door), Is.True);
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(2), "once per state");
        }

        [Test]
        public void Object_ChangedWhileOutOfView_IsNoticedWhenItComesBack_AndNotWhenUnchanged()
        {
            VisionViewer viewer = Viewer();
            VisionTarget item = _room.AddItem(new Vector3(0f, 0f, 3f));
            Counts counts = Watch(viewer);
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(1));

            item.transform.position = new Vector3(0f, 0f, -5f);
            Tick();
            item.transform.position = new Vector3(0f, 0f, 3f);
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(1), "left and came back unchanged: already known");

            item.transform.position = new Vector3(0f, 0f, -5f);
            Tick();
            item.MarkChanged();
            item.transform.position = new Vector3(0f, 0f, 3f);
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(2), "changed while away");
        }

        [Test]
        public void Threshold_DecidesWhenItIsNoticed_ObjectIsVisibleMeanwhile()
        {
            VisionViewer viewer = Viewer();
            VisionTarget item = _room.AddItem(new Vector3(0f, 0f, 12f));
            Counts counts = Watch(viewer);
            Assert.That(item.NoticeThreshold, Is.EqualTo(0.25f), "default");

            item.NoticeThreshold = 0.95f;
            Tick();
            Assert.That(viewer.TryGetVisible(item, out VisibleTarget seen), Is.True);
            Assert.That(seen.Clarity, Is.InRange(0.3f, 0.9f), "far but clear");
            Assert.That(counts.Noticed, Is.EqualTo(0), "clarity below the threshold: seen, not noticed");
            Assert.That(viewer.HasNoticed(item), Is.False);

            item.NoticeThreshold = 0.2f;
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(1));
            Assert.That(counts.Notices[0].Clarity, Is.GreaterThanOrEqualTo(0.2f));

            item.NoticeThreshold = 2f;
            Assert.That(item.NoticeThreshold, Is.EqualTo(1f), "clamped to 0..1");
        }

        [Test]
        public void Threshold_ZeroNoticesAnythingVisible()
        {
            VisionViewer viewer = Viewer();
            VisionTarget item = _room.AddItem(new Vector3(0f, 0f, 22f));
            item.NoticeThreshold = 0f;
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(viewer.TryGetVisible(item, out _), Is.True);
            Assert.That(counts.Noticed, Is.EqualTo(1));
        }

        // ---- filters ---------------------------------------------------------------------------------------------------------------------

        [Test]
        public void NoticeCategories_OnlyListedCategoriesAreScanned_EmptyMeansAll()
        {
            VisionCategory bodyCategory = NewCategory("Body");
            VisionCategory itemCategory = NewCategory("Item");
            VisionViewer picky = Viewer(-0.5f);
            VisionViewer everything = Viewer(0.5f);
            VisionTarget body = _room.AddBody(new Vector3(-1f, 0f, 4f), 0f, "Body", bodyCategory);
            VisionTarget item = _room.AddItem(new Vector3(1f, 0f, 3f), "Item", itemCategory);
            VisionTarget bare = _room.AddItem(new Vector3(0f, 0f, 3f), "Bare Item");
            picky.AddNoticeCategory(bodyCategory);
            picky.AddNoticeCategory(bodyCategory);
            Counts pickyCounts = Watch(picky);
            Counts allCounts = Watch(everything);

            Tick();

            Assert.That(picky.NoticeCategories.Count, Is.EqualTo(1), "listing it twice lists it once");
            Assert.That(pickyCounts.Noticed, Is.EqualTo(1));
            Assert.That(pickyCounts.Notices[0].Target, Is.SameAs(body));
            Assert.That(picky.TryGetVisible(item, out _), Is.False, "another category is not scanned");
            Assert.That(picky.TryGetVisible(bare, out _), Is.False, "no category is not in the list");
            Assert.That(picky.TryGetLos(item, out _), Is.False, "culled before line of sight");
            Assert.That(picky.IgnoresObject(item), Is.True);
            Assert.That(picky.IgnoresObject(body), Is.False);
            Assert.That(allCounts.Noticed, Is.EqualTo(3), "an empty list notices every object");
            Assert.That(everything.IgnoresObject(bare), Is.False);

            picky.ClearNoticeCategories();
            Tick();
            Assert.That(pickyCounts.Noticed, Is.EqualTo(3), "the others are noticed once they are allowed");
            picky.RemoveNoticeCategory(bodyCategory);
            Assert.That(picky.NoticeCategories.Count, Is.EqualTo(0));
        }

        [Test]
        public void NoticeCategories_DoNotFilterCharacters()
        {
            VisionViewer viewer = Viewer();
            viewer.AddNoticeCategory(NewCategory("Body"));
            VisionTarget human = _room.AddHumanoid(InView);
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(viewer.TryGetVisible(human, out _), Is.True);
            Assert.That(counts.Seen, Is.EqualTo(1));
        }

        [Test]
        public void IgnoreObjects_ObjectsAreNotScannedOrNoticed_CharactersAre()
        {
            VisionViewer viewer = Viewer();
            viewer.IgnoreObjects = true;
            VisionTarget body = _room.AddBody(new Vector3(-1f, 0f, 4f));
            VisionTarget human = _room.AddHumanoid(new Vector3(1f, 0f, 4f));
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(counts.Noticed, Is.EqualTo(0));
            Assert.That(viewer.TryGetVisible(body, out _), Is.False);
            Assert.That(viewer.TryGetLos(body, out _), Is.False, "no rays for it");
            Assert.That(viewer.TryGetVisible(human, out _), Is.True);
            Assert.That(_world.Explain(viewer, body).Verdict, Is.EqualTo(VisionVerdict.IgnoredObject));

            viewer.IgnoreObjects = false;
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(1));
            Assert.That(viewer.TryGetVisible(body, out _), Is.True);
        }

        [Test]
        public void NoticeCategories_CategoryIdsAbove64_AreStillFilteredExactly()
        {
            // 66 live categories: the last ones get ids above the 64 that fit a mask (they pass any mask in the scan job).
            var categories = new List<VisionCategory>();
            for (int i = 0; i < 66; i++)
            {
                VisionCategory category = NewCategory("Category " + i);
                _ = category.Id;
                categories.Add(category);
            }

            VisionCategory listedHigh = categories[65];
            VisionCategory otherHigh = categories[64];
            VisionCategory otherLow = categories[0];
            Assert.That(listedHigh.Id, Is.GreaterThan(64));
            Assert.That(otherHigh.Id, Is.GreaterThan(64));

            VisionViewer viewer = Viewer();
            viewer.AddNoticeCategory(listedHigh);
            VisionTarget wanted = _room.AddBody(new Vector3(-1f, 0f, 4f), 0f, "Wanted", listedHigh);
            VisionTarget high = _room.AddItem(new Vector3(1f, 0f, 3f), "Other High", otherHigh);
            VisionTarget low = _room.AddItem(new Vector3(0f, 0f, 3f), "Other Low", otherLow);
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(counts.Noticed, Is.EqualTo(1));
            Assert.That(counts.Notices[0].Target, Is.SameAs(wanted));
            Assert.That(viewer.TryGetVisible(high, out _), Is.False, "an unlisted category above 64 is not in the results");
            Assert.That(viewer.TryGetVisible(low, out _), Is.False, "a listed category above 64 does not let every category through");
            Assert.That(viewer.IgnoresObject(high), Is.True);
            Assert.That(viewer.IgnoresObject(low), Is.True);
            Assert.That(_world.Explain(viewer, high).Verdict, Is.EqualTo(VisionVerdict.IgnoredObject));
        }

        [Test]
        public void NoticeCategories_DestroyedCategorysReusedId_DoesNotLetTheNewCategoryThrough()
        {
            VisionCategory doomed = ScriptableObject.CreateInstance<VisionCategory>();
            doomed.name = "Doomed";
            int doomedId = doomed.Id;
            VisionCategory kept = NewCategory("Kept");
            VisionViewer viewer = Viewer();
            viewer.AddNoticeCategory(doomed);
            viewer.AddNoticeCategory(kept);
            Tick(); // the viewer's filter is in use

            Object.DestroyImmediate(doomed);
            VisionCategory newcomer = NewCategory("Newcomer");
            Assert.That(newcomer.Id, Is.EqualTo(doomedId), "the destroyed category's slot is reused");
            VisionTarget item = _room.AddItem(new Vector3(0f, 0f, 3f), "Newcomer Item", newcomer);
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(counts.Noticed, Is.EqualTo(0));
            Assert.That(viewer.TryGetVisible(item, out _), Is.False);
            Assert.That(viewer.IgnoresObject(item), Is.True);

            viewer.RemoveNoticeCategory(kept); // only a destroyed slot left: like an empty list, every category
            Tick();
            Assert.That(viewer.IgnoresObject(item), Is.False);
            Assert.That(counts.Noticed, Is.EqualTo(1));
        }

        [Test]
        public void IgnoredFaction_DestroyedFactionsReusedId_DoesNotHideTheNewFaction()
        {
            var doomed = ScriptableObject.CreateInstance<Faction>();
            int doomedId = doomed.Id;
            VisionViewer viewer = Viewer();
            viewer.IgnoreFaction(doomed);
            Assert.That(viewer.Ignores(doomed), Is.True);
            Tick();

            Object.DestroyImmediate(doomed);
            Faction newcomer = NewFaction();
            Assert.That(newcomer.Id, Is.EqualTo(doomedId), "the destroyed faction's slot is reused");
            VisionTarget human = _room.AddHumanoid(InView);
            human.Faction = newcomer;
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(viewer.Ignores(newcomer), Is.False);
            Assert.That(viewer.TryGetVisible(human, out _), Is.True);
            Assert.That(counts.Seen, Is.EqualTo(1));
            Assert.That(_world.Explain(viewer, human).Verdict, Is.Not.EqualTo(VisionVerdict.IgnoredFaction));
        }

        [Test]
        public void IgnoredFaction_IdsAbove64_AreStillIgnoredExactly()
        {
            Faction high = null;
            for (int i = 0; i < 200 && (high == null || high.Id <= 64); i++)
                high = NewFaction();
            Assert.That(high.Id, Is.GreaterThan(64));
            Faction otherHigh = NewFaction();
            Assert.That(otherHigh.Id, Is.GreaterThan(64));

            VisionViewer viewer = Viewer();
            viewer.IgnoreFaction(high);
            VisionTarget ignored = _room.AddHumanoid(new Vector3(-1f, 0f, 4f), "Ignored");
            ignored.Faction = high;
            VisionTarget other = _room.AddHumanoid(new Vector3(1f, 0f, 4f), "Other");
            other.Faction = otherHigh;
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(viewer.Ignores(high), Is.True);
            Assert.That(viewer.Ignores(otherHigh), Is.False);
            Assert.That(viewer.TryGetVisible(ignored, out _), Is.False, "a faction above 64 has no mask bit: the results drop it by reference");
            Assert.That(viewer.TryGetVisible(other, out _), Is.True);
            Assert.That(counts.Seen, Is.EqualTo(1));
            Assert.That(_world.Explain(viewer, ignored).Verdict, Is.EqualTo(VisionVerdict.IgnoredFaction));
        }

        [Test]
        public void NoticeCategories_ChangedBetweenScanAndResults_TheResultsFollowTheFilter()
        {
            VisionViewer viewer = Viewer();
            VisionTarget item = _room.AddItem(new Vector3(0f, 0f, 3f));
            Counts counts = Watch(viewer);
            _world.Mode = VisionWorld.ScanMode.Scheduled;
            _room.Register();
            _world.AdvanceManualTime(0.05f);
            _world.Tick(); // scanned with no filter, results not collected yet
            viewer.IgnoreObjects = true;
            _world.Collect();

            Assert.That(counts.Noticed, Is.EqualTo(0));
            Assert.That(viewer.TryGetVisible(item, out _), Is.False);
        }

        // ---- kind changes and handlers ---------------------------------------------------------------------------------------------------

        [Test]
        public void KindChangedInView_CharacterIsLostWhenItBecomesAnObject_AndSeenWhenItIsACharacterAgain()
        {
            VisionViewer viewer = Viewer();
            VisionTarget guard = _room.AddHumanoid(InView, "Guard");
            Counts counts = Watch(viewer);
            Tick();
            Assert.That(counts.Seen, Is.EqualTo(1));

            guard.Kind = VisionTargetKind.Object; // the guard goes down: a body
            Tick();
            Assert.That(counts.Lost, Is.EqualTo(1), "the character the AI tracked is lost");
            Assert.That(counts.Noticed, Is.EqualTo(1), "the body is noticed");
            Assert.That(viewer.TryGetClearest(out _), Is.False);

            guard.Kind = VisionTargetKind.Character; // up again
            Tick();
            Assert.That(counts.Seen, Is.EqualTo(2), "seen again as a character");
            Tick();
            Assert.That(counts.Seen, Is.EqualTo(2));
            Assert.That(counts.Lost, Is.EqualTo(1));

            guard.Kind = VisionTargetKind.Object;
            Tick();
            guard.transform.position = new Vector3(0f, 0f, -6f); // the body leaves the cones: no lost event for an object
            Tick();
            Assert.That(counts.Lost, Is.EqualTo(2), "lost once when it became an object, not again when it left");
        }

        [Test]
        public void HandlerDisablesTheViewer_TheRebuildIsAnnouncedInFull_ThenEverythingIsLost()
        {
            VisionViewer viewer = Viewer();
            _room.AddBody(new Vector3(-1f, 0f, 4f));
            _room.AddItem(new Vector3(1f, 0f, 3f));
            _room.AddHumanoid(new Vector3(-0.5f, 0f, 6f), "Guard A");
            _room.AddHumanoid(new Vector3(0.5f, 0f, 6f), "Guard B");
            Counts counts = Watch(viewer);
            viewer.ObjectNoticed += _ =>
            {
                if (viewer.IsRegistered)
                    viewer.Unregister(); // found a body: this AI stops looking
            };
            viewer.TargetSeen += _ =>
            {
                if (viewer.IsRegistered)
                    viewer.Unregister();
            };

            Assert.DoesNotThrow(Tick);

            Assert.That(counts.Seen, Is.EqualTo(2), "both seen events of the rebuild still fire");
            Assert.That(counts.Noticed, Is.EqualTo(2));
            Assert.That(counts.Lost, Is.EqualTo(2), "then both characters are lost");
            Assert.That(viewer.Visible.Count, Is.EqualTo(0));
        }

        // ---- memory ----------------------------------------------------------------------------------------------------------------------

        [Test]
        public void Forget_NoticesAgain_ForgetAll_ForgetsEverything()
        {
            VisionViewer viewer = Viewer();
            VisionTarget body = _room.AddBody(new Vector3(-1f, 0f, 4f));
            VisionTarget item = _room.AddItem(new Vector3(1f, 0f, 3f));
            Counts counts = Watch(viewer);
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(2));

            Assert.That(viewer.Forget(body), Is.True);
            Assert.That(viewer.Forget(body), Is.False, "nothing left to forget");
            Assert.That(viewer.HasNoticed(body), Is.False);
            Assert.That(viewer.HasNoticed(item), Is.True);
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(3));
            Assert.That(counts.Notices[2].Target, Is.SameAs(body));

            viewer.ForgetAll();
            Assert.That(viewer.NoticedCount, Is.EqualTo(0));
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(5));
            Assert.That(viewer.Forget(null), Is.False);
            Assert.That(viewer.HasNoticed(null), Is.False);
        }

        [Test]
        public void Forget_InsideTheHandler_NoticesAgainNextScan()
        {
            VisionViewer viewer = Viewer();
            VisionTarget item = _room.AddItem(new Vector3(0f, 0f, 3f));
            int noticed = 0;
            viewer.ObjectNoticed += seen =>
            {
                noticed++;
                if (noticed == 1)
                    viewer.Forget(seen.Target);
            };

            Tick();
            Assert.That(noticed, Is.EqualTo(1));
            Assert.That(viewer.HasNoticed(item), Is.False);
            Tick();
            Assert.That(noticed, Is.EqualTo(2));
            Tick();
            Assert.That(noticed, Is.EqualTo(2));
        }

        [Test]
        public void DestroyedTarget_IsPrunedFromTheMemory_AndNeverReportedLost()
        {
            VisionViewer viewer = Viewer();
            VisionTarget body = _room.AddBody(new Vector3(-1f, 0f, 4f));
            VisionTarget item = _room.AddItem(new Vector3(1f, 0f, 3f));
            Counts counts = Watch(viewer);
            Tick();
            Assert.That(viewer.NoticedCount, Is.EqualTo(2));

            Object.DestroyImmediate(body.gameObject); // still registered, like a target destroyed mid-frame
            Tick();
            Tick();

            Assert.That(viewer.NoticedCount, Is.EqualTo(1), "the destroyed object is dropped");
            Assert.That(viewer.HasNoticed(item), Is.True);
            Assert.That(counts.Lost, Is.EqualTo(0), "objects have no lost event");
            Assert.That(viewer.Visible.Count, Is.EqualTo(1));
        }

        [Test]
        public void Memory_PrunesOnItsOwnWhileScanning()
        {
            VisionViewer viewer = Viewer();
            var items = new List<VisionTarget>();
            for (int i = 0; i < 6; i++)
                items.Add(_room.AddItem(new Vector3(i * 0.5f - 1.25f, 0f, 3f), "Item " + i));
            Tick();
            Assert.That(viewer.NoticedCount, Is.EqualTo(6));

            for (int i = 0; i < 6; i++)
            {
                items[i].Unregister();
                Object.DestroyImmediate(items[i].gameObject);
            }

            for (int i = 0; i < 70; i++)
                Tick();

            Assert.That(viewer.NoticedCount, Is.EqualTo(0));
        }

        [Test]
        public void TwoViewers_EachNoticeOnce_AndWhoSeesWorksForObjects()
        {
            VisionViewer a = Viewer(-1f);
            VisionViewer b = Viewer(1f);
            VisionTarget body = _room.AddBody(InView);
            Counts countsA = Watch(a);
            Counts countsB = Watch(b);

            Tick();
            Tick();

            Assert.That(countsA.Noticed, Is.EqualTo(1));
            Assert.That(countsB.Noticed, Is.EqualTo(1));
            var witnesses = new List<VisionViewer>();
            Assert.That(_world.WhoSees(body, witnesses), Is.EqualTo(2));
            Assert.That(witnesses, Is.EquivalentTo(new[] { a, b }));

            body.MarkChanged();
            Tick();
            Assert.That(countsA.Noticed, Is.EqualTo(2));
            Assert.That(countsB.Noticed, Is.EqualTo(2));
        }

        [Test]
        public void OneViewerNoticing_DoesNotUseUpAnothers()
        {
            VisionViewer a = Viewer(-1f);
            VisionViewer b = Viewer(1f);
            VisionTarget body = _room.AddBody(InView);
            Counts countsB = Watch(b);
            b.IgnoreObjects = true;
            Tick();
            Assert.That(a.HasNoticed(body), Is.True);
            Assert.That(b.HasNoticed(body), Is.False);

            b.IgnoreObjects = false;
            Tick();
            Assert.That(countsB.Noticed, Is.EqualTo(1));
        }

        [Test]
        public void ViewerDisabled_KeepsItsMemory_UntilForgetAll()
        {
            VisionViewer viewer = Viewer();
            VisionTarget body = _room.AddBody(InView);
            Counts counts = Watch(viewer);
            Tick();
            Assert.That(counts.Noticed, Is.EqualTo(1));

            viewer.Unregister();
            Assert.That(viewer.Visible.Count, Is.EqualTo(0));
            Assert.That(counts.Lost, Is.EqualTo(0));
            Tick(); // registers again
            Assert.That(counts.Noticed, Is.EqualTo(1), "it still knows the body");
            Assert.That(viewer.HasNoticed(body), Is.True);
        }

        // ---- results, stimuli, queries ---------------------------------------------------------------------------------------------------

        private sealed class SinkRecorder : IStimulusSink
        {
            public readonly List<Stimulus> Received = new();
            public void Receive(in Stimulus stimulus) => Received.Add(stimulus);
        }

        [Test]
        public void Sink_GetsAVisionStimulus_OnceWhenAnObjectIsNoticed_CharactersEveryScan()
        {
            VisionCategory category = NewCategory("Body");
            VisionViewer viewer = Viewer();
            var sink = new SinkRecorder();
            viewer.Sink = sink;
            Faction faction = ScriptableObject.CreateInstance<Faction>();
            _owned.Add(faction);
            VisionTarget body = _room.AddBody(new Vector3(-1f, 0f, 4f), 0f, "Body", category);
            body.Faction = faction;
            VisionTarget human = _room.AddHumanoid(new Vector3(1f, 0f, 4f));

            Tick();
            Tick();
            Tick();

            int bodyStimuli = 0;
            int humanStimuli = 0;
            foreach (Stimulus stimulus in sink.Received)
            {
                Assert.That(stimulus.Sense, Is.EqualTo(StimulusSense.Vision));
                if (ReferenceEquals(stimulus.Source, body))
                {
                    bodyStimuli++;
                    Assert.That(stimulus.Strength, Is.GreaterThan(0.25f));
                    Assert.That(stimulus.Faction, Is.SameAs(faction));
                    Assert.That(stimulus.Category, Is.Null, "the Stimulus category is a NoiseCategory: the VisionCategory is on the Source target");
                    Assert.That(stimulus.Position, Is.EqualTo(body.transform.position));
                }
                else if (ReferenceEquals(stimulus.Source, human))
                {
                    humanStimuli++;
                }
            }

            Assert.That(bodyStimuli, Is.EqualTo(1), "once per noticing");
            Assert.That(humanStimuli, Is.EqualTo(3), "a character is sent after every scan");
            Assert.That(((VisionTarget)sink.Received.Find(s => ReferenceEquals(s.Source, body)).Source).Category, Is.SameAs(category));
        }

        [Test]
        public void TryGetClearest_ConsidersCharactersUnlessAskedForObjects()
        {
            VisionViewer viewer = Viewer();
            VisionTarget body = _room.AddBody(new Vector3(0f, 0f, 3f));
            VisionTarget human = _room.AddHumanoid(new Vector3(0f, 0f, 12f)); // far: less clear than the body
            Tick();

            Assert.That(viewer.TryGetClearest(out VisibleTarget clearest), Is.True);
            Assert.That(clearest.Target, Is.SameAs(human), "objects do not take the character slot");
            Assert.That(viewer.TryGetClearest(VisionTargetKind.Object, out VisibleTarget clearestObject), Is.True);
            Assert.That(clearestObject.Target, Is.SameAs(body));
        }

        [Test]
        public void Evaluate_WorksForObjects()
        {
            VisionTarget body = _room.AddBody(InView);
            _room.Register();

            bool seen = _world.Evaluate(new Vector3(0f, 1.6f, 0f), Quaternion.identity, _profile, body, out VisibleTarget result);

            Assert.That(seen, Is.True);
            Assert.That(result.Kind, Is.EqualTo(VisionTargetKind.Object));
            Assert.That(result.Clarity, Is.GreaterThan(0.8f));
        }

        [Test]
        public void Explain_ShowsKindCategoryThresholdAndNoticedState()
        {
            VisionCategory category = NewCategory("Open Door");
            VisionViewer viewer = Viewer();
            VisionTarget door = _room.AddDoor(new Vector3(0f, 0f, 4f), 90f, "Back Door", category);
            door.NoticeThreshold = 0.4f;

            Tick();
            VisionExplanation x = _world.Explain(viewer, door);

            Assert.That(x.Verdict, Is.EqualTo(VisionVerdict.Seen));
            Assert.That(x.Kind, Is.EqualTo(VisionTargetKind.Object));
            Assert.That(x.Category, Is.SameAs(category));
            Assert.That(x.NoticeThreshold, Is.EqualTo(0.4f));
            Assert.That(x.StateVersion, Is.EqualTo(0));
            Assert.That(x.Noticed, Is.True);
            Assert.That(x.AboveThreshold, Is.True);
            Assert.That(x.Summary(), Does.Contain("object: category Open Door").And.Contain("notice threshold 0.40").And.Contain("noticed"));

            door.MarkChanged();
            x = _world.Explain(viewer, door);
            Assert.That(x.Noticed, Is.False);
            Assert.That(x.StateVersion, Is.EqualTo(1));
            Assert.That(x.Summary(), Does.Contain("not noticed yet"));

            VisionTarget human = _room.AddHumanoid(new Vector3(1f, 0f, 4f));
            Tick();
            VisionExplanation c = _world.Explain(viewer, human);
            Assert.That(c.Kind, Is.EqualTo(VisionTargetKind.Character));
            Assert.That(c.Summary(), Does.Not.Contain("object:"));
        }

        [Test]
        public void DebugLines_ObjectsAreDrawnLikeCharacters()
        {
            VisionViewer viewer = Viewer();
            _room.AddBody(InView);
            _room.Register();
            _world.Tick();

            viewer.DrawDebug = true;
            VisionDebugDraw.Frame(_world);
            int seen = VisionDebugDraw.CountLines(VisionDebugDraw.SeenColor);
            viewer.DrawDebug = false;
            VisionDebugDraw.Frame(_world);

            Assert.That(seen, Is.EqualTo(6), "one line to each of the body's points");
        }

        [Test]
        public void Object_BehindACrate_IsBlocked_AndNeverNoticed()
        {
            VisionViewer viewer = Viewer();
            _room.AddCrate(2f, 1.2f);
            VisionTarget body = _room.AddBody(new Vector3(0f, 0f, 4f), 90f);
            Counts counts = Watch(viewer);

            Tick();

            Assert.That(viewer.TryGetVisible(body, out _), Is.False);
            Assert.That(counts.Noticed, Is.EqualTo(0));
            Assert.That(_world.Explain(viewer, body).Verdict, Is.EqualTo(VisionVerdict.Blocked));
        }

        // ---- no garbage ------------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// Objects walking in and out of the cones, noticed, changed and forgotten, characters beside them, viewers with filters: after warm-up
        /// (memory and pools at their high-water mark) the noticing step allocates nothing.
        /// </summary>
        [Test]
        public void Churn_ObjectNoticing_AllocatesNoManagedMemory_AfterWarmUp()
        {
            VisionCategory category = NewCategory("Body");
            var viewers = new List<VisionViewer>();
            for (int i = 0; i < 3; i++)
                viewers.Add(_room.AddViewer(new Vector3(i * 2f - 2f, 0f, 0f), 0f, _profile, "Viewer " + i));
            viewers[2].AddNoticeCategory(category);
            var sink = new CountingSink();
            viewers[1].Sink = sink;
            int noticed = 0;
            foreach (VisionViewer viewer in viewers)
                viewer.ObjectNoticed += _ => noticed++;

            var objects = new List<VisionTarget>();
            for (int i = 0; i < 8; i++)
            {
                VisionTarget target = i % 3 == 0
                    ? _room.AddBody(new Vector3(i - 4f, 0f, 5f), i * 20f, "Body " + i, category)
                    : i % 3 == 1 ? _room.AddItem(new Vector3(i - 4f, 0f, 5f), "Item " + i) : _room.AddDoor(new Vector3(i - 4f, 0f, 5f), 90f, "Door " + i);
                objects.Add(target);
            }

            _room.AddHumanoid(new Vector3(0f, 0f, 6f), "Guard");
            _room.Register();

            using ProfilerRecorder gc = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
            long allocated = 0;
            int frame = 0;

            void Frames(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    frame++;
                    for (int t = 0; t < objects.Count; t++)
                    {
                        float phase = frame * (0.03f + t * 0.007f) + t;
                        objects[t].transform.position = new Vector3(t - 4f + Mathf.Sin(phase) * 3f, 0f, 3f + Mathf.Cos(phase * 0.8f) * 4f + 1.5f);
                    }

                    if (frame % 7 == 0)
                        objects[frame / 7 % objects.Count].MarkChanged();
                    if (frame % 31 == 0)
                        viewers[0].Forget(objects[frame / 31 % objects.Count]);
                    if (frame % 97 == 0)
                        viewers[1].ForgetAll();
                    _world.AdvanceManualTime(0.05f);
                    long before = gc.CurrentValue;
                    _world.Tick();
                    _world.Collect();
                    viewers[0].HasNoticed(objects[2]);
                    allocated += gc.CurrentValue - before;
                }
            }

            for (int i = 0; i < 6; i++)
            {
                _world.AdvanceManualTime(0.2f);
                _world.Tick();
                _world.Collect();
            }

            Frames(300);

            long quietest = long.MaxValue;
            var windows = new System.Text.StringBuilder();
            for (int window = 0; window < 10; window++)
            {
                allocated = 0;
                Frames(60);
                windows.Append(allocated).Append(' ');
                quietest = System.Math.Min(quietest, allocated);
            }

            Assert.That(noticed, Is.GreaterThan(20), "objects were noticed along the way");
            Assert.That(quietest, Is.LessThan(128), $"no managed allocation while noticing objects (bytes per window of 60 ticks: {windows})");
        }

        private sealed class CountingSink : IStimulusSink
        {
            public int Count;
            public void Receive(in Stimulus stimulus) => Count++;
        }
    }
}
