using InariOnline.Core.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using LegacyInput = UnityEngine.Input;

namespace InariOnline.Mod
{
    public sealed partial class NetRunner
    {
        private const string TextInputControlName = "InariOnline.TextInput";
        private readonly KeyRepeatState _backspaceRepeat = new KeyRepeatState();
        private bool _textWindowFocused;
        private bool _textWindowPaused;
        private bool _keyboardTextActive;
        private bool _focusKeyboardText;
        private int _textControlId;
        private int _ignoreTextKeysFrame = -1;
        private int _textCommandsFrame = -1;
        private IMECompositionMode? _previousImeMode;
        private Keyboard _textInputKeyboard;
        private char _virtualHighSurrogate;
        private int _inputSystemCompositionLength;
        private bool _wasComposing;
        private int _compositionFrame = -1;
        private GUIStyle _keyboardTextStyle;

        private bool TextWindowActive => _textWindowFocused && !_textWindowPaused;

        private void SyncTextInputKeyboard()
        {
            bool active = TextWindowActive && TextInputOpen && !GamepadTextInputOpen && GamepadInput?.IsGamepadUiActive != true;
            var keyboard = TextWindowActive && (active || _virtualKeyboard != null) ? Keyboard.current : null;
            if (_keyboardTextActive == active && ReferenceEquals(_textInputKeyboard, keyboard)) return;

            ReleaseKeyboardTextFocus();
            _keyboardTextActive = active;
            _focusKeyboardText = active;
            _textInputKeyboard = keyboard;
            if (keyboard == null) return;
            if (active) keyboard.onIMECompositionChange += OnTextCompositionChanged;
            else keyboard.onTextInput += OnVirtualKeyboardText;
        }

        private void ReleaseKeyboardTextFocus()
        {
            _keyboardTextActive = false;
            _focusKeyboardText = false;
            if (_textInputKeyboard != null)
            {
                _textInputKeyboard.onIMECompositionChange -= OnTextCompositionChanged;
                _textInputKeyboard.onTextInput -= OnVirtualKeyboardText;
                _textInputKeyboard = null;
            }
            _virtualHighSurrogate = '\0';
            ClearTextControl();
        }

        private void SyncTextWindowFocus()
        {
            _ignoreTextKeysFrame = Time.frameCount;
            GamepadInput?.SetFocused(TextWindowActive);
            SyncTextInputKeyboard();
        }

        private void ClearTextControl()
        {
            if (_textControlId != 0)
            {
                if (GUIUtility.keyboardControl == _textControlId) GUIUtility.keyboardControl = 0;
                if (GUIUtility.hotControl == _textControlId) GUIUtility.hotControl = 0;
                _textControlId = 0;
            }
            if (_previousImeMode.HasValue)
            {
                LegacyInput.imeCompositionMode = _previousImeMode.Value;
                _previousImeMode = null;
            }
            _inputSystemCompositionLength = 0;
            _wasComposing = false;
            _compositionFrame = -1;
            _backspaceRepeat.Reset();
        }

        private void OnTextCompositionChanged(IMECompositionString composition)
        {
            // A candidate confirmation can clear the string before the same frame's Enter/Esc is sampled.
            if (!_previousImeMode.HasValue || NumericTextInput) return;
            if (_inputSystemCompositionLength > 0 || composition.Count > 0) _compositionFrame = Time.frameCount;
            _inputSystemCompositionLength = composition.Count;
        }

        private int TextCompositionLength()
        {
            if (!_previousImeMode.HasValue || NumericTextInput) return 0;
            int length = Mathf.Max(_inputSystemCompositionLength, LegacyInput.compositionString?.Length ?? 0);
            if (length > 0 || _wasComposing) _compositionFrame = Time.frameCount;
            _wasComposing = length > 0;
            return length;
        }

