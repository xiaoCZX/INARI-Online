using System;

namespace InariOnline.Core.Input
{
    public sealed class KeyRepeatState
    {
        private readonly int _initialDelayMs;
        private readonly int _repeatIntervalMs;
        private bool _armed;
        private long _lastTriggerMs;
        private int _delayMs;

        public KeyRepeatState(int initialDelayMs = 400, int repeatIntervalMs = 50)
        {
            if (initialDelayMs < 0) throw new ArgumentOutOfRangeException(nameof(initialDelayMs));
            if (repeatIntervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(repeatIntervalMs));
            _initialDelayMs = initialDelayMs;
            _repeatIntervalMs = repeatIntervalMs;
        }

        /// <summary>Samples one frame. A fresh press arms repetition and late frames emit one edit.</summary>
        public bool Update(long nowMs, bool pressed, bool held)
        {
            if (pressed)
            {
                _armed = held;
                _lastTriggerMs = nowMs;
                _delayMs = _initialDelayMs;
                return true;
            }
            if (!held) Reset();
            if (!_armed) return false;

            if (nowMs < _lastTriggerMs) _lastTriggerMs = nowMs;
            if (nowMs == _lastTriggerMs || nowMs - _lastTriggerMs < _delayMs) return false;

            _lastTriggerMs = nowMs;
            _delayMs = _repeatIntervalMs;
            return true;
        }

        public void Reset() => _armed = false;
    }
}
