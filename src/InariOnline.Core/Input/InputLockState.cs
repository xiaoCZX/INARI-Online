namespace InariOnline.Core.Input
{
    /// <summary>Tracks the game's input permission while the mod holds a controller locked.</summary>
    public sealed class InputLockState
    {
        public bool IsHeld { get; private set; }
        public bool NativeInputable { get; private set; }

        public void Hold(bool nativeInputable)
        {
            if (IsHeld) return;
            NativeInputable = nativeInputable;
            IsHeld = true;
        }

        public void SetNativeInputable(bool nativeInputable) => NativeInputable = nativeInputable;

        public bool Release()
        {
            if (!IsHeld) return false;
            IsHeld = false;
            return NativeInputable;
        }
    }
}