        private bool DrawKeyboardTextInput(Rect rect, int scale, Vector2 windowPosition = default)
        {
            if (!_keyboardTextActive)
            {
                DrawTextPreview(rect, scale);
                return true;
            }

            var ev = Event.current;
            if (_chatInputActive && ev.rawType == EventType.MouseDown && !rect.Contains(ev.mousePosition))
            {
                _focusKeyboardText = false;
                ClearTextControl();
            }
            var style = _keyboardTextStyle ??= new GUIStyle(_theme.TextField);
            Font font = _theme.Text.SystemFont;
            if (style.fontSize != 12 * scale || style.font != font)
            {
                style.font = font;
                style.fontSize = 12 * scale;
                style.padding = new RectOffset(4 * scale, 4 * scale, 0, 0);
            }

            bool focused = GUI.GetNameOfFocusedControl() == TextInputControlName;
            int compositionLength = TextCompositionLength();
            bool imeOwnsKeys = compositionLength > 0 || _compositionFrame == Time.frameCount;
            if (focused || _focusKeyboardText) FilterTextFieldKeys(ev, imeOwnsKeys);
            if (ev.type == EventType.Repaint && ApplyKeyboardTextCommands(focused, imeOwnsKeys)) return false;

            GUI.SetNextControlName(TextInputControlName);
            var settings = GUI.skin.settings;
            Color cursorColor = settings.cursorColor;
            settings.cursorColor = PixelTheme.ColGold;
            try
            {
                if (PasswordTextInput && focused && ev.type == EventType.Repaint && compositionLength > 0)
                    DrawMaskedComposition(rect, style, windowPosition, compositionLength);
                else
                {
                    string previous = _textEditor.Text;
                    string text = PasswordTextInput ? GUI.PasswordField(rect, _textEditor.Text, '*', style)
                        : GUI.TextField(rect, _textEditor.Text, style);
                    if (text != previous && !_textEditor.TryReplaceSingleLine(text, NumericTextInput) && focused &&
                        GUIUtility.QueryStateObject(typeof(TextEditor), GUIUtility.keyboardControl) is TextEditor field)
                        field.Undo();
                }
            }
            finally { settings.cursorColor = cursorColor; }

            if (_focusKeyboardText && ev.type is EventType.Layout or EventType.Repaint)
                GUI.FocusControl(TextInputControlName);
            if (GUI.GetNameOfFocusedControl() == TextInputControlName)
            {
                _focusKeyboardText = false;
                _textControlId = GUIUtility.keyboardControl;
                if (!_previousImeMode.HasValue)
                {
                    _previousImeMode = LegacyInput.imeCompositionMode;
                    LegacyInput.imeCompositionMode = NumericTextInput ? IMECompositionMode.Off : IMECompositionMode.On;
                }
            }
            else if (_textControlId != 0) ClearTextControl();
            return true;
        }

        private void FilterTextFieldKeys(Event ev, bool imeOwnsKeys)
        {
            if (PasswordTextInput && (ev.type is EventType.ValidateCommand or EventType.ExecuteCommand) &&
                (ev.commandName is "Copy" or "Cut")) ev.Use();
            if (ev.type != EventType.KeyDown) return;

            bool shortcut = ev.control || ev.command;
            bool erase = ev.keyCode == KeyCode.Backspace || ev.character == '\b';
            bool formKey = ev.keyCode is KeyCode.Return or KeyCode.KeypadEnter or KeyCode.Escape || ev.character is '\r' or '\n';
            bool paste = (shortcut && ev.keyCode == KeyCode.V) || (ev.shift && ev.keyCode == KeyCode.Insert) || ev.character == '\u0016';
            bool copyOrCut = PasswordTextInput &&
                ((shortcut && ev.keyCode is KeyCode.C or KeyCode.X or KeyCode.Insert) || (ev.shift && ev.keyCode == KeyCode.Delete));
            bool imeNavigation = imeOwnsKeys && (ev.keyCode is KeyCode.Delete or KeyCode.LeftArrow or KeyCode.RightArrow or
                KeyCode.UpArrow or KeyCode.DownArrow or KeyCode.Home or KeyCode.End);
            bool invalidDigit = NumericTextInput && ev.character != '\0' &&
                !GamepadTextEditor.AcceptsSingleLineCharacter(ev.character, numericOnly: true);
            if (erase || formKey || paste || copyOrCut || imeNavigation || invalidDigit || Time.frameCount == _ignoreTextKeysFrame)
                ev.Use();
        }

