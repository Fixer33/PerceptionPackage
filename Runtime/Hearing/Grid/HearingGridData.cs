using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// The baked sound grid of a location, plus its bake settings. Cells are grouped in bricks of 8x8x8; only bricks inside a
    /// <see cref="PlayableVolume"/> exist, and bricks of pure air store nothing. Each cell holds the loss (dB) sound takes when it
    /// enters the cell, quantised to <see cref="DbPerUnit"/>; 255 blocks sound completely.
    /// </summary>
    [CreateAssetMenu(fileName = "Hearing Grid", menuName = "Fixer33/Perception/Hearing Grid")]
    public sealed class HearingGridData : ScriptableObject
    {
        public const int BrickSize = 8;
        public const int BrickCells = BrickSize * BrickSize * BrickSize;
        public const int BrickOutside = -1;
        public const int BrickAir = -2;
        public const byte Blocking = 255;
        public const byte MaxLoss = 254;

        [Header("Bake settings")]
        [Tooltip("Cell edge in metres. Smaller = more detail, more memory and slower fills.")]
        [SerializeField, Min(0.1f)] private float _cellSize = 0.5f;

        [Tooltip("Colliders on these layers are baked. Colliders without a PerceptionMaterial use the default suppression.")]
        [SerializeField] private LayerMask _bakeLayers = ~0;

        [SerializeField, Range(0f, 1f)] private float _defaultSuppression = 0.9f;

        [Tooltip("Loss per metre of material at suppression 0.5. Suppression s gives Reference * s / (1 - s): 0.9 = 9x, 0.97 = 32x.")]
        [SerializeField, Min(0.1f)] private float _referenceDbPerMetre = 25f;

        [Tooltip("Resolution of one stored loss step in dB.")]
        [SerializeField, Range(0.1f, 2f)] private float _dbPerUnit = 0.5f;

        [Tooltip("Sub-boxes per cell edge when measuring how much of a cell a non-box collider fills.")]
        [SerializeField, Range(1, 8)] private int _subSamples = 4;

        [Header("Baked (read only)")]
        [SerializeField] private Vector3 _origin;
        [SerializeField] private Vector3Int _brickDims;
        [SerializeField] private int[] _brickMap = System.Array.Empty<int>();
        [SerializeField] private byte[] _cells = System.Array.Empty<byte>();
        [SerializeField] private float _bakeSeconds;
        [SerializeField] private int _solidCells;

        public float CellSize { get => _cellSize; set => _cellSize = Mathf.Max(0.1f, value); }
        public LayerMask BakeLayers { get => _bakeLayers; set => _bakeLayers = value; }
        public float DefaultSuppression { get => _defaultSuppression; set => _defaultSuppression = Mathf.Clamp01(value); }
        public float ReferenceDbPerMetre { get => _referenceDbPerMetre; set => _referenceDbPerMetre = Mathf.Max(0.1f, value); }
        public float DbPerUnit { get => _dbPerUnit; set => _dbPerUnit = Mathf.Clamp(value, 0.1f, 2f); }
        public int SubSamples { get => _subSamples; set => _subSamples = Mathf.Clamp(value, 1, 8); }

        /// <summary>World position of the minimum corner of cell (0, 0, 0).</summary>
        public Vector3 Origin => _origin;
        public Vector3Int BrickDims => _brickDims;
        public Vector3Int CellDims => _brickDims * BrickSize;
        public int[] BrickMap => _brickMap;
        public byte[] Cells => _cells;
        public bool IsBaked => _brickMap != null && _brickMap.Length > 0;
        public int StoredBricks => _cells == null ? 0 : _cells.Length / BrickCells;
        public int SolidCells => _solidCells;
        public float BakeSeconds => _bakeSeconds;
        public long MemoryBytes => (_brickMap?.Length ?? 0) * 4L + (_cells?.Length ?? 0);

        /// <summary>Loss per metre (dB) of a material with suppression <paramref name="suppression"/>; infinity at 1.</summary>
        public float DbPerMetre(float suppression)
        {
            if (suppression >= 0.999f)
                return float.PositiveInfinity;
            suppression = Mathf.Clamp01(suppression);
            return _referenceDbPerMetre * suppression / (1f - suppression);
        }

        internal void SetBaked(Vector3 origin, Vector3Int brickDims, int[] brickMap, byte[] cells, float bakeSeconds, int solidCells)
        {
            _origin = origin;
            _brickDims = brickDims;
            _brickMap = brickMap;
            _cells = cells;
            _bakeSeconds = bakeSeconds;
            _solidCells = solidCells;
        }

        public void Clear() => SetBaked(Vector3.zero, Vector3Int.zero, System.Array.Empty<int>(), System.Array.Empty<byte>(), 0f, 0);

        /// <summary>Stored loss byte of a cell (managed copy). 255 outside the grid, 0 in air bricks.</summary>
        public byte ReadCell(Vector3Int cell)
        {
            Vector3Int dims = CellDims;
            if (cell.x < 0 || cell.y < 0 || cell.z < 0 || cell.x >= dims.x || cell.y >= dims.y || cell.z >= dims.z)
                return Blocking;

            int brick = (cell.x >> 3) + (cell.y >> 3) * _brickDims.x + (cell.z >> 3) * _brickDims.x * _brickDims.y;
            int slot = _brickMap[brick];
            if (slot == BrickOutside)
                return Blocking;
            if (slot == BrickAir)
                return 0;
            return _cells[slot * BrickCells + (cell.x & 7) + (cell.y & 7) * 8 + (cell.z & 7) * 64];
        }

        public Vector3Int WorldToCell(Vector3 world)
        {
            Vector3 local = (world - _origin) / _cellSize;
            return new Vector3Int(Mathf.FloorToInt(local.x), Mathf.FloorToInt(local.y), Mathf.FloorToInt(local.z));
        }

        public Vector3 CellCenter(Vector3Int cell) => _origin + ((Vector3)cell + Vector3.one * 0.5f) * _cellSize;
    }
}
