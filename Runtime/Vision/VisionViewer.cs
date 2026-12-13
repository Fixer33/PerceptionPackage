using System.Collections.Generic;
using UnityEngine;

namespace Fixer33.Perception.Vision
{
    /// <summary>
    /// Eyes (design 7.0). Every <see cref="ScanInterval"/> (staggered per viewer) the <see cref="VisionWorld"/> tests every target point
    /// against this viewer's cone profile. Enabled viewers are listed in <see cref="All"/>. The viewer never sees its own
    /// <see cref="Self"/> target.
    /// </summary>
    [AddComponentMenu("Fixer33/Perception/Vision Viewer")]
    public sealed partial class VisionViewer : MonoBehaviour
    {
        private static readonly List<VisionViewer> Enabled = new();

        [Tooltip("Where the eyes are and which way they look (a head bone). Empty = this transform.")]
        [SerializeField] private Transform _eye;

        [SerializeField] private VisionConeProfile _profile;

        [Tooltip("Targets of these factions are skipped (cheap culling; relevance is the game's job). Up to 64 factions.")]
        [SerializeField] private List<Faction> _ignoredFactions = new();

        [Tooltip("Objects (bodies, open doors, items; VisionTarget kind Object) are not scanned at all: nothing in Visible, nothing noticed.")]
        [SerializeField] private bool _ignoreObjects;

        [Tooltip("Objects of these categories are noticed; the others are not scanned (an object without a category is skipped too). Empty = every category. Up to 64 categories.")]
        [SerializeField] private List<VisionCategory> _noticeCategories = new();

        [Tooltip("Seconds between scans, 0 = every world tick. Each viewer starts at its own offset so scans spread over frames.")]
        [SerializeField, Min(0f)] private float _scanInterval = 0.1f;

        [Tooltip("Draw this viewer's cones and its rays to the target points while playing (see VisionDebugDraw). Costs nothing when off.")]
        [SerializeField] private bool _drawDebug;

        private bool _debugCounted;
        private VisionTarget _self;
        private bool _selfResolved;
        private bool _phaseSet;
        private bool _registered;
        private float _nextScan;
        private float _scanBefore;
        private Dictionary<VisionTarget, VisionLosRecord> _los;
        private readonly List<VisionTarget> _lostTargets = new(InitialTargets);

        /// <summary>
        /// Targets a viewer has room for before its lists and its result map grow (one allocation each, once, at the high-water mark of what
        /// the viewer has seen at one time). Made when the viewer is enabled, so a scan that meets its first targets allocates nothing.
        /// </summary>
        private const int InitialTargets = 8;

        public static IReadOnlyList<VisionViewer> All => Enabled;

        /// <summary>How many enabled viewers have <see cref="DrawDebug"/> on (the world draws nothing when this and the global toggle are off).</summary>
        internal static int DebugViewerCount { get; private set; }

        /// <summary>The eye transform: the one set, else this object's own.</summary>
        public Transform Eye
        {
            get => _eye != null ? _eye : transform;
            set
            {
                _eye = value;
            }
        }

        /// <summary>
        /// Draw this viewer's cones and the rays to its target points (green = seen, yellow = through see-through blockers, red = blocked,
        /// grey = not tested) while playing, in the Scene view and, with <see cref="VisionDebugDraw.DrawInGameView"/>, the Game view.
        /// </summary>
        public bool DrawDebug
        {
            get => _drawDebug;
            set
            {
                _drawDebug = value;
                SyncDebugCount();
            }
        }

        private void SyncDebugCount()
        {
            bool counted = _registered && _drawDebug;
            if (counted == _debugCounted)
                return;
            _debugCounted = counted;
            DebugViewerCount += counted ? 1 : -1;
        }

        public Vector3 EyePosition => Eye.position;
        public Quaternion EyeRotation => Eye.rotation;

        /// <summary>Viewers without a profile are not scanned.</summary>
        public VisionConeProfile Profile
        {
            get => _profile;
            set
            {
                if (_profile == value)
                    return;
                _profile = value;
            }
        }

        public IReadOnlyList<Faction> IgnoredFactions => _ignoredFactions;

