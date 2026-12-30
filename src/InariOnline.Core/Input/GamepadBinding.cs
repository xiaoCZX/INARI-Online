using System;
using System.Collections.Generic;
using System.Globalization;

namespace InariOnline.Core.Input
{
    public enum GamepadButton
    {
        South, East, West, North,
        LeftShoulder, RightShoulder, LeftStickClick, RightStickClick,
        DpadUp, DpadDown, DpadLeft, DpadRight,
        Start, Select, LeftTrigger, RightTrigger
    }

    [Serializable]
    public sealed class GamepadBinding : IEquatable<GamepadBinding>
    {
        private static readonly Dictionary<string, GamepadButton> ButtonNames = CreateButtonNames();

        public GamepadButton Button { get; }
        public GamepadButton? SecondButton { get; }
        public int HoldMs { get; }

        /// <summary>A chord is unordered. HoldMs measures continuous time with every button down.</summary>
        public GamepadBinding(GamepadButton button, GamepadButton? secondButton = null, int holdMs = 0)
        {
            if (!Enum.IsDefined(typeof(GamepadButton), button)) throw new ArgumentOutOfRangeException(nameof(button));
            if (secondButton.HasValue && !Enum.IsDefined(typeof(GamepadButton), secondButton.Value))
                throw new ArgumentOutOfRangeException(nameof(secondButton));
            if (secondButton == button) throw new ArgumentException("Chord buttons must be distinct.", nameof(secondButton));
            if (holdMs < 0) throw new ArgumentOutOfRangeException(nameof(holdMs));

            if (secondButton.HasValue && secondButton.Value < button)
            {
                Button = secondButton.Value;
                SecondButton = button;
            }
            else
            {
                Button = button;
                SecondButton = secondButton;
            }
            HoldMs = holdMs;
        }

        public bool IsDown(Func<GamepadButton, bool> isButtonDown) =>
            isButtonDown(Button) && (!SecondButton.HasValue || isButtonDown(SecondButton.Value));

        public static bool TryParseButton(string text, out GamepadButton button) =>
            ButtonNames.TryGetValue(text?.Trim() ?? string.Empty, out button);

        /// <summary>Reads Button, Button+Button or either with @milliseconds. Blank and None are unbound.</summary>
        public static bool TryParse(string text, out GamepadBinding binding)
        {
            binding = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            text = text.Trim();
            if (string.Equals(text, "None", StringComparison.OrdinalIgnoreCase)) return true;

            int holdMs = 0;
            int holdSeparator = text.IndexOf('@');
            if (holdSeparator >= 0)
            {
                string duration = text.Substring(holdSeparator + 1).Trim();
                if (!int.TryParse(duration, NumberStyles.None, CultureInfo.InvariantCulture, out holdMs) || holdMs <= 0)
                    return false;
                text = text.Substring(0, holdSeparator);
            }

            int chordSeparator = text.IndexOf('+');
            if (chordSeparator < 0)
            {
                if (!TryParseButton(text, out var button)) return false;
                binding = new GamepadBinding(button, holdMs: holdMs);
            }
            else
            {
                if (!TryParseButton(text.Substring(0, chordSeparator), out var first) ||
                    !TryParseButton(text.Substring(chordSeparator + 1), out var second) || first == second)
                    return false;
                binding = new GamepadBinding(first, second, holdMs);
            }
            return true;
        }

        public static string Format(GamepadBinding binding) => binding?.ToString() ?? "None";

        public override string ToString()
        {
            string buttons = SecondButton.HasValue ? $"{Button}+{SecondButton.Value}" : Button.ToString();
            return HoldMs == 0 ? buttons : buttons + "@" + HoldMs.ToString(CultureInfo.InvariantCulture);
        }

        public bool Equals(GamepadBinding other) =>
            other != null && Button == other.Button && SecondButton == other.SecondButton && HoldMs == other.HoldMs;

        public override bool Equals(object obj) => Equals(obj as GamepadBinding);
        public override int GetHashCode() => HashCode.Combine(Button, SecondButton, HoldMs);

        private static Dictionary<string, GamepadButton> CreateButtonNames()
        {
            var names = new Dictionary<string, GamepadButton>(StringComparer.OrdinalIgnoreCase);
            foreach (GamepadButton button in Enum.GetValues(typeof(GamepadButton)))
                names.Add(button.ToString(), button);
            return names;
        }
    }
}
