using Unity.Mathematics;

namespace Fixer33.Perception.Hearing
{
    /// <summary>World setting for listener fields (design 6.8).</summary>
    public enum ListenerFieldsMode
    {
        /// <summary>No listener fields: every noise has its own fill.</summary>
        Off,

        /// <summary>On while at most <see cref="HearingWorld.ListenerFieldMaxListeners"/> listeners can hear (not deaf).</summary>
        Auto,

        /// <summary>Every listener that can hear keeps a field.</summary>
        On,
    }

    /// <summary>Per listener override of <see cref="ListenerFieldsMode"/>.</summary>
    public enum ListenerFieldOverride
    {
        /// <summary>Follows the world's mode.</summary>
        Auto,

        /// <summary>Keeps a field even above the world's listener limit (not when the world is Off).</summary>
        Always,

        /// <summary>Never keeps a field.</summary>
        Never,
    }

    /// <summary>
    /// One listener's field (design 6.8): an untargeted fill from its ear, double-buffered like an event's field. Sound paths are symmetric,
    /// so the level of any noise at the ear is the listener field's value at the noise's source cell. Refilled when the ear changes cell, a
    /// stamp touches the bricks it reached, or the world's budget or radius change; at most one fill in flight, the old field is used until
    /// the new one is collected. Owned by <see cref="HearingWorld"/>; main thread only.
    /// </summary>
    internal sealed class ListenerField
    {
        public readonly NoiseListener Listener;
        public readonly FieldSlot Slot;

        /// <summary>Ear cell of the latest fill (pending, else current).</summary>
        public int3 EarCell;

        /// <summary>A fill was started at least once.</summary>
        public bool Started;

        /// <summary>A stamp touched it (or its pending fill): refill once nothing is in flight.</summary>
        public bool NeedsRefill;

        /// <summary>The world's listener-field settings version the latest fill was made with.</summary>
        public int SettingsVersion;

        /// <summary>
        /// World-unique id of the current field (a new one at every swap): perceived-position caches are keyed by it, so a refilled
        /// listener field is walked again. 0 until the first fill is in.
        /// </summary>
        public int FieldId;

        /// <summary>The world's last listener pass that found this field's listener registered (retiring uses it; no list search).</summary>
        public int Seen;

        public ListenerField(NoiseListener listener, FillPools pools)
        {
            Listener = listener;
            Slot = new FieldSlot(pools);
        }

        public bool IsReady => Slot.IsReady;

        /// <summary>Budget the current field was filled to, dB of attenuation.</summary>
        public float BudgetDb => Slot.Current != null ? Slot.Current.MaxAttenuation : 0f;

        /// <summary>Path cap the current field was filled with, metres.</summary>
        public float Radius => Slot.Current != null ? Slot.Current.MaxRadius : 0f;

        /// <summary>
        /// True when this field holds every cell from which a noise that needs <paramref name="neededDb"/> of attenuation budget (source dB -
        /// effective threshold) and reaches at most <paramref name="reach"/> metres (min of its cap and its straight-line reach) can be heard.
        /// </summary>
        public bool Covers(float neededDb, float reach) =>
            IsReady && neededDb <= BudgetDb + CoverTolerance && reach <= Radius + CoverTolerance;

        public const float CoverTolerance = 1e-3f;

        /// <summary>How far (cells, Chebyshev) the listener's ear may be from the cell the current field was filled at before the field is no longer used.</summary>
        public const int StaleCells = 1;

        /// <summary>The cell the current field was filled from (its ear then); default while none is ready.</summary>
        public int3 ReadyEarCell => Slot.Current != null ? Slot.Current.StartCell : default;

        /// <summary>
        /// True when the current field may be read for an ear in <paramref name="earCell"/>: it is ready and was filled within
        /// <see cref="StaleCells"/> cell of it (a refill may be pending, that is the point). Farther away it answers for the wrong place:
        /// covered pulses wait for the refill and new noises fill on their own. Every path that reads a listener field asks this.
        /// </summary>
        public bool UsableAt(int3 earCell) =>
            Slot.Current != null && math.all(math.abs(Slot.Current.StartCell - earCell) <= StaleCells);
    }
}
