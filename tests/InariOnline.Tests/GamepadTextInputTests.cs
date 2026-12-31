using System.Linq;
using InariOnline.Core.Input;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GamepadTextInputTests
    {
        [Fact]
        public void Join_Code_Filters_Pasted_Or_Steam_Text_To_Ascii_Digits_And_Allows_60()
        {
            string digits = new string('3', 58);
            string entered = "code:９1-\t2\n" + digits + "3";

            Assert.Equal("12" + digits, GamepadTextEditor.NormalizeSingleLine(entered, 60, numericOnly: true));
        }

        [Theory]
        [InlineData(32, true)]
        [InlineData(60, false)]
        public void Screen_Keyboard_And_Physical_Input_Share_Caret_And_Limit(int maxLength, bool masked)
        {
            var editor = new GamepadTextEditor(maxLength, "甲" + new string('a', maxLength - 3) + "乙");
            var keyboard = new GamepadVirtualKeyboard();

            Assert.Equal(GamepadKeyboardResult.Changed, Press(keyboard, editor, GamepadVirtualKeyKind.CaretLeft));
            Assert.Equal(GamepadKeyboardResult.Changed, Press(keyboard, editor, GamepadVirtualKeyKind.Character, '!'));
            Assert.Equal(GamepadKeyboardResult.None, Press(keyboard, editor, GamepadVirtualKeyKind.Character, 'x'));
            Assert.Equal(GamepadKeyboardResult.Changed, Press(keyboard, editor, GamepadVirtualKeyKind.Backspace));
            Assert.True(editor.Insert("語"));
            Assert.EndsWith("語乙", editor.Text);
            Assert.Equal(maxLength, editor.Text.Length);
            Assert.Equal(masked ? new string('*', maxLength) : editor.Text, editor.GetDisplayText(masked));
            Assert.Equal(GamepadKeyboardResult.Cancel, Press(keyboard, editor, GamepadVirtualKeyKind.Cancel));
            Assert.Equal(GamepadKeyboardResult.Submit, Press(keyboard, editor, GamepadVirtualKeyKind.Submit));
            Assert.EndsWith("語乙", editor.Text);
        }

        [Theory]
        [InlineData(3, "中文")]
        [InlineData(4, "中文\U0001F642")]
        [InlineData(60, "中文\U0001F642한")]
        public void Steam_Text_Stays_On_One_Line_And_Does_Not_Split_Unicode(int maxLength, string expected)
        {
            const string input = "中\t文\r\n\U0001F642\u2028한\u007F";
            Assert.Equal(expected, GamepadTextEditor.NormalizeSingleLine(input, maxLength));
        }

        [Theory]
        [InlineData("甲乙語丙")]
        [InlineData("甲乙丙\U0001F642丁")]
        public void Over_Limit_Field_Edits_Keep_The_Previous_Draft(string text)
        {
            var editor = new GamepadTextEditor(3, "甲乙丙");
            editor.SetCaret(2);

            Assert.False(editor.TryReplaceSingleLine(text));
            Assert.Equal("甲乙丙", editor.Text);
            Assert.Equal(2, editor.CaretIndex);
            Assert.True(editor.TryReplaceSingleLine("甲\r\n한丙"));
            Assert.Equal("甲한丙", editor.Text);
        }

        private static GamepadKeyboardResult Press(GamepadVirtualKeyboard keyboard, GamepadTextEditor editor,
            GamepadVirtualKeyKind kind, char character = '\0')
        {
            int index = Enumerable.Range(0, keyboard.Keys.Count).Single(i =>
                keyboard.Keys[i].Kind == kind && keyboard.Keys[i].Character == character);
            keyboard.SetFocus(index);
            return keyboard.Confirm(editor);
        }
    }
}
