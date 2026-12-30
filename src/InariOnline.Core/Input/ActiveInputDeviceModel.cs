using System;

namespace InariOnline.Core.Input
{
    public enum InputDeviceKind { Unknown, KeyboardMouse, Gamepad }

    public enum InputActivity { KeyboardOrMouseActivity, GamepadActivity }

    public sealed class ActiveInputDeviceModel
    {
        private InputDeviceKind _lastActivityDevice;

        public InputDeviceKind NativeDevice { get; private set; }
        public InputDeviceKind CurrentDevice => NativeDevice == InputDeviceKind.Unknown ? _lastActivityDevice : NativeDevice;
        public bool IsGamepadActive => CurrentDevice == InputDeviceKind.Gamepad;

        /// <summary>Records fallback activity and returns whether the effective device changed.</summary>
        public bool RecordActivity(InputActivity activity)
        {
            var previous = CurrentDevice;
            _lastActivityDevice = activity switch
            {
                InputActivity.KeyboardOrMouseActivity => InputDeviceKind.KeyboardMouse,
                InputActivity.GamepadActivity => InputDeviceKind.Gamepad,
                _ => throw new ArgumentOutOfRangeException(nameof(activity))
            };
            return CurrentDevice != previous;
        }

        /// <summary>A known native device takes priority. Unknown restores activity-based selection.</summary>
        public bool SetNativeDevice(InputDeviceKind device)
        {
            if (!Enum.IsDefined(typeof(InputDeviceKind), device)) throw new ArgumentOutOfRangeException(nameof(device));
            var previous = CurrentDevice;
            NativeDevice = device;
            return CurrentDevice != previous;
        }
    }
}
