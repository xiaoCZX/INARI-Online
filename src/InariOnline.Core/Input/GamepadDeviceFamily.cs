using System;

namespace InariOnline.Core.Input
{
    public enum GamepadDeviceFamily
    {
        Generic, Xbox, PlayStation4, PlayStation5, Switch
    }

    public static class GamepadDeviceFamilyDetector
    {
        public static GamepadDeviceFamily Detect(string layout = null, string manufacturer = null, string product = null,
            string displayName = null, string name = null, string deviceType = null, string interfaceName = null)
        {
            // The exposed layout determines the prompts for Steam Input and other Xbox emulation.
            if (Matches(IsXbox, layout, deviceType, interfaceName)) return GamepadDeviceFamily.Xbox;
            if (Matches(IsSwitch, layout, deviceType)) return GamepadDeviceFamily.Switch;
            if (Matches(IsPlayStation5, layout, deviceType)) return GamepadDeviceFamily.PlayStation5;
            if (Matches(IsPlayStation4, layout, deviceType)) return GamepadDeviceFamily.PlayStation4;

            if (Matches(IsXbox, product, displayName, name)) return GamepadDeviceFamily.Xbox;
            if (Matches(IsSwitch, product, displayName, name) ||
                (Contains(manufacturer, "Nintendo") && Matches(IsProController, product, displayName, name)))
                return GamepadDeviceFamily.Switch;
            if (Matches(IsPlayStation5, product, displayName, name)) return GamepadDeviceFamily.PlayStation5;
            // The shared DualShockGamepad type and legacy metadata may not identify a PS model.
            if (Matches(IsPlayStation4, product, displayName, name) ||
                Matches(IsPlayStation, layout, deviceType, product, displayName, name) ||
                Matches(IsSony, layout, deviceType, manufacturer, product, displayName, name) ||
                (string.IsNullOrWhiteSpace(manufacturer) && Matches(IsWirelessController, layout, product, displayName, name)))
                return GamepadDeviceFamily.PlayStation4;

            return GamepadDeviceFamily.Generic;
        }

        private static bool Matches(Predicate<string> predicate, params string[] values)
        {
            foreach (string value in values)
                if (predicate(value)) return true;
            return false;
        }

        private static bool Contains(string value, string marker) =>
            value?.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool IsXbox(string value) => Contains(value, "XInput") || Contains(value, "Xbox");

        private static bool IsSwitch(string value) => Contains(value, "SwitchPro") || Contains(value, "Switch Pro") ||
            Contains(value, "Nintendo Switch") || Contains(value, "Joy-Con") || Contains(value, "JoyCon");

        private static bool IsPlayStation4(string value) => Contains(value, "DualShock4") || Contains(value, "DualShock 4") ||
            Contains(value, "PlayStation4") || Contains(value, "PlayStation 4") || Contains(value, "PS4");

        private static bool IsPlayStation5(string value) => Contains(value, "DualSense") || Contains(value, "PlayStation5") ||
            Contains(value, "PlayStation 5") || Contains(value, "PlayStation(R)5") || Contains(value, "PlayStation®5") || Contains(value, "PS5");

        private static bool IsPlayStation(string value) => Contains(value, "DualShock") || Contains(value, "PlayStation");

        private static bool IsSony(string value) => Contains(value, "Sony");

        private static bool IsWirelessController(string value) =>
            string.Equals(value?.Trim(), "Wireless Controller", StringComparison.OrdinalIgnoreCase);

        private static bool IsProController(string value) =>
            string.Equals(value?.Trim(), "Pro Controller", StringComparison.OrdinalIgnoreCase);
    }
}
