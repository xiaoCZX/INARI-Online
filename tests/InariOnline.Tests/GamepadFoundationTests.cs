using System;
using System.Linq;
using System.Text.Json;
using InariOnline.Core.Input;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GamepadFoundationTests
    {
        [Fact]
        public void Default_Bindings_Allow_Reuse_Across_Contexts()
        {
            var bindings = new GamepadBindings();
            var configured = Enum.GetValues<GamepadAction>().Select(action => GamepadBinding.Format(bindings.GetBinding(action)));

            Assert.Equal(new[]
            {
                "Select", "Start+Select", "South", "East", "LeftShoulder", "RightShoulder",
                "North", "North", "West", "LeftShoulder", "DpadDown"
            }, configured);
            Assert.Empty(bindings.FindConflicts());
        }

        [Theory]
        [InlineData(" south ", "South", 0)]
        [InlineData("leftSHOULDER", "LeftShoulder", 0)]
        [InlineData("dpadup", "DpadUp", 0)]
        [InlineData(" start + SELECT ", "Start+Select", 0)]
        [InlineData("select+start", "Start+Select", 0)]
        [InlineData("select @ 650", "Select@650", 650)]
        [InlineData("select+start@750", "Start+Select@750", 750)]
        public void Binding_Text_Round_Trips(string text, string formatted, int holdMs)
        {
            Assert.True(GamepadBinding.TryParse(text, out var binding));
            Assert.Equal(formatted, GamepadBinding.Format(binding));
            Assert.Equal(holdMs, binding.HoldMs);
            Assert.True(GamepadBinding.TryParse(formatted, out var roundTrip));
            Assert.Equal(binding, roundTrip);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(" ")]
        [InlineData(" nOnE ")]
        public void Unbound_Text_Round_Trips(string text)
        {
            Assert.True(GamepadBinding.TryParse(text, out var binding));
            Assert.Null(binding);
            Assert.Equal("None", GamepadBinding.Format(binding));
        }

        [Theory]
        [InlineData("0")]
        [InlineData("Unknown")]
        [InlineData("South,East")]
        [InlineData("Start+")]
        [InlineData("+South")]
        [InlineData("Start+start")]
        [InlineData("Start+Select+South")]
        [InlineData("Select@0")]
        [InlineData("Select@-1")]
        [InlineData("Select@2147483648")]
        [InlineData("Select@100@200")]
        public void Invalid_Binding_Text_Is_Rejected(string text)
        {
            Assert.False(GamepadBinding.TryParse(text, out var binding));
            Assert.Null(binding);
        }

        [Fact]
        public void Chord_Requires_Both_Buttons_Down_In_Either_Order()
        {
            var binding = new GamepadBinding(GamepadButton.Select, GamepadButton.Start);
            Assert.False(binding.IsDown(button => button == GamepadButton.Start));
            Assert.False(binding.IsDown(button => button == GamepadButton.Select));
            Assert.True(binding.IsDown(button => button == GamepadButton.Start || button == GamepadButton.Select));
            Assert.Equal(new GamepadBinding(GamepadButton.Start, GamepadButton.Select), binding);
            Assert.Throws<ArgumentException>(() => new GamepadBinding(GamepadButton.Start, GamepadButton.Start));
            Assert.Throws<ArgumentOutOfRangeException>(() => new GamepadBinding(GamepadButton.Select, holdMs: -1));
        }

        [Fact]
        public void Bindings_Can_Be_Serialized_With_Holds_And_Unbound_Actions()
        {
            var bindings = new GamepadBindings
            {
                Diagnostics = new GamepadBinding(GamepadButton.Select, holdMs: 650),
                VoicePushToTalk = null
            };
            var restored = JsonSerializer.Deserialize<GamepadBindings>(JsonSerializer.Serialize(bindings));

            Assert.Equal(bindings.Diagnostics, restored.Diagnostics);
            Assert.Equal(bindings.PanelToggle, restored.PanelToggle);
            Assert.Null(restored.VoicePushToTalk);
        }

        [Fact]
        public void Conflicts_Identify_Shared_Contexts_And_Allow_Explicit_Overrides()
        {
            var bindings = new GamepadBindings();
            bindings.JoinRequestReject = bindings.Back;
            bindings.TabNext = bindings.Confirm;

            var conflicts = bindings.FindConflicts();
            Assert.Equal(2, conflicts.Count);
            var joinConflict = Assert.Single(conflicts, conflict => conflict.SecondAction == GamepadAction.JoinRequestReject);
            Assert.Equal(GamepadAction.Back, joinConflict.FirstAction);
            Assert.Equal(GamepadBindingContext.JoinRequest, joinConflict.Contexts);
            Assert.Equal(GamepadButton.East, joinConflict.Binding.Button);

            var remaining = Assert.Single(bindings.FindConflicts(conflict =>
                conflict.FirstAction == GamepadAction.Back && conflict.SecondAction == GamepadAction.JoinRequestReject));
            Assert.Equal(GamepadAction.Confirm, remaining.FirstAction);
            Assert.Equal(GamepadAction.TabNext, remaining.SecondAction);
            Assert.Equal(GamepadBindingContext.Panel, remaining.Contexts);

            bindings.JoinRequestReject = new GamepadBinding(GamepadButton.East, GamepadButton.LeftShoulder);
            bindings.TabNext = null;
            Assert.Empty(bindings.FindConflicts());
        }

        [Fact]
        public void Press_And_Hold_Can_Share_A_Button()
        {
            var bindings = new GamepadBindings { Diagnostics = new GamepadBinding(GamepadButton.Select, holdMs: 650) };
            Assert.Empty(bindings.FindConflicts());

            bindings.Diagnostics = bindings.PanelToggle;
            var conflict = Assert.Single(bindings.FindConflicts());
            Assert.Equal(GamepadAction.PanelToggle, conflict.FirstAction);
            Assert.Equal(GamepadAction.Diagnostics, conflict.SecondAction);
            Assert.Equal(GamepadBindingContext.Gameplay | GamepadBindingContext.Panel |
                GamepadBindingContext.GatherPrompt | GamepadBindingContext.JoinRequest, conflict.Contexts);
        }

        [Theory]
        [InlineData(false, 3)]
        [InlineData(true, 1)]
        public void Linear_Focus_Skips_Disabled_Items_And_Handles_Edges(bool wrap, int expectedAtEdge)
        {
            var focus = new GamepadFocusModel(wrapItems: wrap);
            focus.SetItems(4, disabled: new[] { true, false, true, false });

            Assert.Equal(1, focus.FocusIndex);
            Assert.False(focus.Move(GamepadDirection.Right));
            Assert.True(focus.Move(GamepadDirection.Down));
            Assert.Equal(3, focus.FocusIndex);
            Assert.Equal(wrap, focus.Move(GamepadDirection.Down));
            Assert.Equal(expectedAtEdge, focus.FocusIndex);
            Assert.True(focus.Move(GamepadDirection.Up));
            Assert.Equal(wrap ? 3 : 1, focus.FocusIndex);
        }

        [Fact]
        public void Grid_Moves_Along_Its_Axis_And_Skips_Disabled_Or_Missing_Cells()
        {
            var focus = new GamepadFocusModel();
            focus.SetItems(8, columns: 3, disabled: new[] { false, true, false, true, false, false, false, true });

            Assert.True(focus.Move(GamepadDirection.Right));
            Assert.Equal(2, focus.FocusIndex);
            Assert.False(focus.Move(GamepadDirection.Right));
            Assert.True(focus.Move(GamepadDirection.Down));
            Assert.Equal(5, focus.FocusIndex);
            Assert.False(focus.Move(GamepadDirection.Down));
            Assert.True(focus.Move(GamepadDirection.Left));
            Assert.Equal(4, focus.FocusIndex);
            Assert.False(focus.Move(GamepadDirection.Down));

            Assert.True(focus.SetFocus(6));
            Assert.True(focus.Move(GamepadDirection.Up));
            Assert.Equal(0, focus.FocusIndex);
        }

        [Fact]
        public void Grid_Wrap_Stays_In_The_Same_Row_Or_Column()
        {
            var focus = new GamepadFocusModel(wrapItems: true);
            focus.SetItems(7, columns: 3);

            Assert.True(focus.Move(GamepadDirection.Left));
            Assert.Equal(2, focus.FocusIndex);
            Assert.True(focus.Move(GamepadDirection.Up));
            Assert.Equal(5, focus.FocusIndex);
            Assert.True(focus.Move(GamepadDirection.Down));
            Assert.Equal(2, focus.FocusIndex);

            Assert.True(focus.SetFocus(6));
            Assert.False(focus.Move(GamepadDirection.Right));
            Assert.Equal(6, focus.FocusIndex);
        }

        [Fact]
        public void Focus_Clamps_After_Layout_Changes_And_Reports_Empty_Activation()
        {
            var focus = new GamepadFocusModel(wrapItems: true);
            var disabled = new[] { true, false, true, false };
            focus.SetItems(4, disabled: disabled);
            disabled[2] = false;

            Assert.False(focus.SetFocus(-1, clamp: false));
            Assert.False(focus.SetFocus(2, clamp: false));
            Assert.True(focus.SetFocus(2));
            Assert.Equal(3, focus.FocusIndex);
            focus.SetItems(2);
            Assert.Equal(1, focus.FocusIndex);
            var activation = focus.Activate();
            Assert.Equal(GamepadFocusAction.Activate, activation.Action);
            Assert.Equal(1, activation.FocusIndex);

            focus.SetItems(2, disabled: new[] { true, true });
            Assert.Equal(-1, focus.FocusIndex);
            Assert.False(focus.Move(GamepadDirection.Down));
            Assert.Equal(GamepadFocusAction.None, focus.Activate().Action);

            focus.SetItems(0);
            Assert.Equal(-1, focus.FocusIndex);
            Assert.Equal(GamepadFocusAction.Back, focus.Back().Action);
        }

        [Fact]
        public void Tabs_Wrap_And_Remember_Their_Layouts_And_Focus()
        {
            var focus = new GamepadFocusModel(tabCount: 3);
            focus.SetItems(5);
            focus.SetFocus(3);

            Assert.True(focus.MoveTab(-1));
            Assert.Equal(2, focus.TabIndex);
            Assert.Equal(-1, focus.FocusIndex);
            focus.SetItems(3, columns: 3, disabled: new[] { false, true, false });
            Assert.True(focus.Move(GamepadDirection.Right));
            Assert.Equal(2, focus.FocusIndex);

            Assert.True(focus.MoveTab(1));
            Assert.Equal(0, focus.TabIndex);
            focus.SetItems(5);
            Assert.Equal(3, focus.FocusIndex);
            Assert.True(focus.SetTab(2));
            Assert.Equal(2, focus.FocusIndex);
            Assert.Equal(2, focus.Activate().TabIndex);
            Assert.True(focus.Move(GamepadDirection.Left));
            Assert.Equal(0, focus.FocusIndex);
        }

        [Fact]
        public void Tabs_Can_Stop_At_Their_Edges()
        {
            var focus = new GamepadFocusModel(tabCount: 2, wrapTabs: false);

            Assert.False(focus.MoveTab(-1));
            Assert.True(focus.MoveTab(1));
            Assert.False(focus.MoveTab(1));
            Assert.Equal(1, focus.TabIndex);
        }

        [Fact]
        public void Repeat_Waits_For_The_Initial_Delay_And_Skips_Missed_Repeats()
        {
            var repeat = new GamepadRepeatState();
            const GamepadDirection up = GamepadDirection.Up;
            const long lateFrame = 1_000_000_000_000;

            Assert.Equal(up, repeat.Update(1000, up));
            Assert.Null(repeat.Update(1349, up));
            Assert.Equal(up, repeat.Update(1350, up));
            Assert.Null(repeat.Update(1469, up));
            Assert.Equal(up, repeat.Update(1470, up));
            Assert.Equal(up, repeat.Update(lateFrame, up));
            Assert.Null(repeat.Update(lateFrame, up));
            Assert.Null(repeat.Update(lateFrame + 119, up));
            Assert.Equal(up, repeat.Update(lateFrame + 120, up));
            Assert.Null(repeat.Update(lateFrame + 121));
            Assert.Equal(up, repeat.Update(lateFrame + 122, up));
        }

        [Fact]
        public void Repeat_Timing_Is_Configurable_And_Validates_Inputs()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new GamepadRepeatState(initialDelayMs: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new GamepadRepeatState(repeatIntervalMs: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => new GamepadRepeatState(deadZone: float.NaN));

            var repeat = new GamepadRepeatState(initialDelayMs: 0, repeatIntervalMs: 20, deadZone: 0.75f);
            Assert.Null(repeat.Update(0, stickX: 0.7f));
            Assert.Equal(GamepadDirection.Right, repeat.Update(1, stickX: 0.8f));
            Assert.Null(repeat.Update(1, stickX: 0.8f));
            Assert.Equal(GamepadDirection.Right, repeat.Update(2, stickX: 0.8f));
            Assert.Null(repeat.Update(21, stickX: 0.8f));
            Assert.Equal(GamepadDirection.Right, repeat.Update(22, stickX: 0.8f));
            repeat.Reset();
            Assert.Equal(GamepadDirection.Right, repeat.Update(23, stickX: 0.8f));
        }

        [Theory]
        [InlineData(0f, 0f, null)]
        [InlineData(0.5f, 0f, null)]
        [InlineData(0.2f, -0.3f, null)]
        [InlineData(0.4f, 0.4f, GamepadDirection.Up)]
        [InlineData(0.9f, -0.6f, GamepadDirection.Right)]
        [InlineData(-0.9f, 0.6f, GamepadDirection.Left)]
        [InlineData(0.1f, -0.8f, GamepadDirection.Down)]
        public void Stick_Uses_A_Radial_Dead_Zone_And_Dominant_Axis(float x, float y, GamepadDirection? expected)
        {
            Assert.Equal(expected, GamepadRepeatState.MapStick(x, y));
        }

        [Fact]
        public void Digital_And_Analog_Input_Share_Repeat_And_Rearm_After_Neutral()
        {
            var repeat = new GamepadRepeatState();

            Assert.Equal(GamepadDirection.Right, repeat.Update(0, GamepadDirection.Right, stickX: 0.8f));
            Assert.Null(repeat.Update(1, stickX: 0.8f));
            Assert.Null(repeat.Update(349, GamepadDirection.Right, stickY: -0.8f));
            Assert.Equal(GamepadDirection.Right, repeat.Update(350, GamepadDirection.Right, stickY: -0.8f));
            Assert.Equal(GamepadDirection.Down, repeat.Update(351, stickY: -0.8f));
            Assert.Null(repeat.Update(352, stickY: -0.1f));
            Assert.Null(repeat.HeldDirection);
            Assert.Equal(GamepadDirection.Down, repeat.Update(353, stickY: -0.8f));
        }

        [Fact]
        public void Device_Activity_Is_A_Fallback_For_The_Native_Selection()
        {
            var device = new ActiveInputDeviceModel();

            Assert.Equal(InputDeviceKind.Unknown, device.CurrentDevice);
            Assert.False(device.IsGamepadActive);
            Assert.True(device.RecordActivity(InputActivity.KeyboardOrMouseActivity));
            Assert.Equal(InputDeviceKind.KeyboardMouse, device.CurrentDevice);
            Assert.True(device.RecordActivity(InputActivity.GamepadActivity));
            Assert.True(device.IsGamepadActive);
            Assert.False(device.RecordActivity(InputActivity.GamepadActivity));

            Assert.False(device.SetNativeDevice(InputDeviceKind.Gamepad));
            Assert.False(device.RecordActivity(InputActivity.KeyboardOrMouseActivity));
            Assert.True(device.IsGamepadActive);
            Assert.True(device.SetNativeDevice(InputDeviceKind.Unknown));
            Assert.Equal(InputDeviceKind.KeyboardMouse, device.CurrentDevice);
            Assert.False(device.IsGamepadActive);
        }

        [Fact]
        public void Text_Editor_Inserts_At_Caret_And_Masks_Within_Maximum_Length()
        {
            var editor = new GamepadTextEditor(4, "ac");

            Assert.True(editor.MoveCaret(-1));
            Assert.True(editor.Insert("bXY"));
            Assert.Equal("abXc", editor.Text);
            Assert.Equal(3, editor.CaretIndex);
            Assert.Equal("****", editor.GetDisplayText(masked: true));
            Assert.Equal("abXc", editor.GetDisplayText(masked: false));
            Assert.False(editor.Insert("Z"));

            Assert.True(editor.MoveCaret(-1));
            Assert.True(editor.Delete());
            Assert.Equal("abc", editor.Text);
            Assert.True(editor.Backspace());
            Assert.Equal("ac", editor.Text);
            Assert.True(editor.SetCaret(-1));
            Assert.False(editor.Backspace());
            Assert.True(editor.SetCaret(9));
            Assert.False(editor.Delete());
        }

        [Fact]
        public void Text_Editor_Preserves_Surrogate_Pairs_When_Limiting_Or_Editing_Text()
        {
            var editor = new GamepadTextEditor(3, "A\U0001F642B");

            Assert.Equal("A\U0001F642", editor.Text);
            Assert.True(editor.SetCaret(2));
            Assert.Equal(1, editor.CaretIndex);
            Assert.True(editor.MoveCaret(1));
            Assert.Equal(3, editor.CaretIndex);
            Assert.True(editor.Backspace());
            Assert.Equal("A", editor.Text);
            Assert.True(editor.Insert("\U0001F642"));
            Assert.True(editor.MoveCaret(-1));
            Assert.True(editor.Delete());
            Assert.Equal("A", editor.Text);
            Assert.False(new GamepadTextEditor(2, "A").Insert("\U0001F642"));
        }

        [Fact]
        public void Numeric_Keyboard_Navigates_And_Confirms_Characters_And_Functions()
        {
            var keyboard = new GamepadVirtualKeyboard(numericOnly: true);
            var editor = new GamepadTextEditor(4);

            Assert.True(keyboard.Move(GamepadDirection.Down));
            Assert.True(keyboard.Move(GamepadDirection.Right));
            Assert.Equal('5', keyboard.Keys[keyboard.FocusIndex].Character);
            Assert.Equal(GamepadKeyboardResult.Changed, keyboard.Confirm(editor));
            Assert.Equal("5", editor.Text);
            Assert.True(keyboard.Move(GamepadDirection.Down));
            Assert.True(keyboard.Move(GamepadDirection.Down));
            Assert.Equal(GamepadVirtualKeyKind.Backspace, keyboard.Keys[keyboard.FocusIndex].Kind);
            Assert.Equal(GamepadKeyboardResult.Changed, keyboard.Confirm(editor));
            Assert.Empty(editor.Text);
            Assert.Equal(GamepadKeyboardResult.None, keyboard.Confirm(editor));
            Assert.True(keyboard.Move(GamepadDirection.Down));
            Assert.True(keyboard.Move(GamepadDirection.Right));
            Assert.Equal(GamepadKeyboardResult.Submit, keyboard.Confirm(editor));
            Assert.True(keyboard.SetFocus(keyboard.Keys.Count - 1));
            Assert.Equal(GamepadKeyboardResult.Cancel, keyboard.Confirm(editor));
        }

        [Fact]
        public void Ascii_Keyboard_Includes_All_Printable_Characters()
        {
            var keyboard = new GamepadVirtualKeyboard();
            var characters = keyboard.Keys.Where(key => key.Kind == GamepadVirtualKeyKind.Character)
                .Select(key => key.Character).ToArray();
            var editor = new GamepadTextEditor(1);

            Assert.Equal(Enumerable.Range(32, 95).Select(code => (char)code), characters.OrderBy(character => character));
            Assert.True(keyboard.SetFocus(Array.IndexOf(characters, '@')));
            Assert.Equal(GamepadKeyboardResult.Changed, keyboard.Confirm(editor));
            Assert.Equal("@", editor.Text);
        }
    }
}
