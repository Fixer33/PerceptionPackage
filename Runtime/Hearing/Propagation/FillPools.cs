using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>What a fill job works with while it runs; goes back to the pool as soon as the fill is collected.</summary>
    internal sealed class FillScratch
    {
        public NativeList<NoiseFillJob.HeapNode> Heap;
        public NativeArray<int> Stats;

        /// <summary>Ear cells and limits of the listeners the fill stops at; only the first <see cref="FillBuffers.TargetCount"/> are used.</summary>
        public NativeArray<int3> TargetCells;

        public NativeArray<float> TargetLimits;
        public int HeapCapacity;
    }

    /// <summary>
    /// One fill: the field and exits it produced (kept while it is read), the scratch it needed (returned when it is collected), what it
    /// was made for and what it found. Pooled by <see cref="FillPools"/>; managed object reused too: no native allocation after warm-up (one managed NoiseEvent per emit).
    /// </summary>
    internal sealed class FillBuffers
    {
        public NoiseField Field;
        public NativeList<NoiseExit> Exits;
        public FillScratch Scratch;
        public int TargetCount;
        public JobHandle Handle;

        // What it was filled for.
        public Vector3 Position;
        public int3 StartCell;
        public bool OutdoorSource;

        /// <summary>The loudest level the fill was sized for (level at 1 m, dB).</summary>
        public float SizedDb;

        /// <summary>The lowest effective threshold it was sized for, dB.</summary>
        public float ThresholdDb;

        /// <summary>Cap on the path length it was filled with, metres.</summary>
        public float MaxRadius;

        /// <summary>Attenuation it was filled to, dB (<c>SizedDb - ThresholdDb</c>; a listener field's budget).</summary>
        public float MaxAttenuation;

        // What it found (after <see cref="Collect"/>).
        public bool IsCollected;
        public int CellsSettled;
        public int SourceCellLinear = -1;
        public bool RanWithoutBurst;
        public int HeapPushes;
        public int3 ReachedMin = int.MaxValue;
        public int3 ReachedMax = int.MinValue;
        public double FillMilliseconds = -1;

        // Capacities when taken, to count growth as native allocations.
        internal int FieldCellsCapacity;
        internal int FieldUsedCapacity;
        internal int ExitsCapacity;

        public bool IsInFlight => Scratch != null && !IsCollected;

        public void Reset()
        {
            TargetCount = 0;
            Handle = default;
            IsCollected = false;
            CellsSettled = 0;
            SourceCellLinear = -1;
            RanWithoutBurst = false;
            HeapPushes = 0;
            ReachedMin = int.MaxValue;
            ReachedMax = int.MinValue;
            FillMilliseconds = -1;
            OutdoorSource = false;
        }
    }

    /// <summary>
    /// Pools of everything a fill needs (design 6.4), owned by the <see cref="HearingWorld"/> and disposed with its grid: fields (their
    /// brick table is sized by the grid), exit lists, heaps, stats arrays and target arrays. After warm-up a fill allocates no native
    /// memory. <see cref="NativeAllocations"/> counts every native container created and every growth of one while it was in use.
    /// A field goes back cleared (only the bricks it used are reset).
    /// </summary>
    internal sealed class FillPools : IDisposable
    {
        private readonly int _gridBricks;
        private readonly Stack<NoiseField> _fields = new();
        private readonly Stack<NativeList<NoiseExit>> _exits = new();
        private readonly Stack<FillScratch> _scratch = new();
        private readonly Stack<FillBuffers> _shells = new();
        private readonly List<FillBuffers> _held = new();
        private int _fieldsOut;

        /// <summary>
        /// While true (a batched sampling job reads the fields, design 6.10) <see cref="Return"/> only remembers the buffers: they go back,
        /// cleared, in <see cref="ReleaseHeld"/> once the batch is collected. Nothing a running job reads is cleared or handed out again.
        /// </summary>
        public bool HoldReturns { get; set; }

        /// <summary>Buffers returned while <see cref="HoldReturns"/> was on and not given back yet.</summary>
        public int HeldCount => _held.Count;

        /// <summary>Tests only: buffers given back so far, and the ones given back while a hold was on (held, then released).</summary>
        internal int ReturnsDone;

        public FillPools(int gridBricks) => _gridBricks = math.max(1, gridBricks);

        /// <summary>Native containers created since the pools were made, plus growths of pooled ones. Flat after warm-up.</summary>
        public int NativeAllocations { get; private set; }

        /// <summary>Goes up whenever a slot's current field changes (a first fill is in, a refill swapped): event views must be rebuilt.</summary>
        public int Swaps { get; internal set; }

        /// <summary>Fills (fields) in use now: in flight or being read.</summary>
        public int InUse => _fieldsOut;

        /// <summary>Fields sitting in the pool.</summary>
        public int Free => _fields.Count;

        /// <summary>Bricks a fresh field has room for before its cell list grows.</summary>
        public const int InitialBricks = 16;

        /// <summary>A fill taken from the pool with an empty field, an empty exit list and scratch for <paramref name="targetCount"/> listeners.</summary>
        public FillBuffers Take(int targetCount)
        {
            FillBuffers buffers = _shells.Count > 0 ? _shells.Pop() : new FillBuffers();
            buffers.Reset();

            if (_fields.Count > 0)
            {
                buffers.Field = _fields.Pop();
            }
            else
            {
                buffers.Field = new NoiseField(_gridBricks, InitialBricks, Allocator.Persistent);
                NativeAllocations++;
            }

            if (_exits.Count > 0)
            {
                buffers.Exits = _exits.Pop();
            }
            else
            {
                buffers.Exits = new NativeList<NoiseExit>(64, Allocator.Persistent);
                NativeAllocations++;
            }

            buffers.FieldCellsCapacity = buffers.Field.Cells.Capacity;
            buffers.FieldUsedCapacity = buffers.Field.UsedBricks.Capacity;
            buffers.ExitsCapacity = buffers.Exits.Capacity;
            buffers.Scratch = TakeScratch(targetCount);
            buffers.TargetCount = targetCount;
            _fieldsOut++;
            return buffers;
        }

        private FillScratch TakeScratch(int targetCount)
        {
            FillScratch scratch;
            if (_scratch.Count > 0)
            {
                scratch = _scratch.Pop();
            }
            else
            {
                scratch = new FillScratch
                {
                    Heap = new NativeList<NoiseFillJob.HeapNode>(1024, Allocator.Persistent),
                    Stats = new NativeArray<int>(10, Allocator.Persistent),
                };
                NativeAllocations += 2;
            }

            scratch.HeapCapacity = scratch.Heap.Capacity;
            if (!scratch.TargetCells.IsCreated || scratch.TargetCells.Length < targetCount)
            {
                if (scratch.TargetCells.IsCreated)
                {
                    scratch.TargetCells.Dispose();
                    scratch.TargetLimits.Dispose();
                }

                int capacity = math.max(8, math.ceilpow2(targetCount));
                scratch.TargetCells = new NativeArray<int3>(capacity, Allocator.Persistent);
                scratch.TargetLimits = new NativeArray<float>(capacity, Allocator.Persistent);
                NativeAllocations += 2;
            }

            return scratch;
        }

        /// <summary>
        /// Called when the job has finished (after its handle was completed): the scratch goes back, the field and exits stay with the
        /// buffers until <see cref="Return"/>.
        /// </summary>
        public void ReleaseScratch(FillBuffers buffers)
        {
            FillScratch scratch = buffers.Scratch;
            if (scratch == null)
                return;

            if (scratch.Heap.Capacity != scratch.HeapCapacity)
                NativeAllocations++;
            scratch.Heap.Clear();
            _scratch.Push(scratch);
            buffers.Scratch = null;
        }

        /// <summary>
        /// Gives a fill back. Waits for its job when it is still running (only shutdown paths and the "return after the job" rule call
        /// this; the world never returns a fill whose job is not done during normal ticks).
        /// </summary>
        public void Return(FillBuffers buffers)
        {
            if (buffers == null)
                return;

            if (HoldReturns)
            {
                _held.Add(buffers);
                return;
            }

            ReturnNow(buffers);
        }

        /// <summary>Gives back every buffer that was held (after the batch that read them is done).</summary>
        public void ReleaseHeld()
        {
            HoldReturns = false;
            if (_held.Count == 0)
                return;

            for (int i = 0; i < _held.Count; i++)
                ReturnNow(_held[i]);
            _held.Clear();
        }

        private void ReturnNow(FillBuffers buffers)
        {
            ReturnsDone++;
            buffers.Handle.Complete();
            buffers.Handle = default;
            ReleaseScratch(buffers);

            if (buffers.Field.Cells.Capacity != buffers.FieldCellsCapacity || buffers.Field.UsedBricks.Capacity != buffers.FieldUsedCapacity)
                NativeAllocations++;
            if (buffers.Exits.Capacity != buffers.ExitsCapacity)
                NativeAllocations++;

            buffers.Field.Clear(); // only the bricks it used
            _fields.Push(buffers.Field);
            buffers.Exits.Clear();
            _exits.Push(buffers.Exits);
            buffers.Field = default;
            buffers.Exits = default;
            _fieldsOut--;
            _shells.Push(buffers);
        }

        public void Dispose()
        {
            ReleaseHeld();
            while (_fields.Count > 0)
                _fields.Pop().Dispose();
            while (_exits.Count > 0)
            {
                NativeList<NoiseExit> exits = _exits.Pop();
                if (exits.IsCreated)
                    exits.Dispose();
            }

            while (_scratch.Count > 0)
            {
                FillScratch scratch = _scratch.Pop();
                if (scratch.Heap.IsCreated)
                    scratch.Heap.Dispose();
                if (scratch.Stats.IsCreated)
                    scratch.Stats.Dispose();
                if (scratch.TargetCells.IsCreated)
                    scratch.TargetCells.Dispose();
                if (scratch.TargetLimits.IsCreated)
                    scratch.TargetLimits.Dispose();
            }

            _shells.Clear();
            if (_fieldsOut != 0)
                Debug.LogWarning($"[Perception] {_fieldsOut} fill(s) were still in use when the pools were disposed (their memory is leaked).");
            _fieldsOut = 0;
        }
    }
}
