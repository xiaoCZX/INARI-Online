namespace InariOnline.Mod
{
    internal sealed class GamepadGestureState
    {
        private bool _wasDown;
        private long? _pressedAt;
        private bool _fired;

        public bool IsArmed => _pressedAt.HasValue;
        public bool IsHeld { get; private set; }

        public bool Sample(bool down, bool available, int holdMs, long nowMs, bool fireOnRelease = false)
        {
            if (down && !_wasDown && available) _pressedAt = nowMs;
            if (!available) _pressedAt = null;

            bool qualified = _pressedAt.HasValue && nowMs - _pressedAt.Value >= holdMs;
            IsHeld = down && qualified;
            bool pressed = !_fired && qualified && (fireOnRelease ? !down : down || _wasDown);
            _fired |= pressed;
            _wasDown = down;

            if (!down)
            {
                _pressedAt = null;
                _fired = false;
            }
            return pressed;
        }

        public void Reset(bool down)
        {
            _wasDown = down;
            _pressedAt = null;
            _fired = false;
            IsHeld = false;
        }
    }
}
