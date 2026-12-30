using System;
using System.Collections.Generic;

namespace InariOnline.Core.Rules
{
    public sealed class CutscenePlaybackQueue<T> where T : class
    {
        public const float TriggerTimeout = 15f;
        public const float PlaybackTimeout = 20f;
        private const int MaxPending = 32;

        private sealed class Pending
        {
            public T LocalTrigger;
            public bool Authorized;
            public bool Attempted;
            public float Deadline;
            public float NextAttempt;
        }

        private readonly Dictionary<string, Pending> _pending = new Dictionary<string, Pending>(StringComparer.Ordinal);
        public int Count => _pending.Count;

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
            pending.NextAttempt = now;
            return true;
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

        public void Tick(float now, bool enabled, Func<string, bool> report,
            Func<string, T, bool, bool> play, Action<string, T> release)
        {
            if (_pending.Count == 0) return;
            foreach (var key in new List<string>(_pending.Keys))
            {
                if (!_pending.TryGetValue(key, out var pending)) continue;
                if (!enabled || now >= pending.Deadline)
                {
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
                else if (pending.LocalTrigger != null)
                {
                    pending.NextAttempt = now + (report(key) ? 2f : 1f);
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

        public CutsceneBarrier(IEnumerable<byte> guests, float deadline)
        {
            _expected = new HashSet<byte>(guests) { 0 };
            Deadline = deadline;
        }

        public void Trigger(byte player) { if (_expected.Contains(player)) _triggered.Add(player); }
        public void Confirm(byte player) { if (_expected.Contains(player)) _confirmed.Add(player); }
        public bool HasConfirmed(byte player) => _confirmed.Contains(player);
        public bool IsReady(float now) => now < Deadline && _expected.IsSubsetOf(_triggered);
        public bool IsComplete => _expected.IsSubsetOf(_confirmed);

        public void Remove(byte player)
        {
            _expected.Remove(player);
            _triggered.Remove(player);
            _confirmed.Remove(player);
        }
    }
}
