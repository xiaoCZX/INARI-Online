using InariOnline.Core.Input;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GamepadDeviceFamilyTests
    {
        [Theory]
        [InlineData("DualShock4GamepadHID", GamepadDeviceFamily.PlayStation4)]
        [InlineData("dualshockgamepad", GamepadDeviceFamily.PlayStation4)]
        [InlineData("DualSenseGamepadHID", GamepadDeviceFamily.PlayStation5)]
        [InlineData("DualSenseGamepad", GamepadDeviceFamily.PlayStation5)]
        [InlineData("PlayStation", GamepadDeviceFamily.PlayStation4)]
        [InlineData("XInputControllerWindows", GamepadDeviceFamily.Xbox)]
        [InlineData("XboxOneGamepad", GamepadDeviceFamily.Xbox)]
        [InlineData("SwitchProControllerHID", GamepadDeviceFamily.Switch)]
        public void Detects_Layout_Or_Device_Type(string identifier, GamepadDeviceFamily expected)
        {
            Assert.Equal(expected, GamepadDeviceFamilyDetector.Detect(layout: identifier));
            Assert.Equal(expected, GamepadDeviceFamilyDetector.Detect(layout: "Gamepad", deviceType: identifier));
        }

        [Theory]
        [InlineData("Sony Interactive Entertainment", "  wireless controller  ", null, null, GamepadDeviceFamily.PlayStation4)]
        [InlineData("Sony", null, null, null, GamepadDeviceFamily.PlayStation4)]
        [InlineData(null, "Wireless Controller", null, null, GamepadDeviceFamily.PlayStation4)]
        [InlineData(null, null, "PS4 Controller", null, GamepadDeviceFamily.PlayStation4)]
        [InlineData(null, null, null, "DualShock 4 Wireless Gamepad", GamepadDeviceFamily.PlayStation4)]
        [InlineData("Sony", "DualSense Wireless Controller", null, null, GamepadDeviceFamily.PlayStation5)]
        [InlineData(null, "Wireless Controller", "DualSense Edge Wireless Controller", null, GamepadDeviceFamily.PlayStation5)]
        [InlineData(null, null, null, "PlayStation 5 Controller", GamepadDeviceFamily.PlayStation5)]
        [InlineData(null, "Xbox 360 Controller", null, null, GamepadDeviceFamily.Xbox)]
        [InlineData("Nintendo", "Pro Controller", null, null, GamepadDeviceFamily.Switch)]
        [InlineData(null, null, "Nintendo Switch Pro Controller", null, GamepadDeviceFamily.Switch)]
        [InlineData(null, null, null, "Joy-Con (L)", GamepadDeviceFamily.Switch)]
        [InlineData("Other Manufacturer", "Wireless Controller", null, null, GamepadDeviceFamily.Generic)]
        public void Uses_Device_Metadata_When_Layout_Is_Generic(string manufacturer, string product, string displayName, string name,
            GamepadDeviceFamily expected)
        {
            Assert.Equal(expected, GamepadDeviceFamilyDetector.Detect("Gamepad", manufacturer, product, displayName, name));
        }

        [Theory]
        [InlineData("XInputControllerWindows", null, "Steam")]
        [InlineData("XboxOneGamepad", null, "HID")]
        [InlineData("SteamVirtualGamepad", "XInputController", null)]
        [InlineData("Gamepad", null, "xinput")]
        public void Xbox_Wrappers_Take_Precedence_Over_PlayStation_Metadata(string layout, string deviceType, string interfaceName)
        {
            Assert.Equal(GamepadDeviceFamily.Xbox, GamepadDeviceFamilyDetector.Detect(layout, "Sony", "DualSense Edge Wireless Controller",
                "PlayStation 5", "DualSenseGamepad", deviceType, interfaceName));
        }

        [Fact]
        public void Identifies_DualSense_From_Product_With_A_Shared_DualShock_Type()
        {
            Assert.Equal(GamepadDeviceFamily.PlayStation5, GamepadDeviceFamilyDetector.Detect("DualShockGamepad",
                product: "DualSense Edge Wireless Controller", deviceType: "DualShockGamepad"));
        }

        [Fact]
        public void Identifies_Model_From_Layout_When_Products_Share_A_Name()
        {
            Assert.Equal(GamepadDeviceFamily.PlayStation5, GamepadDeviceFamilyDetector.Detect("DualSenseGamepadHID",
                manufacturer: "Sony", product: "Wireless Controller"));
        }

        [Theory]
        [InlineData(null, null, null)]
        [InlineData("  ", "  ", "  ")]
        [InlineData("Gamepad", "???", "USB Controller")]
        [InlineData("CustomHID", "Wireless Controller Adapter", "Generic Pad")]
        public void Missing_Or_Unrecognized_Metadata_Uses_Generic_Family(string layout, string product, string displayName)
        {
            Assert.Equal(GamepadDeviceFamily.Generic, GamepadDeviceFamilyDetector.Detect(layout, product: product, displayName: displayName));
        }
    }
}
