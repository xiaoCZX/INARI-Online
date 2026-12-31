namespace InariOnline.Core.Input
{
    public static class GamepadButtonLabels
    {
        public static string GetLabel(GamepadDeviceFamily family, GamepadButton button) => family switch
        {
            GamepadDeviceFamily.PlayStation4 or GamepadDeviceFamily.PlayStation5 => PlayStationLabel(family, button),
            GamepadDeviceFamily.Switch => SwitchLabel(button),
            _ => StandardLabel(button)
        };

        private static string PlayStationLabel(GamepadDeviceFamily family, GamepadButton button) => button switch
        {
            GamepadButton.South => "×",
            GamepadButton.East => "○",
            GamepadButton.West => "□",
            GamepadButton.North => "△",
            GamepadButton.LeftShoulder => "L1",
            GamepadButton.RightShoulder => "R1",
            GamepadButton.LeftTrigger => "L2",
            GamepadButton.RightTrigger => "R2",
            GamepadButton.LeftStickClick => "L3",
            GamepadButton.RightStickClick => "R3",
            GamepadButton.Start => "Options",
            GamepadButton.Select => family == GamepadDeviceFamily.PlayStation5 ? "Create" : "Share",
            _ => StandardLabel(button)
        };

        private static string SwitchLabel(GamepadButton button) => button switch
        {
            GamepadButton.South => "B",
            GamepadButton.East => "A",
            GamepadButton.West => "Y",
            GamepadButton.North => "X",
            GamepadButton.LeftShoulder => "L",
            GamepadButton.RightShoulder => "R",
            GamepadButton.LeftTrigger => "ZL",
            GamepadButton.RightTrigger => "ZR",
            GamepadButton.Start => "Plus",
            GamepadButton.Select => "Minus",
            _ => StandardLabel(button)
        };

        private static string StandardLabel(GamepadButton button) => button switch
        {
            GamepadButton.South => "A",
            GamepadButton.East => "B",
            GamepadButton.West => "X",
            GamepadButton.North => "Y",
            GamepadButton.LeftShoulder => "LB",
            GamepadButton.RightShoulder => "RB",
            GamepadButton.LeftTrigger => "LT",
            GamepadButton.RightTrigger => "RT",
            GamepadButton.LeftStickClick => "LS",
            GamepadButton.RightStickClick => "RS",
            GamepadButton.Start => "Menu",
            GamepadButton.Select => "View",
            GamepadButton.DpadUp => "↑",
            GamepadButton.DpadDown => "↓",
            GamepadButton.DpadLeft => "←",
            GamepadButton.DpadRight => "→",
            _ => "?"
        };
    }
}
