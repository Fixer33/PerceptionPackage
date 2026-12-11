namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// A double-buffered field (design 6.4): <see cref="Current"/> is the finished fill the sampler reads, <see cref="Pending"/> the one
    /// being filled. When the pending job is done (<see cref="TryCollect"/>, never waits) it becomes the current one and the old one goes
    /// back to the pool; until then readers keep the old field. At most one fill is pending. A noise event owns one slot; the listener
    /// fields of phase 4 reuse the same type.
    /// </summary>
    /// <remarks>
    /// Thread rule: only the main thread calls the methods; the pending buffers belong to the worker until the handle is complete.
    /// Starting a fill goes through <see cref="HearingWorld.StartFill"/> and <see cref="SetPending"/>.
    /// </remarks>
    internal sealed class FieldSlot
    {
        private readonly FillPools _pools;

        public FieldSlot(FillPools pools) => _pools = pools;

        /// <summary>The finished fill readers use; null until the first fill is in.</summary>
        public FillBuffers Current { get; private set; }

        /// <summary>The fill in flight (or finished and not collected yet); null when none.</summary>
        public FillBuffers Pending { get; private set; }

        /// <summary>0 until the first fill is in, then +1 for every swap. Caches of anything derived from the field are keyed by it.</summary>
        public int Version { get; private set; }

        public bool IsReady => Current != null;
        public bool HasPending => Pending != null;

        /// <summary>Fills started on this slot (first fill and refills).</summary>
        public int FillsStarted { get; private set; }

        /// <summary>Hands a started fill to the slot. Only one may be pending: callers check <see cref="HasPending"/> first.</summary>
        public void SetPending(FillBuffers buffers)
        {
            if (Pending != null)
                throw new System.InvalidOperationException("A fill is already pending on this slot.");
            Pending = buffers;
            FillsStarted++;
        }

        /// <summary>Swaps the pending fill in when its job is done. Never blocks. Returns true when the current field changed.</summary>
        public bool TryCollect()
        {
            if (Pending == null || !Pending.Handle.IsCompleted)
                return false;
            Swap();
            return true;
        }

        /// <summary>Waits for the pending fill and swaps it in. Blocks: tests, tools and shutdown only. Returns true when something swapped.</summary>
        public bool Complete()
        {
            if (Pending == null)
                return false;
            Swap();
            return true;
        }

        private void Swap()
        {
            FillBuffers done = Pending;
            Pending = null;
            done.Handle.Complete();
            Read(done);
            _pools.ReleaseScratch(done);

            FillBuffers old = Current;
            Current = done;
            Version++;
            _pools.Swaps++;
            if (old != null)
                _pools.Return(old);
        }

        /// <summary>Reads what the finished job wrote into its stats.</summary>
        private static void Read(FillBuffers b)
        {
            var stats = b.Scratch.Stats;
            b.CellsSettled = stats[0];
            b.SourceCellLinear = stats[1];
            b.RanWithoutBurst = stats[2] != 0;
            b.HeapPushes = stats[3];
            b.ReachedMin = new Unity.Mathematics.int3(stats[4], stats[5], stats[6]);
            b.ReachedMax = new Unity.Mathematics.int3(stats[7], stats[8], stats[9]);
            b.IsCollected = true;
        }

        /// <summary>
        /// Gives everything back (waits for a running job first). The slot is empty afterwards; readers must have let go of
        /// <see cref="Current"/>.
        /// </summary>
        public void Release()
        {
            FillBuffers pending = Pending;
            Pending = null;
            _pools.Return(pending);
            FillBuffers current = Current;
            Current = null;
            if (current != null)
            {
                _pools.Return(current);
                _pools.Swaps++;
            }
        }
    }
}
