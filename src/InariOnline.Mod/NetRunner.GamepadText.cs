using System;
using InariOnline.Core.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using GamepadButton = InariOnline.Core.Input.GamepadButton;

namespace InariOnline.Mod
{
    public sealed partial class NetRunner
    {
        private const int GamepadTextWindowId = 0x494E4156;
        private const int UnmaskedTextLimit = 60;
        private const int PasswordTextLimit = 32;

        private enum PromptTextKind { JoinCode, RoomPassword, JoinPassword }

        private readonly SteamGamepadTextInput _steamTextInput = new SteamGamepadTextInput();
        private GamepadTextEditor _textEditor;
        private GamepadVirtualKeyboard _virtualKeyboard;
        private GUIStyle _textPreviewStyle;

        private bool GamepadTextInputOpen => _steamTextInput.IsPending || _virtualKeyboard != null;
        private bool NumericTextInput => _promptActive && _promptTextKind == PromptTextKind.JoinCode;
        private bool PasswordTextInput => _promptActive && _promptTextKind != PromptTextKind.JoinCode;

        private void OpenTextInput(string text = null)
        {
            SyncTextInputLock();
            int max = PasswordTextInput ? PasswordTextLimit : UnmaskedTextLimit;
            _textEditor = new GamepadTextEditor(max, GamepadTextEditor.NormalizeSingleLine(text, max, NumericTextInput));
            _ignoreTextKeysFrame = Time.frameCount;
            if (GamepadInput?.IsGamepadUiActive == true) BeginGamepadTextInput();
            else ResetTextInputNavigation();
            SyncTextInputKeyboard();
        }

        private void CloseTextInput()
        {
            _textInputClosedFrame = Time.frameCount;
            _steamTextInput.Cancel();
            _virtualKeyboard = null;
            _textEditor = null;
            ReleaseKeyboardTextFocus();
            SyncTextInputLock();
            ResetTextInputNavigation();
        }

        private void ResetTextInputNavigation()
        {
            _panelInput = null;
            GamepadInput?.ResetTextInputNavigation();
            GamepadInput?.SyncGate();
        }

        private void HandleGamepadTextKeyboard(Keyboard keyboard)
        {
            if (Time.frameCount == _ignoreTextKeysFrame) return;
            if (keyboard.escapeKey.wasPressedThisFrame)
            {
                CancelTextInput();
                return;
            }
            if (_virtualKeyboard == null) return;

            if (PastePressed(keyboard))
                _textEditor.Insert(GamepadTextEditor.NormalizeSingleLine(GUIUtility.systemCopyBuffer,
                    _textEditor.MaxLength - _textEditor.Text.Length, NumericTextInput));
            if (RepeatBackspace(_backspaceRepeat, keyboard)) _textEditor.Backspace();
            if (keyboard.leftArrowKey.wasPressedThisFrame) _textEditor.MoveCaret(-1);
            if (keyboard.rightArrowKey.wasPressedThisFrame) _textEditor.MoveCaret(1);
            if (keyboard.deleteKey.wasPressedThisFrame) _textEditor.Delete();
            if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
                SubmitTextInput();
        }

        private void OnVirtualKeyboardText(char character)
        {
            // The built-in keyboard has no IMGUI field. Preserve physical typing while it is open.
            if (_virtualKeyboard == null || !TextWindowActive || Time.frameCount == _ignoreTextKeysFrame ||
                !GamepadTextEditor.AcceptsSingleLineCharacter(character, NumericTextInput)) return;
            if (char.IsHighSurrogate(character))
            {
                _virtualHighSurrogate = character;
                return;
            }
            if (!char.IsLowSurrogate(character)) _textEditor.Insert(character.ToString());
            else if (_virtualHighSurrogate != '\0') _textEditor.Insert(new string(new[] { _virtualHighSurrogate, character }));
            _virtualHighSurrogate = '\0';
        }

        private void BeginGamepadTextInput()
        {
            ReleaseKeyboardTextFocus();
            if (_steamTextInput.TryOpen(SteamTextDescription(), _textEditor.Text, _textEditor.MaxLength, PasswordTextInput))
                ResetTextInputNavigation();
            else OpenVirtualKeyboard();
        }

        private string SteamTextDescription()
        {
            if (!_promptActive) return Localization.T("input.gamepad_text_steam_chat");
            return _promptTextKind switch
            {
                PromptTextKind.JoinCode => Localization.T("input.gamepad_text_steam_code"),
                PromptTextKind.RoomPassword => Localization.T("input.gamepad_text_steam_room_password"),
                _ => Localization.T("input.gamepad_text_steam_join_password")
            };
        }

        private bool UpdateSteamTextInput()
        {
            if (!_steamTextInput.TryFinish(out string text)) return false;
            if (text == null) OpenVirtualKeyboard();
            else
            {
                ReplaceTextInput(text);
                SubmitTextInput();
            }
            return true;
        }

        private void OpenVirtualKeyboard()
        {
            _steamTextInput.Cancel();
            _virtualKeyboard = new GamepadVirtualKeyboard(numericOnly: NumericTextInput, wrap: true);
            SyncTextInputKeyboard();
            ResetTextInputNavigation();
        }

