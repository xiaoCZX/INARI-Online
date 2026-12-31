using System;
using System.Collections.Generic;
using InariOnline.Core.Input;
using InariOnline.Steam;
using UnityEngine;

namespace InariOnline.Mod
{
    public sealed partial class NetRunner
    {
        private const int DiagnosticsWindowId = 0x494E4152;
        private const int LobbyWindowId = 0x494E4153;
        private const int SettingsWindowId = 0x494E4154;
        private const int PromptWindowId = 0x494E4155;

        private enum GamepadPanel { None, Lobby, Friends, Settings, Diagnostics, Chat }

        private readonly GamepadUiFocus _lobbyFocus = new GamepadUiFocus(2);
        private readonly GamepadUiFocus _settingsFocus = new GamepadUiFocus(5);
        private readonly List<(Rect Bounds, Action Activate, Action<int> Adjust)> _focusControls =
            new List<(Rect Bounds, Action Activate, Action<int> Adjust)>();
        private GamepadUiFocus _registeringFocus;
        private (int Frame, GamepadPanel Panel, int Tab, GamepadDirection? Direction)? _panelInput;
        private (GamepadPanel Panel, int Tab, string Id) _visibleFocus;
        private bool _diagnosticsInFront;
        private string _panelHint;
        private float _panelHintHeight;
        private float _panelViewportHeight;

        private bool ShowingFriends => _showFriendList && OnlineRuntime.OnlineEntryReady && OnlineRuntime.Role == LobbyRole.Host;

        private GamepadPanel ActiveGamepadPanel => TextInputOpen ? GamepadPanel.None
            : _showOverlay && _diagnosticsInFront ? GamepadPanel.Diagnostics
            : _f8Mode switch
            {
                1 => ShowingFriends ? GamepadPanel.Friends : GamepadPanel.Lobby,
                2 => GamepadPanel.Chat,
                3 => GamepadPanel.Settings,
                _ => _showOverlay ? GamepadPanel.Diagnostics : GamepadPanel.None
            };

        private void ToggleDiagnostics()
        {
            _showOverlay = !_showOverlay;
            _diagnosticsInFront = _showOverlay;
            _visibleFocus = default;
        }

        private void CloseFriendList()
        {
            _showFriendList = false;
            _lobbyScroll = Vector2.zero;
        }

        private bool HandleGamepadPanelButtons(GamepadInputService input)
        {
            var panel = ActiveGamepadPanel;
            if (panel == GamepadPanel.None) return false;
            if (input.WasPressed(GamepadAction.Back))
            {
                switch (panel)
                {
                    case GamepadPanel.Friends: CloseFriendList(); break;
                    case GamepadPanel.Settings: SetF8Mode(1); break;
                    case GamepadPanel.Diagnostics: ToggleDiagnostics(); break;
                    default: SetF8Mode(0); break;
                }
                return true;
            }
            if (panel == GamepadPanel.Settings)
            {
                int delta = input.WasPressed(GamepadAction.TabPrev) ? -1 : input.WasPressed(GamepadAction.TabNext) ? 1 : 0;
                if (delta != 0)
                {
                    if (_settingsFocus.MoveTab(delta)) _settingsScroll = Vector2.zero;
                    return true;
                }
            }
            if (!input.WasPressed(GamepadAction.Confirm)) return false;
            if (panel == GamepadPanel.Chat) OpenChatInput();
            else QueuePanelInput(panel, null);
            return true;
        }

        private void QueuePanelInput(GamepadPanel panel, GamepadDirection? direction)
        {
            if (panel is GamepadPanel.None or GamepadPanel.Chat) return;
            _panelInput = (Time.frameCount, panel, panel == GamepadPanel.Settings ? _settingsFocus.TabIndex : 0, direction);
        }

        private void DrawPanelWindow(int id, ref Rect rect, float contentHeight, GUI.WindowFunction draw, GamepadPanel panel)
        {
            float hintHeight = MeasurePanelHint(ActivePanelHint(panel));
            rect = FitPanel(rect, contentHeight, hintHeight);
            rect = GUI.Window(id, rect, draw, GUIContent.none, _theme.Window);
        }

