using System;
using System.Collections.Generic;

namespace InariOnline.Core.Input
{
    public enum GamepadVirtualKeyKind { Character, Backspace, Delete, CaretLeft, CaretRight, Submit, Cancel }

    public enum GamepadKeyboardResult { None, Changed, Submit, Cancel }

    public readonly struct GamepadVirtualKey
    {
        public GamepadVirtualKeyKind Kind { get; }
        public char Character { get; }

        internal GamepadVirtualKey(GamepadVirtualKeyKind kind, char character = '\0')
        {
            Kind = kind;
            Character = character;
        }
    }

    public sealed class GamepadVirtualKeyboard
    {
        private const string Digits = "1234567890";
        private const string AsciiCharacters = Digits + "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ" +
            " !\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

        private static readonly IReadOnlyList<GamepadVirtualKey> NumericKeys = CreateKeys(Digits);
        private static readonly IReadOnlyList<GamepadVirtualKey> AsciiKeys = CreateKeys(AsciiCharacters);

        private readonly GamepadFocusModel _focus;

        public IReadOnlyList<GamepadVirtualKey> Keys { get; }
        public int Columns { get; }
        public int FocusIndex => _focus.FocusIndex;

        public GamepadVirtualKeyboard(bool numericOnly = false, bool wrap = false)
        {
            Keys = numericOnly ? NumericKeys : AsciiKeys;
            Columns = numericOnly ? 3 : 10;
            _focus = new GamepadFocusModel(wrapItems: wrap);
            _focus.SetItems(Keys.Count, Columns);
        }

        public bool Move(GamepadDirection direction) => _focus.Move(direction);

        public bool SetFocus(int index, bool clamp = true) => _focus.SetFocus(index, clamp);

        public GamepadKeyboardResult Confirm(GamepadTextEditor editor)
        {
            if (editor == null) throw new ArgumentNullException(nameof(editor));
            var key = Keys[FocusIndex];
            return key.Kind switch
            {
                GamepadVirtualKeyKind.Character => EditResult(editor.Insert(key.Character.ToString())),
                GamepadVirtualKeyKind.Backspace => EditResult(editor.Backspace()),
                GamepadVirtualKeyKind.Delete => EditResult(editor.Delete()),
                GamepadVirtualKeyKind.CaretLeft => EditResult(editor.MoveCaret(-1)),
                GamepadVirtualKeyKind.CaretRight => EditResult(editor.MoveCaret(1)),
                GamepadVirtualKeyKind.Submit => GamepadKeyboardResult.Submit,
                GamepadVirtualKeyKind.Cancel => GamepadKeyboardResult.Cancel,
                _ => throw new InvalidOperationException("Unknown virtual key.")
            };
        }

        private static GamepadKeyboardResult EditResult(bool changed) =>
            changed ? GamepadKeyboardResult.Changed : GamepadKeyboardResult.None;

        private static IReadOnlyList<GamepadVirtualKey> CreateKeys(string characters)
        {
            var keys = new List<GamepadVirtualKey>();
            foreach (char character in characters)
                keys.Add(new GamepadVirtualKey(GamepadVirtualKeyKind.Character, character));
            keys.Add(new GamepadVirtualKey(GamepadVirtualKeyKind.Backspace));
            keys.Add(new GamepadVirtualKey(GamepadVirtualKeyKind.Delete));
            keys.Add(new GamepadVirtualKey(GamepadVirtualKeyKind.CaretLeft));
            keys.Add(new GamepadVirtualKey(GamepadVirtualKeyKind.CaretRight));
            keys.Add(new GamepadVirtualKey(GamepadVirtualKeyKind.Submit));
            keys.Add(new GamepadVirtualKey(GamepadVirtualKeyKind.Cancel));
            return keys.AsReadOnly();
        }
    }
}