        private void HandleGamepadTextInput(GamepadInputService input)
        {
            if (InlineJoinCodeOpen)
            {
                if (input.WasPressed(GamepadAction.Back)) CloseInlineJoinCode();
                else if (input.WasPressed(GamepadAction.Confirm)) OpenJoinCodePrompt();
                return;
            }
            if (_keyboardTextActive && (TextCompositionLength() > 0 || _compositionFrame == Time.frameCount)) return;
            if (input.WasPressed(GamepadAction.Back))
            {
                if (_steamTextInput.IsPending) OpenVirtualKeyboard();
                else CancelTextInput();
                return;
            }
            if (_steamTextInput.IsPending) return;
            if (_virtualKeyboard == null)
            {
                if (input.WasPressed(GamepadAction.Confirm)) BeginGamepadTextInput();
                return;
            }

            if (input.Direction.HasValue) _virtualKeyboard.Move(input.Direction.Value);
            if (input.WasPressed(GamepadAction.Confirm)) ApplyVirtualKey(_virtualKeyboard.Confirm(_textEditor));
            else if (TextShortcutAvailable(input, GamepadButton.Start) && input.WasTextButtonPressed(GamepadButton.Start)) SubmitTextInput();
            else if (TextShortcutAvailable(input, GamepadButton.West) && input.WasTextButtonPressed(GamepadButton.West)) _textEditor.Backspace();
        }

        private static bool TextShortcutAvailable(GamepadInputService input, GamepadButton button) =>
            !UsesButton(input.Bindings.Confirm, button) && !UsesButton(input.Bindings.Back, button);

        private static bool UsesButton(GamepadBinding binding, GamepadButton button) =>
            binding != null && (binding.Button == button || binding.SecondButton == button);

        private void ApplyVirtualKey(GamepadKeyboardResult result)
        {
            if (result == GamepadKeyboardResult.Submit) SubmitTextInput();
            else if (result == GamepadKeyboardResult.Cancel) CancelTextInput();
        }

        private void ReplaceTextInput(string text)
        {
            int max = _textEditor.MaxLength;
            _textEditor = new GamepadTextEditor(max, GamepadTextEditor.NormalizeSingleLine(text, max, NumericTextInput));
            _virtualHighSurrogate = '\0';
        }

        private void SubmitTextInput()
        {
            if (!TextWindowActive) return;
            if (_promptActive) SubmitPrompt();
            else if (_chatInputActive) SendChatInput();
        }

        private void CancelTextInput()
        {
            if (_promptActive) ClosePrompt();
            else if (_chatInputActive) CloseChatInput();
        }

        private void DrawGamepadTextInput()
        {
            var keyboard = _virtualKeyboard;
            var font = _theme.Text;
            int scale = HintScale;
            float windowWidth = Mathf.Max(1f, Mathf.Min(960f * U, Screen.width - 2f * WindowMargin));
            float padding = Mathf.Min(14f * U, windowWidth / 8f);
            float width = windowWidth - 2f * padding;
            float gap = Mathf.Min(5f * U, width / 30f);
            float inputHeight = font.LineHeight(scale) + 12f * U;
            string title = _promptTitle?.Invoke() ?? Localization.T("input.gamepad_text_steam_chat");
            string hint = keyboard == null ? Localization.T("input.gamepad_text_steam_wait", BindingHint(GamepadAction.Back))
                : VirtualKeyboardHint();
            float titleHeight = font.MeasureHeight(title, scale, width);
            float hintHeight = font.MeasureHeight(hint, scale, width);
            int rows = keyboard == null ? 1 : (keyboard.Keys.Count + keyboard.Columns - 1) / keyboard.Columns;
            float fixedHeight = 2f * padding + titleHeight + inputHeight + hintHeight + (rows + 2) * gap;
            float keyHeight = Mathf.Clamp((Screen.height - 2f * WindowMargin - fixedHeight) / rows, 1f, 40f * U);
            float windowHeight = fixedHeight + rows * keyHeight;
            var window = new Rect((Screen.width - windowWidth) * 0.5f,
                Mathf.Max(WindowMargin, (Screen.height - windowHeight) * 0.5f), windowWidth, windowHeight);

            Color color = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.55f);
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = color;
            GUI.ModalWindow(GamepadTextWindowId, window, _ =>
            {
                // The virtual keyboard's physical key shortcuts go through Input System.
                if (Event.current.isKey) Event.current.Use();
                float y = padding;
                font.DrawWrapped(padding, y, title, scale, width, PixelTheme.ColGold);
                y += titleHeight + gap;
                var inputRect = new Rect(padding, y, width, inputHeight);
                DrawTextPreview(inputRect, scale);
                if (keyboard != null && Event.current.type == EventType.MouseDown && Event.current.button == 0 &&
                    inputRect.Contains(Event.current.mousePosition))
                {
                    Event.current.Use();
                    _virtualKeyboard = null;
                    SyncTextInputKeyboard();
                    ResetTextInputNavigation();
                    return;
                }
                y += inputHeight + gap;
                if (keyboard == null)
                {
                    if (DrawVirtualKey(new Rect(padding, y, width, keyHeight), Localization.T("input.gamepad_text_use_builtin"), scale, true))
                        OpenVirtualKeyboard();
                }
                else DrawVirtualKeys(keyboard, padding, y, width, gap, keyHeight, scale);
                y += rows * (keyHeight + gap);
                font.DrawWrapped(padding, y, hint, scale, width, PixelTheme.ColMuted);
            }, GUIContent.none, _theme.Window);
        }

