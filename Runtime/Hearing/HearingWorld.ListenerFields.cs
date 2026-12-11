using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Fixer33.Perception.Hearing
{
    /// <summary>
    /// Listener fields (design 6.8): with few listeners each keeps one fill from its own ear, and a noise near it becomes one cell lookup.
    /// A pulse every listener in reach has covered needs no fill of its own and is heard the same frame.
    /// </summary>
    public sealed partial class HearingWorld
    {
        [Header("Listener fields (few listeners, many noises)")]
        [Tooltip("Off: every noise fills on its own. Auto: on while at most 'Max Listeners' listeners can hear (not deaf). On: always.")]
        [SerializeField] private ListenerFieldsMode _listenerFields = ListenerFieldsMode.Auto;

        [Tooltip("Auto mode: listener fields are used while at most this many listeners can hear (not deaf).")]
        [SerializeField, Min(0)] private int _listenerFieldMaxListeners = 8;

        [Tooltip("Attenuation a listener field is filled to, dB. A noise louder than the listener's threshold plus this fills on its own.")]
        [SerializeField, Min(0f)] private float _listenerFieldBudgetDb = 70f;

        [Tooltip("Path length a listener field is filled to, m. A noise that can reach farther fills on its own.")]
        [SerializeField, Min(1f)] private float _listenerFieldRadius = 40f;

        private FillPools _listenerPools;
        private readonly Dictionary<NoiseListener, ListenerField> _fieldsByListener = new();
        private readonly List<ListenerField> _listenerFieldList = new();
        private readonly List<ListenerField> _retiringFields = new();
        private readonly List<NoiseListener> _unwantedScratch = new();
        private int _listenerFieldSettings;
        private ListenerFieldsMode _seenMode = (ListenerFieldsMode)(-1);
        private int _seenMaxListeners = -1;
        private float _seenBudgetDb = -1f;
        private float _seenRadius = -1f;
        private int _wantedPass;
        private int _wantedListenersVersion = -1;
        private int _wantedSettings = -1;
        private int _nextListenerFieldId;

        /// <summary>Tests and tools: fills started for noise events (first fills and refills); a fully covered pulse starts none.</summary>
        internal int EmitterFillsStarted;

        /// <summary>Tests and tools: listener field fills started.</summary>
        internal int ListenerFillsStarted;

        public ListenerFieldsMode ListenerFields
        {
            get => _listenerFields;
            set
            {
                _listenerFields = value;
                SyncListenerFieldSettings();
            }
        }

        public int ListenerFieldMaxListeners
        {
            get => _listenerFieldMaxListeners;
            set
            {
                _listenerFieldMaxListeners = Mathf.Max(0, value);
                SyncListenerFieldSettings();
            }
        }

        public float ListenerFieldBudgetDb
        {
            get => _listenerFieldBudgetDb;
            set
            {
                _listenerFieldBudgetDb = Mathf.Max(0f, value);
                SyncListenerFieldSettings();
            }
        }

        public float ListenerFieldRadius
        {
            get => _listenerFieldRadius;
            set
            {
                _listenerFieldRadius = Mathf.Max(1f, value);
                SyncListenerFieldSettings();
            }
        }

        /// <summary>True when the listener has a listener field that is filled (ready to be looked up).</summary>
        public bool HasListenerField(NoiseListener listener) =>
            listener != null && _fieldsByListener.TryGetValue(listener, out ListenerField field) && field.IsReady;

        /// <summary>Tests and tools: the listener's field, null when it has none.</summary>
        internal ListenerField ListenerFieldOf(NoiseListener listener) =>
            listener != null && _fieldsByListener.TryGetValue(listener, out ListenerField field) ? field : null;

        /// <summary>Tests and tools: listener fields kept now (ready or filling).</summary>
        internal int ListenerFieldCount => _listenerFieldList.Count;

        /// <summary>Tests: goes up whenever a listener-field setting really changed (setters and OnValidate).</summary>
        internal int ListenerFieldSettingsVersion => _listenerFieldSettings;

        /// <summary>Tests and tools: fields in use by listener fields (current and in flight).</summary>
        internal int ListenerPooledFieldsInUse => _listenerPools?.InUse ?? 0;

        /// <summary>The inspector writes the fields directly: the settings version goes up only when one of the four listener-field settings really changed.</summary>
        private void OnValidate() => SyncListenerFieldSettings();

        private void SyncListenerFieldSettings()
        {
            if (_seenMode == _listenerFields && _seenMaxListeners == _listenerFieldMaxListeners && _seenBudgetDb == _listenerFieldBudgetDb
                && _seenRadius == _listenerFieldRadius)
                return;

            _seenMode = _listenerFields;
            _seenMaxListeners = _listenerFieldMaxListeners;
            _seenBudgetDb = _listenerFieldBudgetDb;
            _seenRadius = _listenerFieldRadius;
            _listenerFieldSettings++;
        }

        /// <summary>
        /// Keeps listener fields current (Tick and Emit call it; never waits): collects finished fills, gives fields to the listeners that
        /// should have one and drops the others, and refills a field whose ear changed cell, that a stamp touched or whose settings changed.
        /// In <see cref="FillMode.Immediate"/> a fill runs and is swapped in right here.
        /// </summary>
        private void UpdateListenerFields()
        {
            if (!IsReady || _listenerPools == null)
                return;

            for (int i = _retiringFields.Count - 1; i >= 0; i--)
            {
                ListenerField retiring = _retiringFields[i];
                if (retiring.Slot.HasPending && !retiring.Slot.Pending.Handle.IsCompleted)
                    continue;
                retiring.Slot.Release();
                _retiringFields.RemoveAt(i);
            }

            if (_wantedListenersVersion != NoiseListener.ListenersVersion || _wantedSettings != _listenerFieldSettings)
                UpdateWantedListenerFields();

            for (int i = 0; i < _listenerFieldList.Count; i++)
            {
                ListenerField field = _listenerFieldList[i];
                CollectListenerField(field);
                if (field.Slot.HasPending)
                    continue; // at most one fill in flight; the old field is used meanwhile

                Vector3 ear = field.Listener.EarPosition;
                int3 cell = _view.WorldToCell(ear);
                if (field.Started && !field.NeedsRefill && field.SettingsVersion == _listenerFieldSettings && math.all(cell == field.EarCell))
                    continue;
                if (_draining)
                    continue; // queued: the refill starts once the pool has grown (the old field is used meanwhile)

                // Lower budget or radius: the old field still holds the pulses it covered, the new one will not.
                if (field.IsReady && (_listenerFieldBudgetDb < field.BudgetDb - ListenerField.CoverTolerance
                                      || _listenerFieldRadius < field.Radius - ListenerField.CoverTolerance))
                    CollectLostCoverage(field, true, false, _listenerFieldBudgetDb, _listenerFieldRadius);
                StartListenerFill(field, ear, cell);
            }

            FlushLostCoverage();
        }

        // ---- pulses whose covering field goes away --------------------------------------------------------------------------------------
        private readonly List<(NoiseEvent noise, NoiseListener listener, float neededDb)> _lostPairs = new();

        /// <summary>
        /// A listener's field is retired (<paramref name="retired"/>) or will cover less (<paramref name="newBudget"/> / <paramref name="newRadius"/>):
        /// every live pulse without a fill of its own that the field covered, and that the listener can still hear, is remembered; the next
        /// <see cref="FlushLostCoverage"/> gives it an emitter fill that stops at the listeners that lost it.
        /// </summary>
        private void CollectLostCoverage(ListenerField field, bool registered, bool retired, float newBudget, float newRadius)
        {
            NoiseListener listener = field.Listener;
            if (listener == null || !registered || !field.IsReady)
                return;

            float now = Now;
            Vector3 ear = listener.EarPosition;
            for (int i = 0; i < _events.Count; i++)
            {
                NoiseEvent noise = _events[i];
                if (noise.IsContinuous || !noise.Fieldless || !noise.LookupOk || now > noise.EndTime)
                    continue;
                if (!listener.CanHear(noise.FactionId, noise.CategoryId))
                    continue;

                float needed = noise.SourceDb - listener.EffectiveThresholdDb;
                if (needed <= 0f)
                    continue;
                float reach = Mathf.Min(noise.MaxPathLength, Mathf.Pow(10f, needed / 20f));
                if ((ear - noise.FieldPosition).sqrMagnitude > reach * reach || !field.Covers(needed, reach))
                    continue; // it could not hear it, or the field did not cover it
                if (!retired && needed <= newBudget + ListenerField.CoverTolerance && reach <= newRadius + ListenerField.CoverTolerance)
                    continue; // still covered after the change

                _lostPairs.Add((noise, listener, needed));
            }
        }

        /// <summary>
        /// Gives every pulse that lost its covering listener field(s) an emitter fill through <see cref="ScheduleFill"/> (so it holds back
        /// while the pool grows too), stopping at the listeners that lost it; heard from the next frame.
        /// </summary>
        private void FlushLostCoverage()
        {
            if (_lostPairs.Count == 0)
                return;

            for (int i = 0; i < _lostPairs.Count; i++)
            {
                NoiseEvent noise = _lostPairs[i].noise;
                if (!noise.Fieldless)
                    continue; // already given its fill in this flush

                _targetScratch.Clear();
                float threshold = float.MaxValue;
                bool anyOutdoors = false;
                for (int j = i; j < _lostPairs.Count; j++)
                {
                    if (_lostPairs[j].noise != noise)
                        continue;
                    NoiseListener listener = _lostPairs[j].listener;
                    int3 cell = _view.WorldToCell(listener.EarPosition);
                    if (_outside.IsOutside(cell))
                        anyOutdoors = true; // hears the exits: needs the whole fill
                    else
                        _targetScratch.Add((cell, _lostPairs[j].neededDb));
                    threshold = Mathf.Min(threshold, listener.EffectiveThresholdDb);
                }

                noise.Fieldless = false;
                noise.FieldThresholdDb = threshold;
                float sizing = noise.SourceDb;
                ScheduleFill(noise, new FillRequest
                {
                    Position = noise.FieldPosition,
                    SizingDb = sizing,
                    ThresholdDb = threshold,
                    MaxAttenuation = Mathf.Max(0f, sizing - threshold),
                    MaxRadius = noise.MaxPathLength,
                    UseTargets = _stopAtListeners && !anyOutdoors && _targetScratch.Count > 0,
                    LossScale = noise.MaterialLossScale,
                    DownwardOnly = noise.DownwardOnly,
                });
            }

            _lostPairs.Clear();
            _targetScratch.Clear();
        }

        /// <summary>Swaps a finished listener fill in (never waits); a swapped field gets a new id for the perceived-position caches.</summary>
        private void CollectListenerField(ListenerField field)
        {
            if (field.Slot.TryCollect())
                field.FieldId = ++_nextListenerFieldId;
        }

        private void StartListenerFill(ListenerField field, Vector3 ear, int3 cell)
        {
            FillBuffers buffers = StartFill(new FillRequest
            {
                Position = ear,
                SizingDb = _listenerFieldBudgetDb,
                ThresholdDb = 0f,
                MaxAttenuation = _listenerFieldBudgetDb,
                MaxRadius = _listenerFieldRadius,
                UseTargets = false,
                LossScale = 1f, // shared by every noise: a noise with its own loss scale never reads it (NoiseEvent.UsesListenerFields)
            }, _listenerPools);
            field.Slot.SetPending(buffers);
            field.EarCell = cell;
            field.Started = true;
            field.NeedsRefill = false;
            field.SettingsVersion = _listenerFieldSettings;
            ListenerFillsStarted++;
            if (_fillMode == FillMode.Immediate)
                CollectListenerField(field);
        }

        /// <summary>Which listeners keep a field: not deaf, not Never; Always, or the world On, or Auto with few enough listeners.</summary>
        private void UpdateWantedListenerFields()
        {
            _wantedListenersVersion = NoiseListener.ListenersVersion;
            _wantedSettings = _listenerFieldSettings;
            IReadOnlyList<NoiseListener> listeners = NoiseListener.All;

            // One pass over the listeners counts the ones that can hear and marks those that are registered (a field whose listener
            // was not marked is retired), a second creates fields: O(listeners) however many fields exist.
            int pass = ++_wantedPass;
            int hearing = 0;
            for (int i = 0; i < listeners.Count; i++)
            {
                NoiseListener listener = listeners[i];
                if (listener == null)
                    continue;
                if (!listener.IsDeaf)
                    hearing++;
                if (_fieldsByListener.TryGetValue(listener, out ListenerField existing))
                    existing.Seen = pass;
            }

            bool autoOn = _listenerFields == ListenerFieldsMode.On
                          || (_listenerFields == ListenerFieldsMode.Auto && hearing <= _listenerFieldMaxListeners);

            for (int i = 0; i < listeners.Count; i++)
            {
                NoiseListener listener = listeners[i];
                if (listener == null || !WantsField(listener, autoOn) || _fieldsByListener.ContainsKey(listener))
                    continue;
                var field = new ListenerField(listener, _listenerPools);
                field.Seen = pass;
                _fieldsByListener.Add(listener, field);
                _listenerFieldList.Add(field);
            }

            _unwantedScratch.Clear();
            foreach (KeyValuePair<NoiseListener, ListenerField> pair in _fieldsByListener)
            {
                NoiseListener listener = pair.Key;
                if (listener == null || pair.Value.Seen != pass || !WantsField(listener, autoOn))
                    _unwantedScratch.Add(listener);
            }

            foreach (NoiseListener listener in _unwantedScratch)
                RetireListenerField(listener, _wantedPass);
            _unwantedScratch.Clear();
            FlushLostCoverage();
        }

        private bool WantsField(NoiseListener listener, bool autoOn)
        {
            if (_listenerFields == ListenerFieldsMode.Off || listener.IsDeaf)
                return false;
            return listener.ListenerField switch
            {
                ListenerFieldOverride.Never => false,
                ListenerFieldOverride.Always => true,
                _ => autoOn,
            };
        }

        /// <summary>
        /// Drops a listener's field; its buffers go back once a fill still running is done (never waits). The pulses it covered that have no
        /// fill of its own get one (<see cref="FlushLostCoverage"/>), unless the listener is gone or cannot hear.
        /// </summary>
        private void RetireListenerField(NoiseListener listener, int pass)
        {
            if (!_fieldsByListener.TryGetValue(listener, out ListenerField field))
                return;
            CollectLostCoverage(field, field.Seen == pass, true, 0f, 0f);
            _fieldsByListener.Remove(listener);
            _listenerFieldList.Remove(field);
            if (field.Slot.HasPending && !field.Slot.Pending.Handle.IsCompleted)
                _retiringFields.Add(field);
            else
                field.Slot.Release();
        }

        /// <summary>
        /// The field that answers for an ear in <paramref name="earCell"/>, or null. One rule for every path: a ready field is used (also
        /// while its refill is pending) only if it was filled within <see cref="ListenerField.StaleCells"/> cell of that ear
        /// (<see cref="ListenerField.UsableAt"/>); a staler one is not used, so covered pulses wait for the refill and new noises fill on
        /// their own. With a listener: its own field (collected first). Without: a usable field of any listener, the exact cell first.
        /// </summary>
        private ListenerField FindListenerField(NoiseListener listener, int3 earCell)
        {
            if (listener != null)
            {
                if (!_fieldsByListener.TryGetValue(listener, out ListenerField own))
                    return null;
                CollectListenerField(own);
                return own.UsableAt(earCell) ? own : null;
            }

            ListenerField near = null;
            for (int i = 0; i < _listenerFieldList.Count; i++)
            {
                ListenerField field = _listenerFieldList[i];
                CollectListenerField(field);
                if (!field.UsableAt(earCell))
                    continue;
                if (math.all(field.ReadyEarCell == earCell))
                    return field;
                near ??= field;
            }

            return near;
        }

        /// <summary>True when the listener's field is usable for its ear cell and holds every cell a noise needing this budget and reach can be heard from.</summary>
        private bool IsCovered(NoiseListener listener, int3 earCell, float neededDb, float reach) =>
            _fieldsByListener.TryGetValue(listener, out ListenerField field) && field.UsableAt(earCell) && field.Covers(neededDb, reach);

        /// <summary>Phase 3 hook: listener fields whose reached bricks (or whose fill in flight) touch a stamped box refill in the next update.</summary>
        private void MarkListenerFieldsTouching(int3 brickMin, int3 brickMax)
        {
            for (int i = 0; i < _listenerFieldList.Count; i++)
            {
                ListenerField field = _listenerFieldList[i];
                FillBuffers current = field.Slot.Current;
                bool touches = field.Slot.HasPending
                               || (current != null && math.all(current.ReachedMin <= brickMax) && math.all(current.ReachedMax >= brickMin));
                if (touches)
                    field.NeedsRefill = true;
            }
        }

        /// <summary>False while any listener fill (kept or retiring) is still running. Never waits.</summary>
        private bool ListenerFillsIdle()
        {
            foreach (ListenerField field in _listenerFieldList)
            {
                if (field.Slot.HasPending && !field.Slot.Pending.Handle.IsCompleted)
                    return false;
            }

            foreach (ListenerField field in _retiringFields)
            {
                if (field.Slot.HasPending && !field.Slot.Pending.Handle.IsCompleted)
                    return false;
            }

            return true;
        }

        /// <summary>Waits for every listener fill in flight (blocks: only where waiting is allowed).</summary>
        private void CompleteListenerFillJobs()
        {
            foreach (ListenerField field in _listenerFieldList)
            {
                if (field.Slot.HasPending)
                    field.Slot.Pending.Handle.Complete();
            }

            foreach (ListenerField field in _retiringFields)
            {
                if (field.Slot.HasPending)
                    field.Slot.Pending.Handle.Complete();
            }
        }

        /// <summary>Waits for every listener fill in flight and swaps it in. Blocks: tests, tools, loading screens.</summary>
        public void CompleteListenerFields()
        {
            UpdateListenerFields();
            foreach (ListenerField field in _listenerFieldList)
            {
                if (field.Slot.Complete())
                    field.FieldId = ++_nextListenerFieldId;
            }
        }

        /// <summary>Gives every listener field back (waits for running jobs). Before the grid and the pools are disposed.</summary>
        private void ReleaseListenerFields()
        {
            foreach (ListenerField field in _listenerFieldList)
                field.Slot.Release();
            foreach (ListenerField field in _retiringFields)
                field.Slot.Release();
            _listenerFieldList.Clear();
            _retiringFields.Clear();
            _fieldsByListener.Clear();
            _wantedListenersVersion = -1;
            _listenerPools?.Dispose();
            _listenerPools = null;
        }

        /// <summary>
        /// The cell an emitter fill from <paramref name="cell"/> starts at (the same rule as the fill job: the cell itself, or the emptiest
        /// cell next to it when the source sits inside a floor or a wall). A listener field is looked up there. Reads the grid: only when no
        /// stamp is writing it.
        /// </summary>
        private bool FindStartCell(int3 cell, out int3 start)
        {
            start = cell;
            if (_view.IsOutside(cell))
                return false;
            if (_view.Fill(cell) < 128)
                return true;

            int best = int.MaxValue;
            for (int i = 0; i < 27; i++)
            {
                int z = i / 9;
                int rest = i - z * 9;
                int y = rest / 3;
                int3 candidate = cell + new int3(rest - y * 3 - 1, y - 1, z - 1);
                if (_view.IsOutside(candidate))
                    continue;
                int fill = _view.Fill(candidate);
                if (fill < best)
                {
                    best = fill;
                    start = candidate;
                }
            }

            return best != int.MaxValue;
        }
    }
}