        /// <summary>
        /// Objects are skipped entirely (default false): they are not scanned, never in <see cref="Visible"/>, never noticed. Characters are not
        /// affected.
        /// </summary>
        public bool IgnoreObjects
        {
            get => _ignoreObjects;
            set => _ignoreObjects = value;
        }

        /// <summary>
        /// The object categories this viewer notices (empty = every category). With categories listed, an object of another category, or one without
        /// a category, is skipped like an ignored faction: not scanned, not in <see cref="Visible"/>. Change them with <see cref="AddNoticeCategory"/>.
        /// </summary>
        public IReadOnlyList<VisionCategory> NoticeCategories => _noticeCategories;

        public void AddNoticeCategory(VisionCategory category)
        {
            if (category == null || _noticeCategories.Contains(category))
                return;
            _noticeCategories.Add(category);
        }

        public void RemoveNoticeCategory(VisionCategory category) => _noticeCategories.Remove(category);

        public void ClearNoticeCategories() => _noticeCategories.Clear();

        /// <summary>
        /// True when this viewer skips <paramref name="target"/> because it is an object it does not notice (<see cref="IgnoreObjects"/>, <see cref="NoticeCategories"/>).
        /// Compared by reference, like <see cref="StealthZone.Affects"/>: no 64-category limit and no stale bit when a destroyed category's id is reused.
        /// A list with only empty or destroyed slots notices every category. The scan job's mask is only a cheap first cut; this is the exact answer.
        /// </summary>
        public bool IgnoresObject(VisionTarget target)
        {
            if (target == null || !target.IsObject)
                return false;
            if (_ignoreObjects)
                return true;

            VisionCategory category = target.Category;
            bool anyListed = false;
            for (int i = 0; i < _noticeCategories.Count; i++)
            {
                VisionCategory listed = _noticeCategories[i];
                if (listed == null)
                    continue;
                if (category != null && listed == category)
                    return false;
                anyListed = true;
            }

            return anyListed;
        }

        /// <summary>
        /// The mask the scan job culls object categories with (0 = every category), made again for every scan from the live listed categories, so
        /// it never holds the bit of a destroyed one. It can only let too much through (a category id above 64 matches every mask): the results
        /// drop those with <see cref="IgnoresObject"/>.
        /// </summary>
        internal ulong ObjectCategoryMask
        {
            get
            {
                ulong mask = 0UL;
                for (int i = 0; i < _noticeCategories.Count; i++)
                {
                    VisionCategory category = _noticeCategories[i];
                    if (category != null)
                        mask |= category.MaskBit;
                }

                return mask;
            }
        }

        /// <summary>
        /// The target that belongs to this viewer (the AI's own body), never seen by it. Found once in this object or its parents; set it
        /// to override (null = no own target).
        /// </summary>
        public VisionTarget Self
        {
            get
            {
                if (!_selfResolved)
                {
                    _self = GetComponentInParent<VisionTarget>();
                    _selfResolved = true;
                }

                return _self;
            }
            set
            {
                _self = value;
                _selfResolved = true;
            }
        }

        public float ScanInterval
        {
            get => _scanInterval;
            set
            {
                _scanInterval = Mathf.Max(0f, value);
                _phaseSet = false;
            }
        }

        /// <summary>How many scans (batches this viewer was part of) have been taken (for tests and tools).</summary>
        public int ScansTaken { get; private set; }

        /// <summary>
        /// The line-of-sight result for <paramref name="target"/> from the latest completed scan of this viewer (design 7.0, step 2). False
        /// when the target was not a candidate in that scan (outside both cones, ignored, own target, invisible) or none completed yet. Results
        /// of a scan arrive in <see cref="VisionWorld.Collect"/> the frame after it, or a few frames later when a ray passed see-through blockers.
        /// </summary>
        public bool TryGetLos(VisionTarget target, out VisionTargetLos los)
        {
            if (_los != null && target != null && _los.TryGetValue(target, out VisionLosRecord record) && record.CommittedId > 0)
            {
                los = new VisionTargetLos(record);
                return true;
            }

            los = default;
            return false;
        }

        /// <summary>Number of targets with a line-of-sight result.</summary>
        public int LosCount
        {
            get
            {
                int count = 0;
                if (_los != null)
                {
                    foreach (VisionLosRecord record in _los.Values)
                    {
                        if (record.CommittedId > 0)
                            count++;
                    }
                }

                return count;
            }
        }