        private void DrawTextPreview(Rect rect, int scale)
        {
            GUI.Box(rect, GUIContent.none, _theme.Box);
            if (Event.current.type != EventType.Repaint) return;

            _textPreviewStyle ??= new GUIStyle(GUI.skin.label)
            {
                alignment = TextAnchor.MiddleLeft, padding = new RectOffset(), wordWrap = false, richText = false
            };
            var style = _textPreviewStyle;
            style.normal.textColor = PixelTheme.ColText;
            style.font = _theme.Text.SystemFont;
            style.fontSize = 12 * scale;
            string shown = _textEditor.GetDisplayText(PasswordTextInput);
            float leftPadding = Mathf.Min(8f * U, rect.width / 4f);
            var view = new Rect(rect.x + leftPadding, rect.y, rect.width - 2f * leftPadding, rect.height);
            var content = new GUIContent(shown);
            float caret = style.CalcSize(new GUIContent(shown.Substring(0, _textEditor.CaretIndex))).x;
            float scroll = Mathf.Max(0f, caret - view.width + 2f);
            GUI.BeginGroup(view);
            try
            {
                GUI.Label(new Rect(-scroll, 0f, Mathf.Max(view.width, style.CalcSize(content).x + 2f), rect.height), content, style);
                Color color = GUI.color;
                GUI.color = PixelTheme.ColGold;
                GUI.DrawTexture(new Rect(caret - scroll, rect.height * 0.2f, 2f, rect.height * 0.6f), Texture2D.whiteTexture);
                GUI.color = color;
            }
            finally { GUI.EndGroup(); }
        }

        private void DrawVirtualKeys(GamepadVirtualKeyboard keyboard, float x, float y, float width, float gap, float height, int scale)
        {
            float keyWidth = (width - (keyboard.Columns - 1) * gap) / keyboard.Columns;
            for (int i = 0; i < keyboard.Keys.Count; i++)
            {
                var rect = new Rect(x + i % keyboard.Columns * (keyWidth + gap), y + i / keyboard.Columns * (height + gap), keyWidth, height);
                if (!DrawVirtualKey(rect, VirtualKeyLabel(keyboard.Keys[i]), scale, i == keyboard.FocusIndex)) continue;
                keyboard.SetFocus(i);
                ApplyVirtualKey(keyboard.Confirm(_textEditor));
            }
        }

        private bool DrawVirtualKey(Rect rect, string label, int scale, bool focused)
        {
            bool clicked = GUI.Button(rect, GUIContent.none, focused ? _theme.ButtonActive : _theme.Button);
            if (Event.current.type == EventType.Repaint)
            {
                if (_theme.Text.MeasureWidth(label, scale) + 4f > rect.width || _theme.Text.LineHeight(scale) > rect.height) scale = 1;
                DrawCentered(rect, label, scale, focused ? PixelTheme.ColGold : PixelTheme.ColText, 4f);
                if (focused) DrawFocusOutline(rect);
            }
            return clicked;
        }

        private static string VirtualKeyLabel(GamepadVirtualKey key) => key.Kind switch
        {
            GamepadVirtualKeyKind.Character => key.Character == ' ' ? Localization.T("input.gamepad_text_space") : key.Character.ToString(),
            GamepadVirtualKeyKind.Backspace => Localization.T("input.gamepad_text_backspace"),
            GamepadVirtualKeyKind.Delete => Localization.T("input.gamepad_text_delete"),
            GamepadVirtualKeyKind.CaretLeft => "←",
            GamepadVirtualKeyKind.CaretRight => "→",
            GamepadVirtualKeyKind.Submit => Localization.T("common.ok"),
            _ => Localization.T("common.cancel")
        };

        private string VirtualKeyboardHint()
        {
            string hint = Localization.T("input.gamepad_text_keys", BindingHint(GamepadAction.Confirm), BindingHint(GamepadAction.Back));
            var input = GamepadInput;
            if (input != null && TextShortcutAvailable(input, GamepadButton.West))
                hint += " · " + Localization.T("input.gamepad_text_erase_shortcut", input.ButtonLabel(GamepadButton.West));
            if (input != null && TextShortcutAvailable(input, GamepadButton.Start))
                hint += " · " + Localization.T("input.gamepad_text_submit_shortcut", input.ButtonLabel(GamepadButton.Start));
            if (!NumericTextInput) hint += LineBreak + Localization.T("input.gamepad_text_ascii");
            return hint;
        }
    }
}
