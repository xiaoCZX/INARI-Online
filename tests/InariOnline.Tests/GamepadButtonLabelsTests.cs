using InariOnline.Core.Input;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GamepadButtonLabelsTests
    {
        [Theory]
        [InlineData(GamepadButton.South, "×", "×", "A", "B")]
        [InlineData(GamepadButton.East, "○", "○", "B", "A")]
        [InlineData(GamepadButton.West, "□", "□", "X", "Y")]
        [InlineData(GamepadButton.North, "△", "△", "Y", "X")]
        [InlineData(GamepadButton.LeftShoulder, "L1", "L1", "LB", "L")]
        [InlineData(GamepadButton.RightShoulder, "R1", "R1", "RB", "R")]
        [InlineData(GamepadButton.LeftTrigger, "L2", "L2", "LT", "ZL")]
        [InlineData(GamepadButton.RightTrigger, "R2", "R2", "RT", "ZR")]
        [InlineData(GamepadButton.LeftStickClick, "L3", "L3", "LS", "LS")]
        [InlineData(GamepadButton.RightStickClick, "R3", "R3", "RS", "RS")]
        [InlineData(GamepadButton.Start, "Options", "Options", "Menu", "Plus")]
        [InlineData(GamepadButton.Select, "Share", "Create", "View", "Minus")]
        [InlineData(GamepadButton.DpadUp, "↑", "↑", "↑", "↑")]
        [InlineData(GamepadButton.DpadDown, "↓", "↓", "↓", "↓")]
        [InlineData(GamepadButton.DpadLeft, "←", "←", "←", "←")]
        [InlineData(GamepadButton.DpadRight, "→", "→", "→", "→")]
        public void Displays_Physical_Button_Labels(GamepadButton button, string ps4, string ps5, string xbox, string switchLabel)
        {
            Assert.Equal(ps4, GamepadButtonLabels.GetLabel(GamepadDeviceFamily.PlayStation4, button));
            Assert.Equal(ps5, GamepadButtonLabels.GetLabel(GamepadDeviceFamily.PlayStation5, button));
            Assert.Equal(xbox, GamepadButtonLabels.GetLabel(GamepadDeviceFamily.Xbox, button));
            Assert.Equal(xbox, GamepadButtonLabels.GetLabel(GamepadDeviceFamily.Generic, button));
            Assert.Equal(switchLabel, GamepadButtonLabels.GetLabel(GamepadDeviceFamily.Switch, button));
        }

        [Fact]
        public void Unrecognized_Family_And_Button_Use_Safe_Labels()
        {
            Assert.Equal("Menu", GamepadButtonLabels.GetLabel((GamepadDeviceFamily)(-1), GamepadButton.Start));
            Assert.Equal("?", GamepadButtonLabels.GetLabel(GamepadDeviceFamily.PlayStation5, (GamepadButton)(-1)));
        }
    }
}