        private bool ApplyKeyboardTextCommands(bool focused, bool imeOwnsKeys)
        {
            int frame = Time.frameCount;
            if (frame == _textCommandsFrame) return false;
            _textCommandsFrame = frame;
            var keyboard = Keyboard.current;
            if (keyboard == null || imeOwnsKeys || frame == _ignoreTextKeysFrame)
            {
                _backspaceRepeat.Reset();
                return false;
            }
            if (keyboard.escapeKey.wasPressedThisFrame)
            {
                CancelTextInput();
                return true;
            }
            if (!focused) return false;

            bool paste = PastePressed(keyboard);
            bool erase = RepeatBackspace(_backspaceRepeat, keyboard);
            if ((paste || erase) && GUIUtility.QueryStateObject(typeof(TextEditor), GUIUtility.keyboardControl) is TextEditor field)
            {
                // PasswordField's repaint state contains stars. Edit the real draft through the same selection/caret.
                field.text = _textEditor.Text;
                if (paste)
                {
                    int available = _textEditor.MaxLength - _textEditor.Text.Length + field.SelectedText.Length;
                    string insertion = GamepadTextEditor.NormalizeSingleLine(GUIUtility.systemCopyBuffer, available, NumericTextInput);
                    if (insertion.Length > 0) field.ReplaceSelection(insertion);
                }
                else field.Backspace();
                if (field.text != _textEditor.Text) _textEditor.TryReplaceSingleLine(field.text, NumericTextInput);
            }

            if (!keyboard.enterKey.wasPressedThisFrame && !keyboard.numpadEnterKey.wasPressedThisFrame) return false;
            SubmitTextInput();
            return true;
        }

        private void DrawMaskedComposition(Rect rect, GUIStyle style, Vector2 windowPosition, int length)
        {
            // Keep the native editor and IME focus alive while replacing Unity's unmasked preedit drawing.
            var ev = Event.current;
            ev.type = EventType.Ignore;
            try { GUI.PasswordField(rect, _textEditor.Text, '*', style); }
            finally { ev.type = EventType.Repaint; }

            int id = GUIUtility.keyboardControl;
            int count = _textEditor.Text.Length;
            if (GUIUtility.QueryStateObject(typeof(TextEditor), id) is not TextEditor field)
            {
                style.Draw(rect, new GUIContent(_textEditor.GetDisplayText(masked: true)), false, false, false, false);
                return;
            }
            int start = Mathf.Clamp(Mathf.Min(field.cursorIndex, field.selectIndex), 0, count);
            int end = Mathf.Clamp(Mathf.Max(field.cursorIndex, field.selectIndex), start, count);
            var content = new GUIContent(new string('*', count - (end - start) + length));
            Vector2 caret = style.GetCursorPixelPosition(rect, content, start);
            float right = style.GetCursorPixelPosition(rect, content, start + length).x;
            float scroll = Mathf.Max(0f, right - (rect.xMax - style.padding.right));
            Vector2 offset = style.contentOffset;
            style.contentOffset = offset - new Vector2(scroll, 0f);
            try { style.DrawWithTextSelection(rect, content, id, start, start + length); }
            finally { style.contentOffset = offset; }
            caret.x = Mathf.Clamp(caret.x - scroll, rect.xMin, rect.xMax);
            caret.y += style.lineHeight;
            LegacyInput.compositionCursorPos = windowPosition + caret;
        }

        private static bool PastePressed(Keyboard keyboard) =>
            (keyboard.vKey.wasPressedThisFrame && (keyboard.ctrlKey.isPressed || keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed)) ||
            (keyboard.shiftKey.isPressed && keyboard.insertKey.wasPressedThisFrame);

        private static bool RepeatBackspace(KeyRepeatState repeat, Keyboard keyboard) =>
            repeat.Update((long)(Time.unscaledTimeAsDouble * 1000d), keyboard.backspaceKey.wasPressedThisFrame, keyboard.backspaceKey.isPressed);
    }
}