        private string ActivePanelHint(GamepadPanel panel) =>
            panel == ActiveGamepadPanel && GamepadInput?.IsGamepadUiActive == true ? PanelHint(panel) : null;

        private float MeasurePanelHint(string hint) =>
            hint == null ? 0f : _theme.Text.MeasureHeight(hint, HintScale, ContentW) + 6f * U;

        private void RaiseGamepadWindow()
        {
            if (!_showOverlay || (_f8Mode != 1 && _f8Mode != 3) || GamepadInput?.IsGamepadUiActive != true || TextInputOpen) return;
            GUI.BringWindowToFront(_diagnosticsInFront ? DiagnosticsWindowId : _f8Mode == 3 ? SettingsWindowId : LobbyWindowId);
        }

        private void BeginFocusLayout(GamepadPanel panel, GamepadUiFocus focus)
        {
            _registeringFocus = Event.current.type == EventType.Repaint && panel == ActiveGamepadPanel ? focus : null;
            if (_registeringFocus == null) return;
            _registeringFocus.BeginLayout();
            _focusControls.Clear();
        }

        private void RegisterFocus(string id, Rect bounds, bool enabled, Action activate, Action<int> adjust = null)
        {
            if (_registeringFocus == null) return;
            _registeringFocus.Add(id, bounds.y, bounds.center.x, enabled);
            _focusControls.Add((bounds, activate, adjust));
        }

        private Action FinishFocusLayout(GamepadPanel panel, float contentHeight, ref Vector2 scroll)
        {
            // Dispatch once from a fresh Repaint layout. Update never invokes actions from an earlier lobby list.
            if (Event.current.type != EventType.Repaint || panel != ActiveGamepadPanel) return null;
            int tab = panel == GamepadPanel.Settings ? _settingsFocus.TabIndex : 0;
            bool gamepad = GamepadInput?.IsGamepadUiActive == true;
            var input = _panelInput;
            bool hasInput = gamepad && input.HasValue && input.Value.Frame == Time.frameCount &&
                input.Value.Panel == panel && input.Value.Tab == tab;
            GamepadDirection? direction = hasInput ? input.Value.Direction : null;
            if (hasInput) _panelInput = null;

            var focus = _registeringFocus;
            _registeringFocus = null;
            if (focus == null)
            {
                if (panel == GamepadPanel.Diagnostics && (direction is GamepadDirection.Up or GamepadDirection.Down))
                {
                    float delta = direction == GamepadDirection.Up ? -BtnH : BtnH;
                    scroll.y = Mathf.Clamp(scroll.y + delta, 0f, Mathf.Max(0f, contentHeight - _panelViewportHeight));
                }
                return null;
            }

            focus.Resolve();
            if (focus.Index < 0)
            {
                _visibleFocus = default;
                _focusControls.Clear();
                return null;
            }

            var control = _focusControls[focus.Index];
            bool adjust = (direction is GamepadDirection.Left or GamepadDirection.Right) && control.Adjust != null;
            if (direction.HasValue && !adjust && focus.Move(direction.Value)) control = _focusControls[focus.Index];
            _focusControls.Clear();

            float revealedY = GamepadUiFocus.Reveal(scroll.y, _panelViewportHeight, control.Bounds.yMin, control.Bounds.yMax, contentHeight);
            bool visible = Mathf.Abs(scroll.y - revealedY) < 0.5f;
            bool canActivate = hasInput && visible && _visibleFocus.Panel == panel && _visibleFocus.Tab == tab &&
                focus.CanActivate(_visibleFocus.Id);
            _visibleFocus = visible ? (panel, tab, focus.Id) : default;
            if (gamepad)
            {
                DrawFocusOutline(control.Bounds);
                scroll.y = revealedY;
            }

            if (!canActivate) return null;
            if (adjust) return () => control.Adjust(direction == GamepadDirection.Left ? -1 : 1);
            return direction.HasValue ? null : control.Activate;
        }

