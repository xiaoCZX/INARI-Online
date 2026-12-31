using System;
using System.Text;

namespace InariOnline.Core.Input
{
    /// <summary>Length and caret use UTF-16 offsets. Editing preserves surrogate pairs.</summary>
    public sealed class GamepadTextEditor
    {
        public int MaxLength { get; }
        public int CaretIndex { get; private set; }
        public string Text { get; private set; } = string.Empty;

        public GamepadTextEditor(int maxLength, string text = null)
        {
            if (maxLength < 0) throw new ArgumentOutOfRangeException(nameof(maxLength));
            MaxLength = maxLength;
            Insert(text);
        }

        public static bool AcceptsSingleLineCharacter(char character, bool numericOnly = false) => numericOnly
            ? character is >= '0' and <= '9'
            : !char.IsControl(character) && character != '\u2028' && character != '\u2029';

        public static string NormalizeSingleLine(string text, int maxLength, bool numericOnly = false) =>
            NormalizeSingleLine(text, maxLength, numericOnly, out _);

        public bool TryReplaceSingleLine(string text, bool numericOnly = false)
        {
            string normalized = NormalizeSingleLine(text, MaxLength, numericOnly, out bool overflow);
            if (overflow) return false;
            Text = normalized;
            SetCaret(Text.Length);
            return true;
        }

        private static string NormalizeSingleLine(string text, int maxLength, bool numericOnly, out bool overflow)
        {
            if (maxLength < 0) throw new ArgumentOutOfRangeException(nameof(maxLength));
            overflow = false;
            if (string.IsNullOrEmpty(text)) return string.Empty;

            var result = new StringBuilder(Math.Min(text.Length, maxLength));
            for (int i = 0; i < text.Length; i++)
            {
                char character = text[i];
                if (!AcceptsSingleLineCharacter(character, numericOnly)) continue;
                int length = char.IsSurrogatePair(text, i) ? 2 : 1;
                if (length == 1 && char.IsSurrogate(character)) continue;
                if (length > maxLength - result.Length)
                {
                    overflow = true;
                    break;
                }
                result.Append(character);
                if (length == 2) result.Append(text[++i]);
            }
            return result.ToString();
        }

        public bool Insert(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int length = Math.Min(text.Length, MaxLength - Text.Length);
            if (length > 0 && length < text.Length && char.IsSurrogatePair(text, length - 1)) length--;
            if (length == 0) return false;

            Text = Text.Insert(CaretIndex, length == text.Length ? text : text.Substring(0, length));
            SetCaret(CaretIndex + length);
            return true;
        }

        public bool Backspace()
        {
            if (CaretIndex == 0) return false;
            int previous = PreviousCaret();
            Text = Text.Remove(previous, CaretIndex - previous);
            SetCaret(previous);
            return true;
        }

        public bool Delete()
        {
            if (CaretIndex == Text.Length) return false;
            Text = Text.Remove(CaretIndex, NextCaret() - CaretIndex);
            SetCaret(CaretIndex);
            return true;
        }

        public bool SetCaret(int index)
        {
            index = Math.Clamp(index, 0, Text.Length);
            if (index > 0 && index < Text.Length && char.IsSurrogatePair(Text, index - 1)) index--;
            if (index == CaretIndex) return false;
            CaretIndex = index;
            return true;
        }

        public bool MoveCaret(int delta) => delta switch
        {
            -1 => SetCaret(PreviousCaret()),
            1 => SetCaret(NextCaret()),
            _ => throw new ArgumentOutOfRangeException(nameof(delta))
        };

        public string GetDisplayText(bool masked, char mask = '*') => masked ? new string(mask, Text.Length) : Text;

        private int PreviousCaret() => CaretIndex > 1 && char.IsSurrogatePair(Text, CaretIndex - 2)
            ? CaretIndex - 2 : Math.Max(0, CaretIndex - 1);

        private int NextCaret()
        {
            if (CaretIndex == Text.Length) return CaretIndex;
            return CaretIndex + (char.IsSurrogatePair(Text, CaretIndex) ? 2 : 1);
        }
    }
}