        /// <summary>The committed line-of-sight record of a target (for Explain and the debug lines).</summary>
        internal bool TryGetRecord(VisionTarget target, out VisionLosRecord record)
        {
            if (_los != null && target != null && _los.TryGetValue(target, out record) && record.CommittedId > 0)
                return true;

            record = null;
            return false;
        }

        /// <summary>Fills <paramref name="results"/> (cleared first, no allocation once it has room) with the line-of-sight results of every target of the latest scan.</summary>
        public void GetLosResults(List<VisionTargetLos> results)
        {
            results.Clear();
            if (_los == null)
                return;

            foreach (VisionLosRecord record in _los.Values)
            {
                if (record.CommittedId > 0)
                    results.Add(new VisionTargetLos(record));
            }
        }

        /// <summary>Targets of this faction are skipped.</summary>
        public void IgnoreFaction(Faction faction)
        {
            if (faction == null || _ignoredFactions.Contains(faction))
                return;
            _ignoredFactions.Add(faction);
        }

        public void StopIgnoringFaction(Faction faction)
        {
            _ignoredFactions.Remove(faction);
        }

        /// <summary>
        /// True when targets of this faction are skipped. Compared by reference, like <see cref="IgnoresObject"/>: no 64-faction limit and no stale
        /// bit when a destroyed faction's id is reused. A destroyed faction is never ignored. The scan job's mask is only a cheap first cut.
        /// </summary>
        public bool Ignores(Faction faction)
        {
            if (faction == null)
                return false;
            for (int i = 0; i < _ignoredFactions.Count; i++)
            {
                Faction listed = _ignoredFactions[i];
                if (listed != null && ReferenceEquals(listed, faction))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// The mask the scan job culls target factions with, made again for every scan from the live listed factions (a destroyed one has no bit, so
        /// a reused id never ignores an unrelated faction). It can only let too much through (a faction id above 64 has no bit): the results drop
        /// the targets <see cref="Ignores"/> says are ignored.
        /// </summary>
        internal ulong IgnoredMask
        {
            get
            {
                ulong mask = 0UL;
                for (int i = 0; i < _ignoredFactions.Count; i++)
                {
                    Faction faction = _ignoredFactions[i];
                    if (faction == null)
                        continue;
                    int id = faction.Id;
                    IdMask.WarnIfOver(id, faction);
                    mask |= IdMask.Bit(id);
                }

                return mask;
            }
        }

        /// <summary>
        /// True when this viewer's scan interval has run out at <paramref name="now"/> (every call when it is 0); moves its next scan time
        /// on. The world asks this once per tick. The first scan is spread by instance id so viewers do not all scan in the same frame.
        /// </summary>
        internal bool IsDue(float now)
        {
            if (_scanInterval > 0f)
            {
                if (!_phaseSet)
                {
                    _phaseSet = true;
                    _nextScan = now + StaggerPhase() * _scanInterval;
                }

                if (now < _nextScan)
                    return false;

                _scanBefore = _nextScan;

                // Stay on this viewer's grid of scan times even after a long frame.
                _nextScan += (Mathf.Floor((now - _nextScan) / _scanInterval) + 1f) * _scanInterval;
            }

            return true;
        }

        /// <summary>0..1, fixed per viewer (a hash of the instance id).</summary>
        internal float StaggerPhase() => Mathf.Min(0.999f, (uint)GetInstanceID() * 2654435761u / 4294967296f);

        internal void NoteScanned() => ScansTaken++;

        /// <summary>Takes back the scan the ray budget left out: it counts as not taken and is due again at the next tick (on its own grid of scan times).</summary>
        internal void DeferScan()
        {
            _nextScan = _scanBefore;
            if (ScansTaken > 0)
                ScansTaken--;
        }

        /// <summary>The number of this viewer's latest line-of-sight scan (pairs that a scan does not touch are dropped).</summary>
        internal int LosScan;

        internal void BeginLosScan() => LosScan++;

        internal VisionLosRecord GetOrAddLos(VisionTarget target)
        {
            _los ??= new Dictionary<VisionTarget, VisionLosRecord>(InitialTargets);
            if (!_los.TryGetValue(target, out VisionLosRecord record))
            {
                record = VisionLosPool.AcquireRecord(this, target);
                _los.Add(target, record);
            }

            record.TouchedScan = LosScan;
            return record;
        }

        /// <summary>Drops the results of the targets the scan just read did not reach (they left the cones).</summary>
        internal void EndLosScan()
        {
            if (_los == null || _los.Count == 0)
                return;

            _lostTargets.Clear();
            foreach (KeyValuePair<VisionTarget, VisionLosRecord> pair in _los)
            {
                if (pair.Value.TouchedScan != LosScan)
                    _lostTargets.Add(pair.Key);
            }

            for (int i = 0; i < _lostTargets.Count; i++)
            {
                VisionTarget target = _lostTargets[i];
                if (!_los.Remove(target, out VisionLosRecord record))
                    continue;

                if (record.WasCharacter)
                    _droppedVisible.Add(target); // reported as lost by the next rebuild (objects have no lost event)
                VisionLosPool.ReleaseRecord(record);
            }

            _lostTargets.Clear();
        }

        internal void ClearLos()
        {
            if (_los == null)
                return;

            foreach (VisionLosRecord record in _los.Values)
                VisionLosPool.ReleaseRecord(record);
            _los.Clear();
        }

        /// <summary>The batch the viewer was last put in and its index there (set by the world; valid when the stamp is the world's current one).</summary>
        internal int BatchStamp;

        internal int BatchIndex;

        /// <summary>In <see cref="All"/> (enabled).</summary>
        internal bool IsRegistered => _registered;

        private void OnEnable() => Register();

        private void OnDisable()
        {
            Unregister();
            _phaseSet = false;
            _selfResolved = false;
        }

        private void OnValidate()
        {
            _phaseSet = false;
            SyncDebugCount();
        }

        /// <summary>Adds this viewer to <see cref="All"/> (OnEnable does it; edit-mode tests call it themselves).</summary>
        internal void Register()
        {
            if (Enabled.Contains(this))
                return;
            Enabled.Add(this);
            _registered = true;
            _los ??= new Dictionary<VisionTarget, VisionLosRecord>(InitialTargets);
            SyncDebugCount();
        }

        internal void Unregister()
        {
            _registered = false;
            SyncDebugCount();
            ClearLos();
            ClearVisible();
            ClearSight();
            Enabled.Remove(this);
        }

        private void OnDrawGizmosSelected()
        {
            if (_profile == null)
                return;

            Transform eye = Eye;
            Gizmos.matrix = Matrix4x4.TRS(eye.position, eye.rotation, Vector3.one);
            Gizmos.color = new Color(1f, 0.85f, 0.2f, 0.8f);
            DrawCone(_profile.MainHalfAngle, _profile.MainRadius);
            Gizmos.color = new Color(1f, 0.5f, 0.1f, 0.6f);
            DrawCone(_profile.PeripheralHalfAngle, _profile.PeripheralRadius);
            Gizmos.matrix = Matrix4x4.identity;
        }

        private static void DrawCone(float halfAngle, float radius)
        {
            float rad = Mathf.Min(halfAngle, 179f) * Mathf.Deg2Rad;
            float ring = Mathf.Sin(rad) * radius;
            float forward = Mathf.Cos(rad) * radius;
            Gizmos.DrawLine(Vector3.zero, new Vector3(ring, 0f, forward));
            Gizmos.DrawLine(Vector3.zero, new Vector3(-ring, 0f, forward));
            Gizmos.DrawLine(Vector3.zero, new Vector3(0f, ring, forward));
            Gizmos.DrawLine(Vector3.zero, new Vector3(0f, -ring, forward));
            Gizmos.DrawLine(new Vector3(ring, 0f, forward), new Vector3(0f, ring, forward));
            Gizmos.DrawLine(new Vector3(0f, ring, forward), new Vector3(-ring, 0f, forward));
            Gizmos.DrawLine(new Vector3(-ring, 0f, forward), new Vector3(0f, -ring, forward));
            Gizmos.DrawLine(new Vector3(0f, -ring, forward), new Vector3(ring, 0f, forward));
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Enabled.Clear();
            DebugViewerCount = 0;
        }
    }
}
