using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// One released noise: where, how loud, who made it, and its own field (native, owned by <see cref="HearingWorld"/>).
    /// </summary>
    public sealed class NoiseEvent
    {
        private static int _nextId = 1;

        public int Id { get; }
        public Vector3 Position { get; }
        public float SourceDb { get; }
        public float Salience { get; }
        public float StartTime { get; }
        public float EndTime { get; }

        /// <summary>The component that released it (usually a <see cref="NoiseEmitter"/>). May be null.</summary>
        public Object Emitter { get; }

        /// <summary>Who is to blame, when that is not the emitter (a player slamming a door). May be null = unknown.</summary>
        public Object Instigator { get; }

        /// <summary>Cells the fill settled (0 until complete).</summary>
        public int CellsSettled { get; internal set; }

        /// <summary>Wall-clock fill time in ms when the fill ran synchronously; -1 when it ran as a scheduled job.</summary>
        public double FillMilliseconds { get; internal set; } = -1;

        /// <summary>
        /// True once the fill has finished and been collected. A scheduled fill is never waited for: it is collected in the first
        /// <see cref="HearingWorld"/> update or sample after its job is done, so a noise is heard from the next frame on.
        /// </summary>
        public bool IsComplete { get; private set; }

        /// <summary>True when the fill ran as managed code (Burst off or not compiled yet): much slower.</summary>
        public bool RanWithoutBurst { get; private set; }

        /// <summary>Heap pushes of the fill (a cell is pushed again each time a cheaper path to it is found).</summary>
        public int HeapPushes { get; private set; }

        /// <summary>The source is outside every volume: outdoor listeners hear it in a straight line.</summary>
        public bool OutdoorSource { get; internal set; }

        /// <summary>Profile cap on the path length, metres.</summary>
        public float MaxPathLength { get; internal set; }

        /// <summary>Bricks the fill reached (inclusive, brick coordinates); empty when nothing was reached.</summary>
        internal int3 ReachedMin = int.MaxValue;
        internal int3 ReachedMax = int.MinValue;

        internal NoiseField Field;
        internal NativeList<NoiseExit> Exits;
        internal JobHandle Handle;
        internal NativeList<NoiseFillJob.HeapNode> Heap;
        internal NativeArray<int> Stats;
        internal NativeArray<int3> Targets;
        internal NativeArray<float> TargetLimits;
        internal int3 StartCell;
        internal int SourceCellLinear = -1;

        internal NoiseEvent(Vector3 position, float sourceDb, float salience, float startTime, float duration, Object emitter, Object instigator)
        {
            Id = _nextId++;
            Position = position;
            SourceDb = sourceDb;
            Salience = salience;
            StartTime = startTime;
            EndTime = startTime + duration;
            Emitter = emitter;
            Instigator = instigator;
        }

        /// <summary>Collects the fill if its job is done; never blocks. Returns <see cref="IsComplete"/>.</summary>
        internal bool TryComplete()
        {
            if (!IsComplete && Handle.IsCompleted)
                Complete();
            return IsComplete;
        }

        /// <summary>Waits for the fill (blocks the calling thread). Only for tests, tools and shutdown.</summary>
        internal void Complete()
        {
            if (IsComplete)
                return;

            Handle.Complete();
            CellsSettled = Stats[0];
            SourceCellLinear = Stats[1];
            RanWithoutBurst = Stats[2] != 0;
            HeapPushes = Stats[3];
            ReachedMin = new int3(Stats[4], Stats[5], Stats[6]);
            ReachedMax = new int3(Stats[7], Stats[8], Stats[9]);
            if (Heap.IsCreated)
                Heap.Dispose();
            if (Targets.IsCreated)
                Targets.Dispose();
            if (TargetLimits.IsCreated)
                TargetLimits.Dispose();
            IsComplete = true;
        }

        internal void Dispose()
        {
            Handle.Complete();
            Field.Dispose();
            if (Exits.IsCreated)
                Exits.Dispose();
            if (Heap.IsCreated)
                Heap.Dispose();
            if (Stats.IsCreated)
                Stats.Dispose();
            if (Targets.IsCreated)
                Targets.Dispose();
            if (TargetLimits.IsCreated)
                TargetLimits.Dispose();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _nextId = 1;
    }
}
