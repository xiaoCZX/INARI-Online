using System;

namespace InariOnline.Core.Input
{
    public sealed class GamepadRepeatState
    {
        public const int DefaultInitialDelayMs = 350;
        public const int DefaultRepeatIntervalMs = 120;
        public const float DefaultDeadZone = 0.5f;

        private long _lastMoveMs;
        private int _delayMs;

        public GamepadDirection? HeldDirection { get; private set; }
        public int InitialDelayMs { get; }
        public int RepeatIntervalMs { get; }
        public float DeadZone { get; }

        public GamepadRepeatState(int initialDelayMs = DefaultInitialDelayMs,
            int repeatIntervalMs = DefaultRepeatIntervalMs, float deadZone = DefaultDeadZone)
        {
            if (initialDelayMs < 0) throw new ArgumentOutOfRangeException(nameof(initialDelayMs));
            if (repeatIntervalMs < 0) throw new ArgumentOutOfRangeException(nameof(repeatIntervalMs));
            ValidateDeadZone(deadZone);
            InitialDelayMs = initialDelayMs;
            RepeatIntervalMs = repeatIntervalMs;
            DeadZone = deadZone;
        }

        /// <summary>Uses a radial dead zone and the dominant axis. Positive Y is up and ties favor vertical.</summary>
        public static GamepadDirection? MapStick(float x, float y, float deadZone = DefaultDeadZone)
        {
            ValidateDeadZone(deadZone);
            return GetStickDirection(x, y, deadZone);
        }

        /// <summary>Samples one frame. D-pad input takes priority and a held direction carries across input sources.</summary>
        public GamepadDirection? Update(long nowMs, GamepadDirection? digitalDirection = null,
            float stickX = 0f, float stickY = 0f)
        {
            if (nowMs < 0) throw new ArgumentOutOfRangeException(nameof(nowMs));
            if (digitalDirection.HasValue && (uint)digitalDirection.Value > (uint)GamepadDirection.Right)
                throw new ArgumentOutOfRangeException(nameof(digitalDirection));

            var direction = digitalDirection ?? GetStickDirection(stickX, stickY, DeadZone);
            if (!direction.HasValue)
            {
                Reset();
                return null;
            }
            if (HeldDirection != direction)
            {
                HeldDirection = direction;
                _lastMoveMs = nowMs;
                _delayMs = InitialDelayMs;
                return direction;
            }

            if (nowMs < _lastMoveMs) _lastMoveMs = nowMs;
            if (nowMs == _lastMoveMs || nowMs - _lastMoveMs < _delayMs) return null;

            // Schedule from this sample so a late frame emits a single move.
            _lastMoveMs = nowMs;
            _delayMs = RepeatIntervalMs;
            return direction;
        }

        public void Reset() => HeldDirection = null;

        private static GamepadDirection? GetStickDirection(float x, float y, float deadZone)
        {
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y) ||
                (double)x * x + (double)y * y <= (double)deadZone * deadZone)
                return null;

            if (Math.Abs(x) > Math.Abs(y)) return x > 0f ? GamepadDirection.Right : GamepadDirection.Left;
            return y > 0f ? GamepadDirection.Up : GamepadDirection.Down;
        }

        private static void ValidateDeadZone(float deadZone)
        {
            if (!(deadZone >= 0f && deadZone <= 1f)) throw new ArgumentOutOfRangeException(nameof(deadZone));
        }
    }
}
