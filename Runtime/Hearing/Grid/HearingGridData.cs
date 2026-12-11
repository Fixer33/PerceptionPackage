using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// The baked sound grid of a location, plus its bake settings. Two resolutions:
    /// <list type="bullet">
    /// <item>Geometry voxels (<see cref="GeometryCellSize"/>, e.g. 0.1-0.2 m) describe what is solid and of which material. They exist only
    /// during the bake (and in the editor view); nothing of them is stored.</item>
    /// <item>Sound cells (<see cref="CellSize"/>, e.g. 0.5-1 m) are what noise spreads through at runtime. Each cell stores the loss of
    /// its three positive faces (+X, +Y, +Z: how much sound gets from this cell into the next one, measured on the geometry voxels between
    /// the two cell centres) and how full the cell is.</item>
    /// </list>
    /// Cells are grouped in bricks of 8x8x8; only bricks inside a <see cref="PlayableVolume"/> exist, and bricks whose faces are all open
    /// store nothing. Losses are quantised to <see cref="DbPerUnit"/>; 255 blocks sound completely.
    /// </summary>
    [CreateAssetMenu(fileName = "Hearing Grid", menuName = "Fixer33/Perception/Hearing Grid")]
    public sealed class HearingGridData : ScriptableObject
    {
        public const int BrickSize = 8;
        public const int BrickCells = BrickSize * BrickSize * BrickSize;

        /// <summary>Bytes per stored cell: face +X, face +Y, face +Z, fill.</summary>
        public const int CellStride = 4;

        public const int FillByte = 3;
        public const int BrickOutside = -1;
        public const int BrickAir = -2;
        public const byte Blocking = 255;
        public const byte MaxLoss = 254;

        /// <summary>
        /// Fill byte of a cell outside every <see cref="PlayableVolume"/> in a brick that is partly inside (its faces are all blocking).
        /// Real cells store a fill of at most 254. Outdoors is handled by the straight-line handover, not the grid.
        /// </summary>
        public const byte OutsideFill = 255;

        [Header("Bake settings")]
        [Tooltip("Sound cell edge in metres: what noise spreads through at runtime. Bigger = faster fills. Openings smaller than a cell are " +
                 "kept (as partly open faces), so 0.5-1 m is usually enough.")]
        [SerializeField, Min(0.1f)] private float _cellSize = 1f;

        [Tooltip("Geometry voxels per sound cell edge. Geometry voxel = cell size / this. Pick it so the thinnest wall, door or vent " +
                 "you care about is at least about one voxel: 5 at 1 m cells = 0.2 m voxels, 10 = 0.1 m.")]
        [SerializeField, Range(1, 16)] private int _geometrySubdivisions = 5;

        [Tooltip("Colliders on these layers are baked. Colliders without a PerceptionMaterial use the default suppression.")]
        [SerializeField] private LayerMask _bakeLayers = ~0;

        [SerializeField, Range(0f, 1f)] private float _defaultSuppression = 0.9f;

        [Tooltip("Loss per metre of material at suppression 0.5. Suppression s gives Reference * s / (1 - s): 0.9 = 9x, 0.97 = 32x.")]
        [SerializeField, Min(0.1f)] private float _referenceDbPerMetre = DefaultReferenceDbPerMetre;

        [Tooltip("Resolution of one stored loss step in dB. 254 steps are the most a face can hold (0.5 dB = up to 127 dB).")]
        [SerializeField, Range(0.1f, 2f)] private float _dbPerUnit = 0.5f;

        [Tooltip("Sample points per voxel edge for rotated and round colliders (how finely a voxel's fill is measured).")]
        [SerializeField, Range(1, 4)] private int _subSamples = 2;

        [Header("Baked (read only)")]
        [SerializeField] private Vector3 _origin;
        [SerializeField] private Vector3Int _brickDims;
        [SerializeField] private float _bakedCellSize;
        [SerializeField] private int _bakedSubdivisions;
        [SerializeField] private int[] _brickMap = System.Array.Empty<int>();
        [SerializeField] private byte[] _cells = System.Array.Empty<byte>();
        [SerializeField] private int[] _boundaryCells = System.Array.Empty<int>();
        [SerializeField] private byte[] _boundaryLoss = System.Array.Empty<byte>();
        [SerializeField] private float _bakeSeconds;
        [SerializeField] private int _closedFaces;
        [SerializeField] private int _bakeVersion;

        [Header("Baked settings (the values the stored data was baked with; the runtime re-measure uses these, never the live fields above)")]
        [SerializeField] private bool _hasBakedSettings;
        [SerializeField] private int _bakedBakeLayers;
        [SerializeField] private float _bakedDefaultSuppression;
        [SerializeField] private float _bakedReferenceDbPerMetre;
        [SerializeField] private float _bakedDbPerUnit;
        [SerializeField] private int _bakedSubSamples;

        private bool _warnedLegacy;

        public float CellSize { get => _cellSize; set => _cellSize = Mathf.Max(0.1f, value); }
        public int GeometrySubdivisions { get => _geometrySubdivisions; set => _geometrySubdivisions = Mathf.Clamp(value, 1, 16); }
        public float GeometryCellSize => _cellSize / _geometrySubdivisions;
        public LayerMask BakeLayers { get => _bakeLayers; set => _bakeLayers = value; }
        public float DefaultSuppression { get => _defaultSuppression; set => _defaultSuppression = Mathf.Clamp01(value); }
        public float ReferenceDbPerMetre { get => _referenceDbPerMetre; set => _referenceDbPerMetre = Mathf.Max(0.1f, value); }
        public float DbPerUnit { get => _dbPerUnit; set => _dbPerUnit = Mathf.Clamp(value, 0.1f, 2f); }
        public int SubSamples { get => _subSamples; set => _subSamples = Mathf.Clamp(value, 1, 4); }

        /// <summary>The settings that decide what a voxel measures (everything but cell size, subdivisions and origin, which have their own Baked values).</summary>
        public readonly struct BakeSettings
        {
            public readonly int Layers;
            public readonly float DefaultSuppression;
            public readonly float ReferenceDbPerMetre;
            public readonly float DbPerUnit;
            public readonly int SubSamples;

            public BakeSettings(int layers, float defaultSuppression, float referenceDbPerMetre, float dbPerUnit, int subSamples)
            {
                Layers = layers;
                DefaultSuppression = defaultSuppression;
                ReferenceDbPerMetre = referenceDbPerMetre;
                DbPerUnit = dbPerUnit;
                SubSamples = Mathf.Clamp(subSamples, 1, 4);
            }

            /// <summary>Loss per metre (dB) of a material with suppression <paramref name="suppression"/>; infinity at 1.</summary>
            public float DbPerMetre(float suppression) => HearingGridData.DbPerMetre(suppression, ReferenceDbPerMetre);
        }

        /// <summary>The live asset fields: what a bake started now would use.</summary>
        public BakeSettings LiveSettings => new(_bakeLayers.value, _defaultSuppression, _referenceDbPerMetre, _dbPerUnit, _subSamples);

        /// <summary>False for assets baked before the settings were recorded (they fall back to the live fields).</summary>
        public bool HasBakedSettings => _hasBakedSettings;

        /// <summary>
        /// The settings recorded at bake time: what the runtime re-measure (dynamic obstacles) and the editor view must use, so a settings
        /// change after the bake cannot make them disagree with the stored bytes. Assets baked before they were recorded use the live
        /// fields, with a one-time warning (rebake to fix).
        /// </summary>
        public BakeSettings BakedSettings
        {
            get
            {
                if (_hasBakedSettings)
                    return new BakeSettings(_bakedBakeLayers, _bakedDefaultSuppression, _bakedReferenceDbPerMetre, _bakedDbPerUnit, _bakedSubSamples);
                if (IsBaked && !_warnedLegacy)
                {
                    _warnedLegacy = true;
                    Debug.LogWarning($"[Perception] '{name}' was baked before its bake settings were recorded: runtime measurements use the live settings. Rebake it.", this);
                }

                return LiveSettings;
            }
        }

        public float BakedDbPerUnit => BakedSettings.DbPerUnit;

        /// <summary>World position of the minimum corner of cell (0, 0, 0).</summary>
        public Vector3 Origin => _origin;

        /// <summary>Sound cell size the stored data was baked with (the setting may have changed since).</summary>
        public float BakedCellSize => _bakedCellSize;

        public int BakedSubdivisions => _bakedSubdivisions;
        public float BakedGeometryCellSize => _bakedSubdivisions > 0 ? _bakedCellSize / _bakedSubdivisions : 0f;
        public Vector3Int BrickDims => _brickDims;
        public Vector3Int CellDims => _brickDims * BrickSize;
        public int[] BrickMap => _brickMap;
        public byte[] Cells => _cells;
        public bool IsBaked => _brickMap != null && _brickMap.Length > 0;
        public int StoredBricks => _cells == null ? 0 : _cells.Length / (BrickCells * CellStride);
        public int ClosedFaces => _closedFaces;
        public float BakeSeconds => _bakeSeconds;

        /// <summary>Changes on every bake (editor views rebuild when it does).</summary>
        public int BakeVersion => _bakeVersion;

        public long MemoryBytes => (_brickMap?.Length ?? 0) * 4L + (_cells?.Length ?? 0) + (_boundaryCells?.Length ?? 0) * 4L + (_boundaryLoss?.Length ?? 0);

        /// <summary>Loss per metre (dB) of a material with suppression <paramref name="suppression"/>; infinity at 1.</summary>
        public float DbPerMetre(float suppression) => DbPerMetre(suppression, _referenceDbPerMetre);

        /// <summary>Reference loss per metre at suppression 0.5 (the default of every grid asset).</summary>
        public const float DefaultReferenceDbPerMetre = 25f;

        /// <summary>
        /// The one formula of the bake: suppression <c>s</c> gives <c>reference * s / (1 - s)</c> dB per metre, infinity from 0.999 up
        /// (blocking). The material inspector uses it too, so what it shows is what the bake stores.
        /// </summary>
        public static float DbPerMetre(float suppression, float referenceDbPerMetre)
        {
            if (suppression >= 0.999f)
                return float.PositiveInfinity;
            suppression = Mathf.Clamp01(suppression);
            return referenceDbPerMetre * suppression / (1f - suppression);
        }

        /// <summary>
        /// Linear index of every cell inside a volume with a face to the outside (the hand-over points to the open air), grouped by brick.
        /// </summary>
        public int[] BoundaryCells => _boundaryCells;

        /// <summary>
        /// 6 bytes per <see cref="BoundaryCells"/> entry (-X, +X, -Y, +Y, -Z, +Z): loss of the face to the outside that way (the wall the
        /// sound crosses to leave or enter the volume), 255 = blocking or not an outside face.
        /// </summary>
        public byte[] BoundaryLoss => _boundaryLoss;

        internal void SetBoundary(int[] cells, byte[] loss)
        {
            _boundaryCells = cells;
            _boundaryLoss = loss;
        }

        internal void SetBaked(Vector3 origin, Vector3Int brickDims, int[] brickMap, byte[] cells, float bakeSeconds, int closedFaces)
        {
            _origin = origin;
            _brickDims = brickDims;
            _bakedCellSize = _cellSize;
            _bakedSubdivisions = _geometrySubdivisions;
            _hasBakedSettings = true;
            _bakedBakeLayers = _bakeLayers.value;
            _bakedDefaultSuppression = _defaultSuppression;
            _bakedReferenceDbPerMetre = _referenceDbPerMetre;
            _bakedDbPerUnit = _dbPerUnit;
            _bakedSubSamples = _subSamples;
            _brickMap = brickMap;
            _cells = cells;
            _bakeSeconds = bakeSeconds;
            _closedFaces = closedFaces;
            _bakeVersion++;
        }

        public void Clear()
        {
            SetBoundary(System.Array.Empty<int>(), System.Array.Empty<byte>());
            SetBaked(Vector3.zero, Vector3Int.zero, System.Array.Empty<int>(), System.Array.Empty<byte>(), 0f, 0);
            _bakedCellSize = 0f;
            _hasBakedSettings = false;
        }

        /// <summary>Brick slot of a cell: <see cref="BrickOutside"/> outside the grid or every volume, <see cref="BrickAir"/>, or the slot.</summary>
        public int BrickSlot(Vector3Int cell)
        {
            Vector3Int dims = CellDims;
            if (cell.x < 0 || cell.y < 0 || cell.z < 0 || cell.x >= dims.x || cell.y >= dims.y || cell.z >= dims.z)
                return BrickOutside;
            return _brickMap[(cell.x >> 3) + (cell.y >> 3) * _brickDims.x + (cell.z >> 3) * _brickDims.x * _brickDims.y];
        }

        /// <summary>Stored byte <paramref name="index"/> (0-2 = face +X/+Y/+Z, 3 = fill) of a cell. Outside = 255, air brick = 0.</summary>
        public byte ReadCell(Vector3Int cell, int index)
        {
            int slot = BrickSlot(cell);
            if (slot == BrickOutside)
                return Blocking;
            if (slot == BrickAir)
                return 0;
            int local = (cell.x & 7) + (cell.y & 7) * 8 + (cell.z & 7) * 64;
            return _cells[(slot * BrickCells + local) * CellStride + index];
        }

        /// <summary>True for cells outside every volume (whole outside bricks and the outside cells of partly covered bricks).</summary>
        public bool IsOutsideCell(Vector3Int cell)
        {
            int slot = BrickSlot(cell);
            return slot == BrickOutside || (slot >= 0 && ReadCell(cell, FillByte) == OutsideFill);
        }

        /// <summary>Loss byte of the face between a cell and its neighbour along <paramref name="axis"/> (+1 or -1 side).</summary>
        public byte FaceBetween(Vector3Int cell, int axis, int sign)
        {
            Vector3Int step = Vector3Int.zero;
            step[axis] = 1;
            Vector3Int lower = sign > 0 ? cell : cell - step;
            if (IsOutsideCell(lower) || IsOutsideCell(lower + step))
                return Blocking;
            return ReadCell(lower, axis);
        }

        public Vector3Int WorldToCell(Vector3 world)
        {
            Vector3 local = (world - _origin) / _bakedCellSize;
            return new Vector3Int(Mathf.FloorToInt(local.x), Mathf.FloorToInt(local.y), Mathf.FloorToInt(local.z));
        }

        public Vector3 CellCenter(Vector3Int cell) => _origin + ((Vector3)cell + Vector3.one * 0.5f) * _bakedCellSize;
        public Vector3 CellMin(Vector3Int cell) => _origin + (Vector3)cell * _bakedCellSize;
    }
}
