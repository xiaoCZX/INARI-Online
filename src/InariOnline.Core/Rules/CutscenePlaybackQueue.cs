using System;
using System.Collections.Generic;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Rules
{
    public enum CutsceneHudPhase : byte
    {
        None = 0,
        Waiting = 1,
        Ready = 2
    }

    public enum CutsceneHudNotice : byte
    {
        None = 0,
        TimedOut = 1,
        Playing = 2
    }

    public readonly struct CutsceneHudSnapshot
    {
        public readonly bool HasActiveGate;
        public readonly CutsceneHudPhase Phase;
        public readonly int TriggeredCount;
        public readonly int ExpectedCount;
        public readonly float RemainingSeconds;
        public readonly string Key;
        public readonly CutsceneHudNotice Notice;

        public bool HasNotice => Notice != CutsceneHudNotice.None;

        internal CutsceneHudSnapshot(string key, CutsceneHudPhase phase, int triggeredCount,
            int expectedCount, float remainingSeconds, CutsceneHudNotice notice)
        {
            HasActiveGate = key != null;
            Phase = phase;
            TriggeredCount = triggeredCount;
            ExpectedCount = expectedCount;
            RemainingSeconds = remainingSeconds;
            Key = key;
            Notice = notice;
        }
    }

    /// <summary>语言无关的共同剧情 HUD 状态。多个门控选择最早截止的门控显示。</summary>
    public sealed class CutsceneHudStateModel
    {
        private sealed class Entry
        {
            public string Key;
            public uint SyncId;
            public int Triggered;
            public int Expected;
            public float Deadline;
            public CutsceneHudPhase Phase;
        }

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private CutsceneHudNotice _notice;
        private string _noticeKey;
        private float _noticeUntil;

        public void Upsert(string key, uint syncId, int triggered, int expected, float deadline, CutsceneHudPhase phase)
        {
            if (string.IsNullOrEmpty(key) || phase == CutsceneHudPhase.None) return;
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new Entry { Key = key };
                _entries[key] = entry;
            }
            else if (syncId == 0 || (entry.SyncId != 0 && entry.SyncId != syncId && !Sequence.IsNewer(syncId, entry.SyncId))) return;
            entry.SyncId = syncId;
            entry.Expected = Math.Max(0, expected);
            entry.Triggered = Math.Max(0, Math.Min(entry.Expected, triggered));
            entry.Deadline = deadline;
            entry.Phase = phase;
        }

        public bool TryGetDeadline(string key, float now, out float deadline, out bool ready)
        {
            deadline = 0f;
            ready = false;
            if (string.IsNullOrEmpty(key)) return false;
            if (!_entries.TryGetValue(key, out var entry) || entry.SyncId == 0 || now >= entry.Deadline) return false;
            deadline = entry.Deadline;
            ready = entry.Phase == CutsceneHudPhase.Ready;
            return true;
        }

        public bool Remove(string key, uint syncId = 0)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (!_entries.TryGetValue(key, out var entry) || (syncId != 0 && entry.SyncId != 0 &&
                entry.SyncId != syncId && !Sequence.IsNewer(syncId, entry.SyncId))) return false;
            return _entries.Remove(key);
        }

        public void ShowNotice(string key, CutsceneHudNotice notice, float now)
        {
            _noticeKey = key;
            _notice = notice;
            _noticeUntil = now + 3f;
        }

        public void RemoveScene(string scene)
        {
            foreach (string key in new List<string>(_entries.Keys))
                if (ProtocolValidation.IsCutsceneInScene(key, scene)) _entries.Remove(key);
            if (ProtocolValidation.IsCutsceneInScene(_noticeKey, scene)) _noticeKey = null;
        }

        public void Expire(float now)
        {
            List<string> expired = null;
            foreach (var entry in _entries.Values)
                if (now >= entry.Deadline) (expired ??= new List<string>()).Add(entry.Key);
            if (expired != null)
                foreach (string key in expired) _entries.Remove(key);
        }

        public void Clear()
        {
            _entries.Clear();
            _noticeKey = null;
            _notice = CutsceneHudNotice.None;
            _noticeUntil = 0f;
        }

        public CutsceneHudSnapshot Snapshot(float now, string scene = null)
        {
            Entry selected = null;
            foreach (var entry in _entries.Values)
            {
                if (now >= entry.Deadline || (scene != null && !ProtocolValidation.IsCutsceneInScene(entry.Key, scene))) continue;
                if (selected == null || entry.Deadline < selected.Deadline ||
                    (entry.Deadline == selected.Deadline && string.CompareOrdinal(entry.Key, selected.Key) < 0)) selected = entry;
            }

            var notice = _noticeKey != null && now < _noticeUntil && (scene == null || ProtocolValidation.IsCutsceneInScene(_noticeKey, scene))
                ? _notice : CutsceneHudNotice.None;
            if (selected == null)
                return new CutsceneHudSnapshot(null, CutsceneHudPhase.None, 0, 0, 0f, notice);

            return new CutsceneHudSnapshot(selected.Key, selected.Phase, selected.Triggered, selected.Expected,
                selected.Deadline - now, notice);
        }
    }

    public sealed class CutscenePlaybackQueue<T> where T : class
    {
        public const float TriggerTimeout = 15f;
        public const float PlaybackTimeout = 20f;
        public const int MaxPending = 32;

        private sealed class Pending
        {
            public T LocalTrigger;
            public bool Authorized;
            public bool AllTriggered;
            public bool Reported;
            public bool Attempted;
            public float Deadline;
            public float NextAttempt;
        }

        private readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(StringComparer.Ordinal);
        public int Count => _pending.Count;
        public bool HasLocalTrigger(string key) => key != null && _pending.TryGetValue(key, out var pending) && pending.LocalTrigger != null;

        public bool Hold(string key, T target, float now)
        {
            var pending = GetOrAdd(key, now + TriggerTimeout);
            if (pending == null) return false;
            pending.LocalTrigger = target;
            return true;
        }

        public bool Authorize(string key, float now)
        {
            var pending = GetOrAdd(key, now + PlaybackTimeout);
            if (pending == null) return false;
            if (pending.Authorized) return true;
            pending.Authorized = true;
            pending.Deadline = now + PlaybackTimeout;
            pending.NextAttempt = now;
            return true;
        }

        public void UpdateTriggerDeadline(string key, float deadline, bool allTriggered)
        {
            if (!_pending.TryGetValue(key, out var pending) || pending.Authorized) return;
            pending.Deadline = deadline;
            pending.AllTriggered = allTriggered;
        }

        private Pending GetOrAdd(string key, float deadline)
        {
            if (string.IsNullOrEmpty(key)) return null;
            if (_pending.TryGetValue(key, out var pending)) return pending;
            if (_pending.Count == MaxPending) return null;
            pending = new Pending { Deadline = deadline };
            _pending.Add(key, pending);
            return pending;
        }

        public void ForgetLocalTriggers(Predicate<T> sceneUnloaded)
        {
            if (_pending.Count == 0) return;
            foreach (var key in new List<string>(_pending.Keys))
            {
                var pending = _pending[key];
                if (pending.LocalTrigger == null || !sceneUnloaded(pending.LocalTrigger)) continue;
                pending.LocalTrigger = null;
                if (!pending.Authorized) _pending.Remove(key);
            }
        }

        public void Release(string key, Action<string, T> release)
        {
            if (!_pending.TryGetValue(key, out var pending)) return;
            _pending.Remove(key);
            release(key, pending.LocalTrigger);
        }

        public void Reset(Action<string, T> release)
        {
            if (_pending.Count == 0) return;
            foreach (var key in new List<string>(_pending.Keys)) Release(key, release);
        }

        public void Clear() => _pending.Clear();

        public void Tick(float now, bool enabled, Func<string, bool> report,
            Func<string, T, bool, bool> play, Action<string, T> release, Action<string> triggerTimedOut = null)
        {
            if (_pending.Count == 0) return;
            foreach (var key in new List<string>(_pending.Keys))
            {
                if (!_pending.TryGetValue(key, out var pending)) continue;
                if (!enabled || now >= pending.Deadline)
                {
                    if (enabled && !pending.Authorized && !pending.AllTriggered) triggerTimedOut?.Invoke(key);
                    Release(key, release);
                    continue;
                }
                if (now < pending.NextAttempt) continue;
                if (pending.Authorized)
                {
                    pending.NextAttempt = now + 0.25f;
                    bool retry = pending.Attempted;
                    pending.Attempted = true;
                    if (play(key, pending.LocalTrigger, retry)) _pending.Remove(key);
                }
                else if (pending.LocalTrigger != null && !pending.Reported && !pending.AllTriggered)
                {
                    // Control is reliable and ordered. Resending an accepted trigger can reopen a gate after release.
                    pending.Reported = report(key);
                    if (!pending.Authorized) pending.NextAttempt = now + 1f;
                }
            }
        }
    }

    public sealed class CutsceneBarrier
    {
        private readonly HashSet<byte> _expected;
        private readonly HashSet<byte> _triggered = new HashSet<byte>();
        private readonly HashSet<byte> _confirmed = new HashSet<byte>();
        public float Deadline { get; }
        public IEnumerable<byte> Players => _expected;
        public int ExpectedCount => _expected.Count;
        public int TriggeredCount => _triggered.Count;
        public float Remaining(float now) => Math.Max(0f, Deadline - now);

        public CutsceneBarrier(IEnumerable<byte> guests, float deadline)
        {
            _expected = new HashSet<byte>(guests) { 0 };
            Deadline = deadline;
        }

        public bool Trigger(byte player) => _expected.Contains(player) && _triggered.Add(player);
        public bool Expects(byte player) => _expected.Contains(player);
        public bool Confirm(byte player) => _triggered.Contains(player) && _confirmed.Add(player);
        public bool HasConfirmed(byte player) => _confirmed.Contains(player);
        public bool IsReady(float now) => now < Deadline && _expected.IsSubsetOf(_triggered);
        public bool IsComplete => _expected.IsSubsetOf(_confirmed);

        public bool Remove(byte player)
        {
            if (player == 0 || !_expected.Remove(player)) return false;
            _triggered.Remove(player);
            _confirmed.Remove(player);
            return true;
        }
    }
}
