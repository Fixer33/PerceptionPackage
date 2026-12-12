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

        [Tooltip("Seconds between scans, 0 = every world tick. Each viewer starts at its own offset so scans spread over frames.")]
        [SerializeField, Min(0f)] private float _scanInterval = 0.1f;

        [Tooltip("Draw this viewer's cones and its rays to the target points while playing (see VisionDebugDraw). Costs nothing when off.")]
        [SerializeField] private bool _drawDebug;

        private bool _debugCounted;
        private VisionTarget _self;
        private bool _selfResolved;
        private ulong _ignoredMask;
        private bool _masksDirty = true;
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
            _masksDirty = true;
        }

        public void StopIgnoringFaction(Faction faction)
        {
            if (_ignoredFactions.Remove(faction))
                _masksDirty = true;
        }

        /// <summary>True when targets of this faction are skipped.</summary>
        public bool Ignores(Faction faction)
        {
            EnsureMasks();
            return faction != null && (IdMask.Bit(faction.Id) & _ignoredMask) != 0;
        }

        /// <summary>Bit mask of the ignored faction ids (what the scan job tests target factions against).</summary>
        internal ulong IgnoredMask
        {
            get
            {
                EnsureMasks();
                return _ignoredMask;
            }
        }

        private void EnsureMasks()
        {
            if (!_masksDirty)
                return;

            _masksDirty = false;
            _ignoredMask = 0;
            for (int i = 0; i < _ignoredFactions.Count; i++)
            {
                Faction faction = _ignoredFactions[i];
                if (faction == null)
                    continue;
                int id = faction.Id;
                IdMask.WarnIfOver(id, faction);
                _ignoredMask |= IdMask.Bit(id);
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

                if (record.WasVisible)
                    _droppedVisible.Add(target); // reported as lost by the next rebuild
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
            _masksDirty = true;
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