        private void DrawFocusOutline(Rect rect)
        {
            if (Event.current.type != EventType.Repaint) return;
            float edge = Mathf.Max(2f, Mathf.Round(3f * U));
            Color previous = GUI.color;
            GUI.color = PixelTheme.ColGold;
            GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width, edge), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(rect.x, rect.yMax - edge, rect.width, edge), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(rect.x, rect.y, edge, rect.height), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(rect.xMax - edge, rect.y, edge, rect.height), Texture2D.whiteTexture);
            GUI.color = previous;
        }

        private void FocusButton(string id, Rect rect, string text, Action activate, bool enabled = true, bool danger = false,
            Rect? focusBounds = null, Action<int> adjust = null)
        {
            RegisterFocus(id, focusBounds ?? rect, enabled, activate, adjust);
            if (Button(rect, text, enabled, danger)) activate();
        }

        private void FocusButtonRow(string id, ref float y, float width, string text, Action activate, bool enabled = true, Action<int> adjust = null)
        {
            float height = ButtonHeight(width, text);
            FocusButton(id, new Rect(0f, y, width, height), text, activate, enabled, adjust: adjust);
            y += height + 10f * U;
        }

        private void FocusChoiceRow(string id, ref float y, float width, string text, Action<int> change, bool enabled = true) =>
            FocusButtonRow(id, ref y, width, text, () => change(1), enabled, change);

        private int HintScale => Mathf.Min(2, PanelScale);

        private string BindingHint(GamepadAction action)
        {
            var input = GamepadInput;
            var binding = input?.Bindings.GetBinding(action);
            if (binding == null) return Localization.T("input.gamepad_unbound");
            string buttons = input.ButtonLabel(binding.Button);
            if (binding.SecondButton.HasValue) buttons += "+" + input.ButtonLabel(binding.SecondButton.Value);
            return binding.HoldMs > 0 ? Localization.T("input.gamepad_hold", buttons, binding.HoldMs) : buttons;
        }

        private string HudShortcut(GamepadAction action, string keyboardKey)
        {
            var input = GamepadInput;
            if (input?.IsGamepadUiActive != true || !CanUseGamepadAction(action)) return keyboardKey;
            var binding = input.Bindings.GetBinding(action);
            if (binding == null) return keyboardKey;
            if (action == GamepadAction.GatherAccept && GamepadJoinRequest != null &&
                (binding.Equals(input.Bindings.JoinRequestApprove) || binding.Equals(input.Bindings.JoinRequestReject)))
                return keyboardKey;
            return BindingHint(action);
        }

        private string PanelHint(GamepadPanel panel)
        {
            if (panel == GamepadPanel.Diagnostics)
                return Localization.T("input.gamepad_diagnostics", BindingHint(GamepadAction.Back), BindingHint(GamepadAction.Diagnostics));

            string hint = Localization.T("input.gamepad_panel", BindingHint(GamepadAction.Confirm), BindingHint(GamepadAction.Back),
                BindingHint(GamepadAction.PanelToggle));
            if (panel == GamepadPanel.Settings)
                hint += LineBreak + Localization.T("input.gamepad_settings", SettingsTabName(_settingsFocus.TabIndex),
                    BindingHint(GamepadAction.TabPrev), BindingHint(GamepadAction.TabNext));
            return hint;
        }

        private string GamepadPromptHint(string keyboardHint) => GamepadInput?.IsGamepadUiActive == true
            ? keyboardHint + LineBreak + Localization.T("input.gamepad_text_open", BindingHint(GamepadAction.Confirm), BindingHint(GamepadAction.Back))
            : keyboardHint;

        private static string SettingsTabName(int tab) => tab switch
        {
            0 => Localization.T("settings.tab.interface"),
            1 => Localization.T("settings.tab.death"),
            2 => Localization.T("settings.tab.balance"),
            3 => Localization.T("ui.lobby.room_name"),
            _ => Localization.T("settings.tab.voice")
        };
    }
}
