using System;
using System.Collections.Generic;
using System.Globalization;
using InariOnline.Core.Input;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Game;
using InariOnline.Game.Coop;
using InariOnline.Game.Input;
using InariOnline.Steam;
using InariOnline.Transport;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.SceneManagement;

namespace InariOnline.Mod
{
    /// <summary>
    /// 常驻驱动组件：统一轮询 Steam 回调/大厅/隧道，并绘制面向玩家的像素风 UI：
    /// - 左上角半透明“联机 F8”按钮；界面默认隐藏，F8 或点击按钮打开大厅；
    /// - F9 打开技术诊断面板（玩家界面不展示技术细节）；
    /// - Zpix 位图字体，正文字号 2x（24px），标题 3x（36px）。
    /// </summary>
    public sealed partial class NetRunner : MonoBehaviour
    {
        private const int FixedScale = 2; // 左上角按钮/召集HUD/头顶名牌固定 2x，不随面板字号变化
        private const float ContentWidth = 852f; // 基准（2x）内容宽度
        private const float WindowMargin = 8f;
        private const float ScrollbarWidth = 24f;
        // Language tables reject control characters. Pass line breaks as template arguments.
        private const string LineBreak = "\n";
        // 面板字号（1=12px 2=24px 3=36px）与留言板字号可由设置页调整；整个面板布局（窗口宽度/按钮/行距/内边距）按 U=PanelScale/2 等比缩放
        private int PanelScale => Mathf.Clamp(InariOnlinePlugin.Cfg.PanelFontScale.Value, 1, 3);
        private int ChatScale => Mathf.Clamp(InariOnlinePlugin.Cfg.ChatFontScale.Value, 1, 3);
        private float U => PanelScale / 2f;
        private float BtnH => 40f * U + 14f;               // 1x:34  2x:54  3x:74
        private float GroupX => Mathf.Max(14f, 18f * U);
        private float GroupY => Mathf.Max(10f, 13f * U);
        private float ContentW => Mathf.Min(ContentWidth * U, Mathf.Max(1f, Screen.width - 2f * (WindowMargin + GroupX) - ScrollbarWidth));
        private float WinW => ContentW + 2f * GroupX + ScrollbarWidth;

        private bool _showOverlay;
        private JoinApproval _displayedJoinRequest;
        private int _f8Mode; // 0=隐藏 1=房间面板 2=留言板 3=设置
        private bool _showFriendList;
        private bool _chatInputActive;
        private bool _promptActive;
        private Func<string> _promptTitle;
        private PromptTextKind _promptTextKind;
        private System.Action<string> _promptOnSubmit;
        private bool _handoffPasswordPromptActive;
        private bool _autoHostTried;
        private bool _autoCloneTried;
        private bool _cloneExperimentActive;
        private Rect _diagRect = new Rect(24f, 92f, 924f, 860f);
        private Rect _lobbyRect = new Rect(24f, 92f, 924f, 860f);
        private Rect _settingsRect = new Rect(24f, 92f, 924f, 900f);
        private float _settingsContentHeight;
        private float _diagContentHeight, _lobbyContentHeight;
        private Vector2 _diagScroll, _lobbyScroll, _settingsScroll;
        private PixelTheme _theme;
        private string _joinCodeText = string.Empty;
        private bool _invalidJoinCode;
        private Func<string> _toast;
        private float _toastUntil;
        private List<OnlineRuntime.FriendEntry> _friends = new List<OnlineRuntime.FriendEntry>();
        private float _nextFriendsRefresh;
        private float _nextSearchRefresh;
        private Vector2 _lastGuiMousePos;
        private bool _hasGuiMousePos;
        private float _nextHijackLogAt;
        private bool _inputEventSubscribed;
        private ushort _swallowedMouseButtons; // 已被联机 UI 吞掉的鼠标按键位（左/右/中）；按住期间及释放事件一并吞掉
        private ushort _lastMouseButtons;      // 从输入事件跟踪的鼠标按键位（供 DeltaStateEvent 只含变化字节时推算是否按下）
        private bool _loggedFirstMouseEvent;
        private readonly List<Rect> _gatherHitRects = new List<Rect>(6); // 当前帧召集 HUD 可点击区域（随字号缩放），鼠标劫持命中判定用

        internal static GamepadInputService GamepadInput { get; private set; }
        private bool TextInputOpen => _promptActive || _chatInputActive || InlineJoinCodeOpen;
        private bool GamepadPanelOpen => _f8Mode != 0 || _showOverlay || TextInputOpen;
        private JoinApproval GamepadJoinRequest => _displayedJoinRequest != null &&
            ReferenceEquals(_displayedJoinRequest, OnlineRuntime.PendingJoinRequest) ? _displayedJoinRequest : null;
        private bool GamepadGatherAvailable => _f8Mode != 1 && _f8Mode != 3 && OnlineRuntime.PendingInvite != null &&
            Time.unscaledTime < OnlineRuntime.PendingInviteDeadline && OnlineRuntime.LocalInGameplay;

        private void OnEnable()
        {
            _textWindowFocused = Application.isFocused;
            try
            {
                GamepadInput = new GamepadInputService(InariOnlinePlugin.Cfg, InariOnlinePlugin.Log,
                    () => GamepadPanelOpen, () => TextInputOpen, () => GamepadTextInputOpen, CanUseGamepadAction);
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning($"[Input] Gamepad input could not start: {ex.Message}"); }

            UiInputGate.IsPointerOverPanel = IsPointerOverBlockingPanel;
            UiInputGate.LeftClickHijacked = IsLeftClickHijacked;
            UiInputGate.RightClickHijacked = IsRightClickHijacked;
            try
            {
                InputSystem.onEvent += OnInputSystemEvent;
                _inputEventSubscribed = true;
                InariOnlinePlugin.Log.LogInfo("[UI] 输入劫持已就绪：已订阅 InputSystem.onEvent");
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[UI] 订阅 InputSystem.onEvent 异常：" + ex.Message); }
        }

        private void OnApplicationFocus(bool focused)
        {
            _textWindowFocused = focused;
            SyncTextWindowFocus();
        }

        private void OnApplicationPause(bool paused)
        {
            if (_textWindowPaused == paused) return;
            _textWindowPaused = paused;
            SyncTextWindowFocus();
        }

        private void Start()
        {
            _showOverlay = false;      // 默认隐藏；F9 打开
            _f8Mode = 0;               // F8 循环：隐藏 → 房间面板 → 留言板 → 隐藏
            // 主题可以延迟到 OnGUI，密码弹窗回调仍需在 Start 注册。
            try
            {
                _theme = PixelTheme.Create();
                InariOnlinePlugin.Log.LogInfo("[UI] " + _theme.Text.Status);
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log.LogWarning("[UI] 主题初始化推迟到 OnGUI：" + ex.Message);
                _theme = null;
            }
            try
            {
                OnlineRuntime.JoinPasswordPrompt = (lobbyId, incorrect) =>
                {
                    OpenPrompt(() => incorrect ? Localization.T("prompt.retry_room_password") : Localization.T("ui.launcher.enter_room_password"),
                        PromptTextKind.JoinPassword, pwd => OnlineRuntime.JoinFromUi(lobbyId, pwd));
                };
                OnlineRuntime.HandoffPasswordPrompt = (incorrect, submit) =>
                {
                    OpenPrompt(() => Localization.T(incorrect ? "prompt.retry_room_password" : "lobby.handoff_password_required"),
                        PromptTextKind.JoinPassword, submit);
                    _handoffPasswordPromptActive = _promptOnSubmit == submit;
                };
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[UI] 注册密码弹窗回调异常：" + ex.Message); }
        }

        private static readonly Rect LauncherRect = new Rect(18f, 16f, 188f, 54f);

        /// <summary>读取鼠标输入事件（StateEvent 全量状态 或 DeltaStateEvent 局部状态）里的按键位与屏幕坐标。返回 false 表示不是 MouseState 事件。</summary>
        private static unsafe bool TryReadMouseEvent(InputEventPtr eventPtr, out ushort buttons, out Vector2 position,
            out bool hasButtons, out bool hasPos, out string kind)
        {
            buttons = 0;
            position = default;
            hasButtons = false;
            hasPos = false;
            kind = string.Empty;
            int total = sizeof(MouseState);
            byte* buf = stackalloc byte[total];
            for (int i = 0; i < total; i++) buf[i] = 0;
            uint coveredStart = 0, coveredSize = 0;
            if (eventPtr.IsA<StateEvent>())
            {
                StateEvent* se = StateEvent.From(eventPtr);
                if (se->stateFormat != MouseState.Format) return false;
                byte* src = (byte*)se->state;
                int n = Math.Min((int)se->stateSizeInBytes, total);
                for (int i = 0; i < n; i++) buf[i] = src[i];
                coveredStart = 0;
                coveredSize = (uint)n;
                kind = "StateEvent";
            }
            else if (eventPtr.IsA<DeltaStateEvent>())
            {
                DeltaStateEvent* de = DeltaStateEvent.From(eventPtr);
                if (de->stateFormat != MouseState.Format) return false;
                uint off = de->stateOffset;
                uint size = de->deltaStateSizeInBytes;
                if (off >= (uint)total) return true;
                uint copy = Math.Min(size, (uint)total - off);
                byte* src = (byte*)de->deltaState;
                for (uint i = 0; i < copy; i++) buf[off + i] = src[i];
                coveredStart = off;
                coveredSize = copy;
                kind = "DeltaStateEvent";
            }
            else return false;
            buttons = (ushort)(buf[24] | (buf[25] << 8));
            int xi = buf[0] | (buf[1] << 8) | (buf[2] << 16) | (buf[3] << 24);
            int yi = buf[4] | (buf[5] << 8) | (buf[6] << 16) | (buf[7] << 24);
            position = new Vector2(BitConverter.Int32BitsToSingle(xi), BitConverter.Int32BitsToSingle(yi));
            hasButtons = coveredStart <= 24 && coveredStart + coveredSize > 24; // 所有关注的鼠标按键都在低字节
            hasPos = coveredStart == 0 && coveredSize >= 8;
            return true;
        }

        private void OnInputSystemEvent(InputEventPtr eventPtr, InputDevice device)
        {
            try
            {
                if (!eventPtr.valid) return;
                if (!TextInputOpen && _textInputHold != null && Time.frameCount != _textInputClosedFrame)
                    SyncTextInputLock();
                if (!eventPtr.IsA<StateEvent>() && !eventPtr.IsA<DeltaStateEvent>()) return;
                if (device is Keyboard keyboard && TextWindowActive && Time.frameCount != _ignoreTextKeysFrame &&
                    !TextInputOpen && !UiInputGate.TextInputActive &&
                    !keyboard.tKey.isPressed && keyboard.tKey.ReadValueFromEvent(eventPtr, out float value) &&
                    value >= keyboard.tKey.pressPointOrDefault)
                {
                    // Enter the editor before the game dispatches an action bound to the same T press.
                    OpenChatInput();
                }
                if (device is Gamepad && UiInputGate.TextInputActive)
                {
                    // The gamepad service normally samples and consumes this event first.
                    eventPtr.handled = true;
                    return;
                }
                if (!(device is Mouse mouse)) return;
                if (!TryReadMouseEvent(eventPtr, out ushort evButtons, out Vector2 evPos, out bool hasButtons, out bool hasPos, out string kind)) return;
                if (!_loggedFirstMouseEvent)
                {
                    _loggedFirstMouseEvent = true;
                    InariOnlinePlugin.Log.LogDebug($"[UI] InputSystem 鼠标事件已进入拦截器：type={kind} hasButtons={hasButtons} hasPos={hasPos}");
                }
                const ushort LrmMask = 0x7; // left/right/middle
                ushort prev = _lastMouseButtons;
                ushort cur = hasButtons ? evButtons : prev;
                if (hasButtons) _lastMouseButtons = cur;

                // 之前吞掉的按键仍处于按下状态（含移动事件）→ 继续吞
                if ((cur & _swallowedMouseButtons) != 0)
                {
                    eventPtr.handled = true;
                    return;
                }
                // 之前吞掉的按键全部松开 → 吞掉释放事件并清空状态
                if (_swallowedMouseButtons != 0 && (cur & _swallowedMouseButtons) == 0)
                {
                    eventPtr.handled = true;
                    _swallowedMouseButtons = 0;
                    return;
                }
                ushort pressed = (ushort)(cur & ~prev & LrmMask);
                if (pressed == 0)
                {
                    if (UiInputGate.TextInputActive && MouseEventScrolled(mouse, eventPtr) &&
                        HitTestBlocking(ToGuiPosition(hasPos ? evPos : mouse.position.ReadValue())))
                        eventPtr.handled = true;
                    return;
                }
                bool over = HitTestBlocking(ToGuiPosition(hasPos ? evPos : mouse.position.ReadValue()));
                if (!over)
                {
                    if ((_f8Mode != 0 || _showOverlay || _promptActive) && Time.unscaledTime >= _nextHijackLogAt)
                    {
                        _nextHijackLogAt = Time.unscaledTime + 1f;
                        InariOnlinePlugin.Log.LogDebug($"[UI] 鼠标按键按下但未命中劫持区域：buttons={cur} type={kind} mode={_f8Mode} guiPos={_lastGuiMousePos.x:0},{_lastGuiMousePos.y:0} hasGui={_hasGuiMousePos} evPos={evPos.x:0},{evPos.y:0} lobby={_lobbyRect} settings={_settingsRect}");
                    }
                    return;
                }
                // 按下事件（可同时带多个键）：吞掉并记住，直到松开
                eventPtr.handled = true;
                _swallowedMouseButtons |= pressed;
                if (Time.unscaledTime >= _nextHijackLogAt)
                {
                    _nextHijackLogAt = Time.unscaledTime + 1f;
                    InariOnlinePlugin.Log.LogDebug($"[UI] 已在 InputSystem 事件层劫持鼠标按键 {pressed}（{kind}）：mode={_f8Mode} guiPos={_lastGuiMousePos.x:0},{_lastGuiMousePos.y:0} lobby={_lobbyRect} settings={_settingsRect} overlay={_showOverlay}");
                }
            }
            catch (Exception) { }
        }

        private static bool MouseEventScrolled(Mouse mouse, InputEventPtr input) =>
            (mouse.scroll.x.ReadValueFromEvent(input, out float x) && x != 0f) ||
            (mouse.scroll.y.ReadValueFromEvent(input, out float y) && y != 0f);

        private static Vector2 ToGuiPosition(Vector2 screenPosition) =>
            new Vector2(screenPosition.x, Screen.height - screenPosition.y);

        private bool HitTestBlocking(Vector2 p)
        {
            if (!TextWindowActive && !_steamTextInput.IsPending) return false;
            if (LauncherRect.Contains(p)) return true;
            if (UiInputGate.TextInputActive && (_promptActive || GamepadTextInputOpen)) return true;
            if (_showOverlay && _diagRect.Contains(p)) return true;
            for (int i = 0; i < _gatherHitRects.Count; i++)
                if (_gatherHitRects[i].Contains(p)) return true;
            if (_f8Mode == 2)
                return UiInputGate.ShouldBlockChatPointer(_chatInputActive,
                    _chatInputRect.Contains(p), _chatEntryRect.Contains(p)); // 留言历史区域保持鼠标穿透
            if (_f8Mode == 1 && _lobbyRect.Contains(p)) return true;
            if (_f8Mode == 3 && _settingsRect.Contains(p)) return true;
            return false;
        }

        private bool IsPointerOverBlockingPanel()
        {
            var mouse = Mouse.current;
            if (mouse != null) return HitTestBlocking(ToGuiPosition(mouse.position.ReadValue()));
            return _hasGuiMousePos && HitTestBlocking(_lastGuiMousePos);
        }

        private void LogHijackIfNeeded(string kind)
        {
            if (Time.unscaledTime < _nextHijackLogAt) return;
            _nextHijackLogAt = Time.unscaledTime + 1f;
            InariOnlinePlugin.Log.LogDebug($"[UI] 已劫持鼠标{kind}：mode={_f8Mode} guiPos={_lastGuiMousePos.x:0},{_lastGuiMousePos.y:0} lobby={_lobbyRect} settings={_settingsRect} overlay={_showOverlay}");
        }

        private static float RawButtonValue(UnityEngine.InputSystem.Controls.ButtonControl button)
        {
            if (button == null) return 0f;
            try
            {
                // 直接读设备当前原始状态：action started/performed 回调发生时 wasPressedThisFrame 可能尚未更新为 true，原始值已可靠反映按下
                return button.ReadValue();
            }
            catch (Exception) { return 0f; }
        }

        private bool IsLeftClickHijacked()
        {
            var mouse = Mouse.current;
            if (mouse == null || !ButtonDown(mouse.leftButton)) return false;
            bool hit = IsPointerOverBlockingPanel();
            if (hit) LogHijackIfNeeded("左键");
            return hit;
        }

        private bool IsRightClickHijacked()
        {
            var mouse = Mouse.current;
            if (mouse == null || !ButtonDown(mouse.rightButton)) return false;
            bool hit = IsPointerOverBlockingPanel();
            if (hit) LogHijackIfNeeded("右键");
            return hit;
        }

        private static bool ButtonDown(UnityEngine.InputSystem.Controls.ButtonControl button) =>
            RawButtonValue(button) > 0.01f || button.wasPressedThisFrame || button.isPressed;

        private void Update()
        {
            try { UpdateFrame(); }
            catch (Exception ex)
            {
                GamepadInput?.RecoverFromError(ex);
                throw;
            }
        }

        private void LateUpdate()
        {
            CoopRemotePlayerView.Tick();
            PlayerCloneService.TickProxies();
        }

        private void UpdateFrame()
        {
            SyncTextInputLock();
            bool textWasOpen = TextInputOpen;
            if (_showFriendList && !ShowingFriends) CloseFriendList();
            GamepadInput?.Poll(_virtualKeyboard != null);
            bool steamTextFinished = TextWindowActive && UpdateSteamTextInput();
            var kb = Keyboard.current;
            SyncTextInputKeyboard();
            if (kb != null && TextWindowActive && !steamTextFinished)
            {
                if (TextInputOpen)
                {
                    if (GamepadTextInputOpen) HandleGamepadTextKeyboard(kb);
                }
                else if (!UiInputGate.TextInputActive && Time.frameCount != _ignoreTextKeysFrame)
                {
                    if (kb.tKey.wasPressedThisFrame) OpenChatInput();
                    else HandleKeyboardHotkeys(kb);
                }
            }

            if (TextWindowActive && !steamTextFinished && TextInputOpen == textWasOpen &&
                (textWasOpen || !UiInputGate.TextInputActive)) HandleGamepadHotkeys();
            GamepadInput?.SyncGate();
            OnlineRuntime.Poll();
            if (_handoffPasswordPromptActive && !OnlineRuntime.HandoffPasswordNeeded) ClosePrompt();
            if (InariOnlinePlugin.State.OnlineEntryAvailable)
                UpdateCloneExperiment(TextWindowActive && !UiInputGate.TextInputActive ? kb : null);

            // 联机面板打开且未在房间中：定时刷新公开房间列表（实时显示人数/密码标记）
            if (_f8Mode == 1 && OnlineRuntime.Role == LobbyRole.None && OnlineRuntime.OnlineEntryReady
                && !OnlineRuntime.Busy && Time.unscaledTime >= _nextSearchRefresh)
            {
                _nextSearchRefresh = Time.unscaledTime + 6f;
                OnlineRuntime.SearchFromUi();
            }

            if (InariOnlinePlugin.Cfg.AutoHostLobby.Value && !_autoHostTried && OnlineRuntime.OnlineEntryReady && !OnlineRuntime.Busy && OnlineRuntime.Role == LobbyRole.None)
            {
                _autoHostTried = true;
                InariOnlinePlugin.Log.LogInfo("[Online] AutoHostLobby 测试开关：自动创建大厅");
                OnlineRuntime.HostFromUi();
            }
        }

        private void HandleKeyboardHotkeys(Keyboard keyboard)
        {
            if (keyboard.f9Key.wasPressedThisFrame) ToggleDiagnostics();
            if (keyboard.f8Key.wasPressedThisFrame) CycleF8();
            if (keyboard.qKey.wasPressedThisFrame && _f8Mode != 1 && _f8Mode != 3) TryQuickGatherKey();
            if (_displayedJoinRequest == null) return;
            if (keyboard.yKey.wasPressedThisFrame) OnlineRuntime.RespondJoinRequestFromUi(_displayedJoinRequest, true);
            else if (keyboard.nKey.wasPressedThisFrame) OnlineRuntime.RespondJoinRequestFromUi(_displayedJoinRequest, false);
        }

        private bool CanUseGamepadAction(GamepadAction action)
        {
            if (TextInputOpen) return action is GamepadAction.Back or GamepadAction.Confirm;
            return action switch
            {
                GamepadAction.PanelToggle or GamepadAction.Diagnostics => true,
                GamepadAction.JoinRequestApprove or GamepadAction.JoinRequestReject => GamepadJoinRequest != null,
                GamepadAction.GatherAccept => GamepadGatherAvailable,
                GamepadAction.VoicePushToTalk or GamepadAction.SelfMute => !GamepadPanelOpen,
                GamepadAction.TabPrev or GamepadAction.TabNext => ActiveGamepadPanel == GamepadPanel.Settings,
                GamepadAction.Confirm => ActiveGamepadPanel is GamepadPanel.Lobby or GamepadPanel.Friends or GamepadPanel.Settings or GamepadPanel.Chat,
                GamepadAction.Back => GamepadPanelOpen,
                _ => false
            };
        }

        private void HandleGamepadHotkeys()
        {
            var input = GamepadInput;
            if (input?.IsGamepadUiActive != true) return;
            if (TextInputOpen)
            {
                HandleGamepadTextInput(input);
                return;
            }

            if (input.WasPressed(GamepadAction.Diagnostics))
            {
                ToggleDiagnostics();
                return;
            }
            if (input.WasPressed(GamepadAction.PanelToggle))
            {
                CycleF8();
                return;
            }
            if (HandleGamepadPanelButtons(input)) return;

            // The default North binding is shared. One press handles the visible join request first.
            var joinRequest = GamepadJoinRequest;
            if (joinRequest != null)
            {
                if (input.WasPressed(GamepadAction.JoinRequestApprove)) { OnlineRuntime.RespondJoinRequestFromUi(joinRequest, true); return; }
                if (input.WasPressed(GamepadAction.JoinRequestReject)) { OnlineRuntime.RespondJoinRequestFromUi(joinRequest, false); return; }
            }
            if (GamepadGatherAvailable && input.WasPressed(GamepadAction.GatherAccept))
            {
                OnlineRuntime.RespondInviteFromUi(true);
                return;
            }
            if (input.Direction.HasValue) QueuePanelInput(ActiveGamepadPanel, input.Direction);
        }

        private void OnGUI()
        {
            try
            {
                DrawUi();
                GamepadInput?.SyncGate();
            }
            catch (ExitGUIException) { throw; }
            catch (Exception ex)
            {
                CloseInlineJoinCode();
                CancelTextInput();
                GamepadInput?.RecoverFromError(ex);
                throw;
            }
        }

        private void DrawUi()
        {
            if (_theme == null) _theme = PixelTheme.Create();
            _theme.ApplyLanguage();
            // 记录 IMGUI 坐标系（左上原点，与 _lobbyRect/_settingsRect 同坐标系）下的指针位置，供鼠标劫持命中判定使用
            try
            {
                var ev = Event.current;
                if (ev != null) { _lastGuiMousePos = ev.mousePosition; _hasGuiMousePos = true; }
            }
            catch (Exception) { }
            _joinCodeFieldDrawn = false;
            if (InlineJoinCodeOpen && Event.current.rawType == EventType.MouseDown &&
                !_joinCodeScreenRect.Contains(GUIUtility.GUIToScreenPoint(Event.current.mousePosition)))
                CloseInlineJoinCode();
            DrawNameplates();
            DrawChatBoard();
            bool guiEnabled = GUI.enabled;
            GUI.enabled = guiEnabled && !_promptActive && !GamepadTextInputOpen;
            try
            {
                DrawLauncherButton();
                DrawGatherHud();
                DrawCutsceneHud();
                DrawJoinRequestHud(DrawRespawnHud());
                DrawVoiceHud();
                if (_showOverlay)
                    DrawPanelWindow(DiagnosticsWindowId, ref _diagRect, _diagContentHeight, DrawDiagnostics, GamepadPanel.Diagnostics);
                if (_f8Mode == 1)
                    DrawPanelWindow(LobbyWindowId, ref _lobbyRect, _lobbyContentHeight, DrawLobby,
                        ShowingFriends ? GamepadPanel.Friends : GamepadPanel.Lobby);
                else if (_f8Mode == 3)
                    DrawPanelWindow(SettingsWindowId, ref _settingsRect, _settingsContentHeight, DrawSettings, GamepadPanel.Settings);
                RaiseGamepadWindow();
            }
            finally { GUI.enabled = guiEnabled; }
            if (!_joinCodeFieldDrawn) CloseInlineJoinCode();
            if (GamepadTextInputOpen) DrawGamepadTextInput();
            else if (_promptActive) DrawPrompt();
        }

        // ------------------------------------------------------------------ 左上角半透明入口按钮

        private void DrawLauncherButton()
        {
            var t = _theme;
            var rect = LauncherRect;
            bool hover = rect.Contains(Event.current.mousePosition);
            var prev = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, hover ? 0.82f : 0.52f);
            bool clicked = GUI.Button(rect, GUIContent.none, hover ? t.ButtonHover : t.Button);
            GUI.color = prev;
            var textCol = _f8Mode != 0 ? PixelTheme.ColGold : new Color(PixelTheme.ColText.r, PixelTheme.ColText.g, PixelTheme.ColText.b, 0.92f);
            DrawCentered(rect, Localization.T("ui.launcher.shortcut", "F8"), FixedScale, textCol, 24f);
            if (OnlineRuntime.Role != LobbyRole.None)
            {
                GUI.color = new Color(PixelTheme.ColGold.r, PixelTheme.ColGold.g, PixelTheme.ColGold.b, 0.95f);
                GUI.DrawTexture(new Rect(rect.x + 8f, rect.y + 8f, 8f, 8f), Texture2D.whiteTexture);
                GUI.color = prev;
            }
            if (clicked) CycleF8();
        }

        private void CycleF8()
        {
            // 隐藏(0) → 房间(1) → 留言板(2) → 隐藏(0)；设置页(3)按 F8 直接隐藏
            SetF8Mode(_f8Mode >= 2 ? 0 : _f8Mode + 1);
        }

        private void SetF8Mode(int mode)
        {
            if (mode != 2) CloseChatInput();
            if (mode != 1) CloseInlineJoinCode();
            _f8Mode = mode;
            _diagnosticsInFront = false;
            _visibleFocus = default;
            _lobbyScroll = Vector2.zero;
            if (_f8Mode != 1) _showFriendList = false;
        }

        private void OpenSettings()
        {
            SetF8Mode(3);
            _settingsScroll = Vector2.zero;
        }

        private void OnDisable()
        {
            GamepadInput?.Dispose();
            GamepadInput = null;
            if (_inputEventSubscribed)
            {
                InputSystem.onEvent -= OnInputSystemEvent;
                _inputEventSubscribed = false;
            }
            ResetMouseHijack();
            UiInputGate.IsPointerOverPanel = null;
            UiInputGate.LeftClickHijacked = null;
            UiInputGate.RightClickHijacked = null;
            try
            {
                CloseInlineJoinCode();
                CloseChatInput();
                ClosePrompt();
            }
            finally
            {
                _textInputClosedFrame = -1;
                ReleaseTextInputLock();
            }
        }

        private void OnDestroy()
        {
            _theme?.Dispose();
        }

        private void ResetMouseHijack()
        {
            _hasGuiMousePos = false;
            _lastMouseButtons = _swallowedMouseButtons = 0;
        }

        private void OpenChatInput()
        {
            if (TextInputOpen || !TextWindowActive) return;
            _chatInputActive = true;
            _f8Mode = 2;
            OpenTextInput();
        }

        private void CloseChatInput()
        {
            if (!_chatInputActive) return;
            _chatInputActive = false;
            _chatInputRect = default;
            CloseTextInput();
        }

        private void SendChatInput()
        {
            string text = _textEditor.Text;
            CloseChatInput();
            if (!string.IsNullOrWhiteSpace(text)) OnlineRuntime.SendChatFromUi(text);
            _f8Mode = 2; // 发送后停留在留言板查看历史
        }

        // ------------------------------------------------------------------ 通用输入弹窗（设置房间密码 / 加入加密房间）

        private void OpenPrompt(Func<string> title, PromptTextKind kind, Action<string> onSubmit, string text = null)
        {
            if (!isActiveAndEnabled || (title == null && onSubmit == null)) return;
            CloseInlineJoinCode();
            CloseChatInput();
            ClosePrompt();
            _promptActive = true;
            _promptTitle = title;
            _promptTextKind = kind;
            _visibleFocus = default;
            _promptOnSubmit = onSubmit;
            OpenTextInput(text);
        }

        private void ClosePrompt()
        {
            if (!_promptActive) return;
            _promptActive = false;
            _handoffPasswordPromptActive = false;
            _promptTitle = null;
            _promptOnSubmit = null;
            CloseTextInput();
        }

        private void SubmitPrompt()
        {
            var cb = _promptOnSubmit;
            string text = _textEditor.Text;
            ClosePrompt();
            if (cb == null) return;
            try { cb(text); }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[UI] 输入弹窗回调异常：" + ex.Message); }
        }

        private void DrawPrompt()
        {
            var t = _theme;
            float u = U;
            float w = Mathf.Min(700f * u, Screen.width - 40f);
            float innerW = w - 36f * u;
            string title = _promptTitle?.Invoke() ?? string.Empty;
            string hint = GamepadPromptHint(Localization.T("prompt.input_keys"));
            float titleH = t.Text.MeasureHeight(title, PanelScale, innerW);
            float lineH = t.Text.LineHeight(PanelScale);
            float hintH = t.Text.MeasureHeight(hint, PanelScale, innerW);
            string confirm = Localization.T("common.ok");
            string cancel = Localization.T("common.cancel");
            float buttonW = (innerW - 8f * u) / 2f;
            float buttonH = Mathf.Max(ButtonHeight(buttonW, confirm), ButtonHeight(buttonW, cancel));
            float h = titleH + lineH + hintH + buttonH + 70f * u;
            float x = (Screen.width - w) * 0.5f;
            float y = Mathf.Clamp(Screen.height * 0.26f, WindowMargin, Mathf.Max(WindowMargin, Screen.height - h - WindowMargin));
            var prev = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.35f);
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = prev;
            GUI.ModalWindow(PromptWindowId, new Rect(x, y, w, h), _ =>
            {
                float innerX = 18f * u;
                float cy = 16f * u;
                t.Text.DrawWrapped(innerX, cy, title, PanelScale, innerW, PixelTheme.ColGold);
                cy += titleH + 8f * u;
                var inputRect = new Rect(innerX, cy, innerW, lineH + 14f * u);
                if (!DrawKeyboardTextInput(inputRect, PanelScale, new Vector2(x, y))) return;
                if (GamepadInput?.IsGamepadUiActive == true) DrawFocusOutline(inputRect);
                cy += lineH + 22f * u;
                t.Text.DrawWrapped(innerX, cy, hint, PanelScale, innerW, PixelTheme.ColMuted);
                cy += hintH + 8f * u;
                if (Button(new Rect(innerX, cy, buttonW, buttonH), confirm)) SubmitTextInput();
                if (Button(new Rect(innerX + buttonW + 8f * u, cy, buttonW, buttonH), cancel)) ClosePrompt();
            }, GUIContent.none, t.Window);
        }

        private static Color PlayerColor(byte id)
        {
            switch (id)
            {
                case 0: return new Color32(0xF2, 0xC1, 0x4E, 0xFF); // 房主：琥珀金
                case 1: return new Color32(0x5F, 0xD3, 0xC4, 0xFF); // 1 号客人：青绿
                case 2: return new Color32(0xFF, 0x7A, 0xA2, 0xFF); // 2 号客人：樱粉
                case 3: return new Color32(0x9B, 0xE5, 0x64, 0xFF); // 3 号客人：嫩绿
                default: return PixelTheme.ColMuted;
            }
        }

        private static string PlayerHex(byte id) => ColorUtility.ToHtmlStringRGB(PlayerColor(id));

        // ------------------------------------------------------------------ 留言板（无边框/无背景；T 输入）

        private Rect _chatEntryRect;
        private Rect _chatInputRect;

        private void DrawChatBoard()
        {
            _chatEntryRect = default;
            if (_f8Mode != 2 && !_chatInputActive) return;
            var t = _theme;
            float cu = ChatScale / 2f; // 留言板整体随字号等比缩放
            float x = 18f;
            float width = Mathf.Min(826f * cu, Screen.width * 0.55f);
            float top = 86f;
            float chatLine = t.Text.LineHeight(ChatScale);
            float inputBoxH = chatLine + 24f * cu;
            float inputW = width - 28f * cu;
            bool editing = _chatInputActive && !GamepadTextInputOpen;
            bool canOpen = _f8Mode == 2 && !TextInputOpen;
            string hint = editing ? GamepadPromptHint(Localization.T("chat.input_keys"))
                : ActiveGamepadPanel == GamepadPanel.Chat && GamepadInput?.IsGamepadUiActive == true
                    ? Localization.T("input.gamepad_text_chat", BindingHint(GamepadAction.Confirm)) : string.Empty;
            float hintH = hint.Length > 0 ? t.Text.MeasureHeight(hint, ChatScale, inputW) : 0f;
            float bottom = Screen.height - hintH - (editing || canOpen ? inputBoxH + 70f * cu : 46f * cu);
            float availH = Mathf.Max(60f, bottom - top);
            var entries = OnlineRuntime.GetChatEntries(); // 60 秒留存、最多 20 条，旧→新

            var blocks = new List<KeyValuePair<string, float>>();
            float total = 0f;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var e = entries[i];
                string name = e.IsSystem ? Localization.T("chat.system") : e.SenderName;
                string hex = e.IsSystem ? Hex(PixelTheme.ColMuted) : PlayerHex(e.Sender.Value);
                string safeName = e.IsSystem ? name : ChatLog.EscapeRichText(name);
                string safeText = e.IsSystem ? e.Text : ChatLog.EscapeRichText(e.Text);
                string formatted = Localization.T("chat.entry", $"<color=#{hex}>{safeName}</color>", safeText);
                float h = t.Text.MeasureHeight(formatted, ChatScale, width - 20f * cu) + 4f * cu;
                if (blocks.Count > 0 && total + h > availH) break; // 放不下时保留最新消息
                blocks.Add(new KeyValuePair<string, float>(formatted, h));
                total += h;
            }
            Color prev = GUI.color;
            float cy = bottom - total;
            for (int i = blocks.Count - 1; i >= 0; i--)
            {
                var b = blocks[i];
                // 白色竖杠放在整条消息前面
                GUI.color = new Color(1f, 1f, 1f, 0.95f);
                GUI.DrawTexture(new Rect(x, cy + 3f * cu, Mathf.Max(3f, 4f * cu), Mathf.Max(8f, b.Value - 8f * cu)), Texture2D.whiteTexture);
                GUI.color = prev;
                t.Text.DrawWrapped(x + 14f * cu, cy, b.Key, ChatScale, width - 20f * cu, PixelTheme.ColText);
                cy += b.Value;
            }

            if (editing)
            {
                float iy = bottom + 8f;
                _chatInputRect = new Rect(x, iy, width, inputBoxH);
                if (!DrawKeyboardTextInput(_chatInputRect, ChatScale)) return;
                t.Text.DrawWrapped(x + 14f * cu, iy + inputBoxH + 8f * cu, hint, ChatScale, inputW, PixelTheme.ColMuted);
            }
            else if (canOpen)
            {
                string label = Localization.T("chat.input", "T");
                float buttonW = Mathf.Min(width, t.Text.MeasureWidth(label, ChatScale) + 36f * cu);
                _chatEntryRect = new Rect(x, bottom + 8f, buttonW, inputBoxH);
                bool clicked = GUI.Button(_chatEntryRect, GUIContent.none, t.Button);
                DrawCentered(_chatEntryRect, label, ChatScale, PixelTheme.ColText, 8f * cu);
                if (clicked && TextWindowActive) OpenChatInput();
                if (hintH > 0f)
                    t.Text.DrawWrapped(x + 14f * cu, _chatEntryRect.yMax + 8f * cu, hint, ChatScale, inputW, PixelTheme.ColMuted);
            }
            else if (hintH > 0f)
                t.Text.DrawWrapped(x + 14f * cu, bottom + 8f * cu, hint, ChatScale, inputW, PixelTheme.ColMuted);
        }

        // ------------------------------------------------------------------ 角色头顶名牌 / 信号 / 10 秒消息气泡

        private void DrawNameplates()
        {
            var role = OnlineRuntime.Role;
            if (role == LobbyRole.None) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                // 只在真正处于关卡游戏模式（GameMode）且不在场景切换/加载/过场时显示名牌；标题、CutScene/FreeCutScene/加载简报画面一律隐藏
                if (gm == null || OnlineRuntime.IsMainMenuSceneLoaded()) return;
                if (gm.PlayMode != PlayMode.GameMode) return;
                try
                {
                    var stm = gm.SceneTranslationManager;
                    if (stm != null && (stm.IsLoadingScene || stm.IsTransitionInProgress || stm.IsWorldSuspended)) return;
                }
                catch (Exception) { return; }
                if (gm.PlayerStateMachine == null || !gm.PlayerStateMachine.gameObject.activeInHierarchy) return;
                Camera cam = gm.MainCamera != null ? gm.MainCamera : Camera.main;
                if (cam == null) return;
                if (role == LobbyRole.Host)
                {
                    if (gm.PlayerStateMachine != null) DrawNameplateFor(cam, 0, gm.PlayerStateMachine.transform);
                    for (byte id = 1; id < ProtocolConstants.MaxPlayers; id++)
                    {
                        var h = PlayerCloneService.Find(id);
                        if (h != null && h.Machine != null) DrawNameplateFor(cam, id, h.Machine.transform);
                    }
                }
                else if (role == LobbyRole.Guest)
                {
                    byte self = OnlineRuntime.LocalPlayerIdValue;
                    for (byte id = 0; id < ProtocolConstants.MaxPlayers; id++)
                    {
                        var target = id == self ? gm.PlayerStateMachine.transform : CoopRemotePlayerView.GetVisibleTransform(id);
                        DrawNameplateFor(cam, id, target);
                    }
                }
            }
            catch (Exception) { }
        }

        private void DrawNameplateFor(Camera cam, byte playerId, Transform target)
        {
            if (target == null || !target.gameObject.activeInHierarchy) return;
            var t = _theme;
            Vector3 world = target.position + Vector3.up * 1.55f;
            Vector3 sp = cam.WorldToScreenPoint(world);
            if (sp.z <= 0f) return;
            float sx = sp.x;
            float sy = Screen.height - sp.y;
            string name = OnlineRuntime.GetPlayerDisplayName(playerId);
            Color col = PlayerColor(playerId);
            float nameW = t.Text.MeasureWidth(name, FixedScale);
            const float gap = 8f, barsW = 26f, panelH = 38f;
            float totalW = nameW + gap + barsW;
            float bx = sx - totalW * 0.5f;
            float by = sy - panelH;

            var prev = GUI.color;
            GUI.color = new Color(0.08f, 0.07f, 0.11f, 0.45f); // 半透明灰色底纹
            GUI.DrawTexture(new Rect(bx - 6f, by - 2f, totalW + 12f, panelH + 4f), Texture2D.whiteTexture);
            GUI.color = prev;
            t.Text.DrawSingle(bx, by, name, FixedScale, col, nameW + 4f);

            int bars = Mathf.Clamp(OnlineRuntime.GetSignalBars(playerId), 0, 4);
            float barsX = bx + nameW + gap;
            float baseY = by + panelH + 1f;
            for (int i = 0; i < 4; i++)
            {
                float bh = 6f + i * 4f;
                GUI.color = i < bars ? new Color(0.95f, 0.92f, 0.86f, 1f) : new Color(0.55f, 0.53f, 0.62f, 0.40f);
                GUI.DrawTexture(new Rect(barsX + i * 7f, baseY - bh, 5f, bh), Texture2D.whiteTexture);
            }
            GUI.color = prev;

            if (OnlineRuntime.TryGetPlayerBubble(playerId, out var text, out _))
            {
                text = ChatLog.EscapeRichText(text);
                float maxW = 340f;
                float th = t.Text.MeasureHeight(text, FixedScale, maxW);
                float textW = Mathf.Min(maxW, t.Text.MeasureWidth(text, FixedScale));
                float bw = textW + 16f;
                float bh = th + 12f;
                float bxx = sx - bw * 0.5f;
                float byy = by - 8f - bh;
                GUI.color = new Color(0.08f, 0.07f, 0.11f, 0.55f);
                GUI.DrawTexture(new Rect(bxx, byy, bw, bh), Texture2D.whiteTexture);
                GUI.color = prev;
                t.Text.DrawWrapped(bxx + 8f, byy + 6f, text, FixedScale, maxW, col); // 消息文字用该玩家颜色
            }
        }

        // ------------------------------------------------------------------ 游戏内召集 HUD（始终可用，不需要打开大厅）

        private void TryQuickGatherKey()
        {
            if (OnlineRuntime.PendingInvite != null && Time.unscaledTime < OnlineRuntime.PendingInviteDeadline)
            {
                OnlineRuntime.RespondInviteFromUi(true);
                return;
            }
            if (OnlineRuntime.SelfInBossFight) OnlineRuntime.RequestGatherFromUi();
        }

        private void DrawGatherHud()
        {
            _gatherHitRects.Clear();
            if (OnlineRuntime.Role == LobbyRole.None) return;
            if (!OnlineRuntime.LocalInGameplay)
            {
                if (OnlineRuntime.ShowChallengeEntryNotice) DrawGatherNotice(18f, 80f, GatherHudWidth());
                return;
            }
            bool canCancelGather = OnlineRuntime.CanCancelGather;
            if (!canCancelGather && !OnlineRuntime.SelfInBossFight && !OnlineRuntime.CanGoToBoss && OnlineRuntime.PendingInvite == null &&
                !OnlineRuntime.CatchUpCanUse && !OnlineRuntime.CatchUpForceActive &&
                string.IsNullOrEmpty(OnlineRuntime.GatherNotice)) return;
            var t = _theme;
            float u = U;
            float x = 18f;
            float y = 80f;
            float w = GatherHudWidth();

            var inv = OnlineRuntime.PendingInvite;
            if (inv != null && Time.unscaledTime < OnlineRuntime.PendingInviteDeadline)
            {
                float rem = Mathf.Max(0f, OnlineRuntime.PendingInviteDeadline - Time.unscaledTime);
                string shortcut = HudShortcut(GamepadAction.GatherAccept, "Q");
                string prompt = Localization.T("hud.gather_invite", OnlineRuntime.GetPlayerDisplayName(inv.Summoner),
                    Number(rem), Hex(PixelTheme.ColGold), LineBreak, shortcut);
                string accept = Localization.T("ui.with_shortcut", Localization.T("key.accept_summon"), shortcut);
                y += DrawHudPrompt(x, y, w, prompt, accept, Localization.T("ui.lobby.deny"), OnlineRuntime.RespondInviteFromUi) + 8f * u;
            }

            bool canSummon = OnlineRuntime.SelfInBossFight || canCancelGather;
            bool canGoToBoss = OnlineRuntime.CanGoToBoss;
            if (canSummon || canGoToBoss)
            {
                float gap = 12f * u;
                float bw = Mathf.Min(250f * u, canSummon && canGoToBoss ? (w - gap) * 0.5f : w);
                float activeRem = OnlineRuntime.ActiveGatherRemaining;
                string summon = canCancelGather ? Localization.T("hud.gather_cancel", Number(activeRem))
                    : activeRem > 0f ? Localization.T("hud.gather_active", Number(activeRem))
                    : Localization.T("ui.with_shortcut", Localization.T("hud.summon_teammates"), "Q");
                string boss = Localization.T("hud.go_to_boss");
                float height = Mathf.Max(canSummon ? ButtonHeight(bw, summon) : 0f, canGoToBoss ? ButtonHeight(bw, boss) : 0f);
                if (canSummon)
                {
                    var rect = new Rect(x, y, bw, height);
                    _gatherHitRects.Add(rect);
                    if (Button(rect, summon, canCancelGather || activeRem <= 0f))
                    {
                        if (canCancelGather) OnlineRuntime.CancelGatherFromUi();
                        else OnlineRuntime.RequestGatherFromUi();
                    }
                }
                if (canGoToBoss)
                {
                    var rect = new Rect(canSummon ? x + bw + gap : x, y, bw, height);
                    _gatherHitRects.Add(rect);
                    if (Button(rect, boss)) OnlineRuntime.GoToBossFromUi();
                }
                y += height + 8f * u;
            }

            if (OnlineRuntime.CatchUpCanUse)
            {
                string lbl = OnlineRuntime.CatchUpRemainingUses < 0 ? Localization.T("hud.catch_up_unlimited")
                    : Localization.T("hud.catch_up_remaining", OnlineRuntime.CatchUpRemainingUses);
                if (OnlineRuntime.CatchUpGap > 0)
                    lbl += " · " + Localization.T("hud.catch_up_gap", OnlineRuntime.CatchUpGap);
                float cw = Mathf.Min(360f * u, w);
                var r = new Rect(x, y, cw, ButtonHeight(cw, lbl));
                _gatherHitRects.Add(r);
                if (Button(r, lbl)) OnlineRuntime.RequestCatchUpFromUi();
                y += r.height + 8f * u;
            }
            if (OnlineRuntime.CatchUpForceActive)
            {
                string ftxt = Localization.T("hud.force_countdown", Number(OnlineRuntime.CatchUpForceRemaining, "0.0"), OnlineRuntime.CatchUpGap);
                float innerWf = w - 24f * u;
                float fh = t.Text.MeasureHeight(ftxt, PanelScale, innerWf);
                var fr = new Rect(x, y, w, fh + 16f * u);
                GUI.Box(fr, GUIContent.none, t.Box);
                _gatherHitRects.Add(fr);
                t.Text.DrawWrapped(x + 12f * u, y + 8f * u, ftxt, PanelScale, innerWf, PixelTheme.ColText);
                y += fr.height + 8f * u;
            }

            DrawGatherNotice(x, y, w);
        }

        private float GatherHudWidth() => Mathf.Min(600f * U, Mathf.Max(220f, Screen.width - 36f));

        private void DrawGatherNotice(float x, float y, float width)
        {
            if (Time.unscaledTime >= OnlineRuntime.GatherNoticeUntil) return;
            string notice = OnlineRuntime.GatherNotice;
            if (string.IsNullOrEmpty(notice)) return;
            var theme = _theme;
            float u = U;
            float innerWidth = width - 24f * u;
            float height = theme.Text.MeasureHeight(notice, PanelScale, innerWidth);
            var rect = new Rect(x, y, width, height + 16f * u);
            GUI.Box(rect, GUIContent.none, theme.Box);
            _gatherHitRects.Add(rect);
            theme.Text.DrawWrapped(x + 12f * u, y + 8f * u, notice, PanelScale, innerWidth, PixelTheme.ColText);
        }

        private void DrawCutsceneHud()
        {
            if (Event.current.type != EventType.Repaint) return;
            var state = OnlineRuntime.CutsceneHud;
            if (!state.HasActiveGate && !state.HasNotice) return;

            float width = Mathf.Min(700f * U, (Screen.width - 36f) * 0.48f);
            if (width <= 24f * U) return;
            float bottom = Screen.height - Mathf.Max(18f, Screen.height * 0.13f);
            if (state.Notice == CutsceneHudNotice.TimedOut)
                bottom = DrawCutsceneHudLine(Localization.T("hud.cutscene_timeout"), PixelTheme.ColGold, width, bottom);
            else if (state.Notice == CutsceneHudNotice.Playing)
                bottom = DrawCutsceneHudLine(Localization.T("hud.cutscene_playing"), PixelTheme.ColTeal, width, bottom);
            if (!state.HasActiveGate) return;

            int seconds = Mathf.CeilToInt(state.RemainingSeconds);
            if (state.Phase == CutsceneHudPhase.Ready)
                bottom = DrawCutsceneHudLine(Localization.T("hud.cutscene_ready", state.TriggeredCount, state.ExpectedCount), PixelTheme.ColTeal, width, bottom);
            else if (state.ExpectedCount == 0)
                bottom = DrawCutsceneHudLine(Localization.T("hud.cutscene_waiting_teammates", seconds), PixelTheme.ColText, width, bottom);
            else
            {
                string waiting = CutsceneSync.HasLocalTrigger(state.Key)
                    ? Localization.T("hud.cutscene_waiting", state.TriggeredCount, state.ExpectedCount, seconds)
                    : Localization.T("hud.cutscene_teammate_waiting", state.TriggeredCount, state.ExpectedCount, seconds);
                DrawCutsceneHudLine(waiting, PixelTheme.ColText, width, bottom);
            }
        }

        private float DrawCutsceneHudLine(string text, Color color, float width, float bottom)
        {
            var t = _theme;
            float u = U;
            float innerW = width - 24f * u;
            float h = t.Text.MeasureHeight(text, PanelScale, innerW) + 20f * u;
            var rect = new Rect(Screen.width - width - 18f, bottom - h, width, h);
            t.Box.Draw(rect, GUIContent.none, false, false, false, false);
            t.Text.DrawWrapped(rect.x + 12f * u, rect.y + 10f * u, text, PanelScale, innerW, color);
            return rect.y - 8f * u;
        }

        private void DrawJoinRequestHud(float respawnHudHeight)
        {
            if (Event.current.type == EventType.Repaint) _displayedJoinRequest = OnlineRuntime.PendingJoinRequest;
            var request = _displayedJoinRequest;
            if (request == null) return;
            float u = U;
            string remaining = Math.Max(0, request.Deadline - Time.unscaledTime).ToString("0", CultureInfo.InvariantCulture);
            string approveShortcut = HudShortcut(GamepadAction.JoinRequestApprove, "Y");
            string denyShortcut = HudShortcut(GamepadAction.JoinRequestReject, "N");
            string prompt = Localization.T("hud.join_request", SteamGateway.GetPersonaName(request.SteamId), remaining,
                Hex(PixelTheme.ColGold), Hex(PixelTheme.ColDanger), LineBreak, approveShortcut, denyShortcut);
            float w = Mathf.Min(620f * u, Mathf.Max(240f, Screen.width - 40f));
            float x = (Screen.width - w) * 0.5f;
            float y = 96f;
            // 与死亡/召集 HUD 错开一点（避免重叠时看不清）
            if (respawnHudHeight > 0f) y += respawnHudHeight + 8f * u;
            string approve = Localization.T("ui.with_shortcut", Localization.T("ui.lobby.approve"), approveShortcut);
            string deny = Localization.T("ui.with_shortcut", Localization.T("ui.lobby.deny"), denyShortcut);
            DrawHudPrompt(x, y, w, prompt, approve, deny, accept => OnlineRuntime.RespondJoinRequestFromUi(request, accept));
        }

        private float DrawHudPrompt(float x, float y, float width, string prompt, string approve, string deny, Action<bool> respond)
        {
            float pad = 12f * U;
            float gap = 8f * U;
            float innerW = width - 2f * pad;
            float approveW = (innerW - gap) * 0.55f;
            float denyW = innerW - gap - approveW;
            float textH = MeasureHeight(prompt, innerW);
            float buttonH = Mathf.Max(ButtonHeight(approveW, approve), ButtonHeight(denyW, deny));
            float h = pad + textH + gap + buttonH + pad;
            var box = new Rect(x, y, width, h);
            GUI.Box(box, GUIContent.none, _theme.Box);
            _gatherHitRects.Add(box);
            _theme.Text.DrawWrapped(x + pad, y + pad, prompt, PanelScale, innerW, PixelTheme.ColText);
            float by = y + pad + textH + gap;
            if (Button(new Rect(x + pad, by, approveW, buttonH), approve)) respond(true);
            if (Button(new Rect(x + pad + approveW + gap, by, denyW, buttonH), deny, true, true)) respond(false);
            return h;
        }

        private static readonly List<byte> _voiceSpeakScratch = new List<byte>(4);
        private static readonly List<byte> _voicePeerScratch = new List<byte>(4);

        private void DrawVoiceHud()
        {
            if (!InariOnlinePlugin.Cfg.VoiceEnabled.Value || !OnlineRuntime.VoiceAllowed || !OnlineRuntime.LocalInGameplay) return;
            bool rec = VoiceEngine.IsRecording;
            _voiceSpeakScratch.Clear();
            VoiceEngine.GetSpeakingSenders(_voiceSpeakScratch);
            if (!rec && !VoiceEngine.SelfMuted && _voiceSpeakScratch.Count == 0) return;
            var t = _theme;
            var statuses = new List<string>(_voiceSpeakScratch.Count + 1);
            if (VoiceEngine.SelfMuted) statuses.Add(Localization.T("hud.voice_muted"));
            else if (rec) statuses.Add(Localization.T("hud.voice_speaking"));
            foreach (byte sender in _voiceSpeakScratch) statuses.Add(Localization.T("hud.voice_peer_speaking", $"P{sender}"));
            string text = string.Join("  ·  ", statuses);
            int scale = FixedScale;
            float u = scale / 2f;
            float maxW = Mathf.Max(1f, Screen.width - LauncherRect.xMax - 36f - 28f * u);
            float innerW = Mathf.Min(maxW, t.Text.MeasureWidth(text, scale) + 1f);
            float w = innerW + 28f * u;
            float h = t.Text.MeasureHeight(text, scale, innerW) + 16f * u;
            var r = new Rect(Screen.width - w - 18f, 16f, w, h);
            GUI.Box(r, GUIContent.none, t.Box);
            t.Text.DrawWrapped(r.x + 14f * u, r.y + 8f * u, text, scale, innerW, PixelTheme.ColGold);
        }

        private float DrawRespawnHud()
        {
            if (!RespawnRuleRuntime.WaitingRespawn || OnlineRuntime.Role == LobbyRole.None || !OnlineRuntime.LocalInGameplay) return 0f;
            var t = _theme;
            float u = U;
            string text = RespawnRuleRuntime.Spectating
                ? Localization.T("hud.death_spectate")
                : Localization.T("hud.death_respawn", Number(RespawnRuleRuntime.Remaining, "0.0"), RespawnRuleRuntime.DeathCount);
            float w = Mathf.Min(640f * u, Mathf.Max(220f, Screen.width - 40f));
            float innerW = w - 24f * u;
            float th = t.Text.MeasureHeight(text, PanelScale, innerW);
            float h = th + 20f * u;
            float x = (Screen.width - w) * 0.5f;
            float y = 96f;
            var r = new Rect(x, y, w, h);
            GUI.Box(r, GUIContent.none, t.Box);
            _gatherHitRects.Add(r);
            t.Text.DrawWrapped(x + 12f * u, y + 10f * u, text, PanelScale, innerW, PixelTheme.ColText);
            return h;
        }

        private void ToggleStorySetting(BepInEx.Configuration.ConfigEntry<bool> entry, bool isRoomRule)
        {
            entry.Value = !entry.Value;
            InariOnlinePlugin.Cfg.Save();
            OnlineRuntime.OnLocalSettingsChanged();
            if (isRoomRule) OnlineRuntime.UpdateHostRulesFromUi();
            bool enabled = entry.Value;
            ShowToast(() => isRoomRule ? Localization.T("settings.story.shared_host", OnOff(enabled))
                : Localization.T("settings.story.sync", OnOff(enabled)));
        }

        // ------------------------------------------------------------------ 绘制辅助（正文 2x，标题 3x）

        private static string Hex(Color c) => ColorUtility.ToHtmlStringRGB(c);
        private static string Gold(string s) => $"<color=#{Hex(PixelTheme.ColGold)}>{s}</color>";
        private static string Teal(string s) => $"<color=#{Hex(PixelTheme.ColTeal)}>{s}</color>";
        private static string Muted(string s) => $"<color=#{Hex(PixelTheme.ColMuted)}>{s}</color>";
        private static string Danger(string s) => $"<color=#{Hex(PixelTheme.ColDanger)}>{s}</color>";
        private static string Success(string s) => $"<color=#{Hex(PixelTheme.ColSuccess)}>{s}</color>";
        private static string Dim(string s) => $"<color=#{Hex(PixelTheme.ColDim)}>{s}</color>";
        private static string OnOff(bool enabled) => enabled ? Localization.T("common.on") : Localization.T("common.off");
        private static string Number(float value, string format = "0") => value.ToString(format, CultureInfo.InvariantCulture);

        private Rect FitPanel(Rect rect, float contentHeight, float hintHeight)
        {
            rect.width = WinW;
            rect.x = Mathf.Clamp(rect.x, WindowMargin, Mathf.Max(WindowMargin, Screen.width - rect.width - WindowMargin));
            float minHeight = Mathf.Max(120f, 2f * GroupY + hintHeight + BtnH);
            rect.y = Mathf.Clamp(rect.y, WindowMargin, Mathf.Max(WindowMargin, Screen.height - minHeight - WindowMargin));
            rect.height = Mathf.Min(Mathf.Max(minHeight, contentHeight + 2f * GroupY + hintHeight), Screen.height - rect.y - WindowMargin);
            return rect;
        }

        private void BeginPanel(GamepadPanel panel, Rect window, ref Vector2 scroll, float contentHeight, GamepadUiFocus focus = null)
        {
            _panelHint = ActivePanelHint(panel);
            _panelHintHeight = MeasurePanelHint(_panelHint);
            _panelViewportHeight = Mathf.Max(1f, window.height - 2f * GroupY - _panelHintHeight);
            var viewport = new Rect(GroupX, GroupY, ContentW + ScrollbarWidth, _panelViewportHeight);
            var content = new Rect(0f, 0f, ContentW, Mathf.Max(_panelViewportHeight, contentHeight));
            scroll = GUI.BeginScrollView(viewport, scroll, content, false, false, GUIStyle.none, GUI.skin.verticalScrollbar);
            BeginFocusLayout(panel, focus);
        }

        private void FinishPanel(GamepadPanel panel, float y, ref float contentHeight, ref Vector2 scroll)
        {
            contentHeight = y + 4f * U;
            var activate = FinishFocusLayout(panel, contentHeight, ref scroll);
            GUI.EndScrollView();
            if (_panelHint != null)
                _theme.Text.DrawWrapped(GroupX, GroupY + _panelViewportHeight + 6f * U, _panelHint, HintScale, ContentW, PixelTheme.ColMuted);
            GUI.DragWindow(new Rect(0f, 0f, WinW, 34f));
            activate?.Invoke();
        }

        private float MeasureHeight(string text, float width) => _theme.Text.MeasureHeight(text, PanelScale, width);

        private float Label(float x, ref float y, float width, string text, int scale = -1, Color? color = null, float gap = 4f)
        {
            if (scale < 0) scale = PanelScale;
            float h = _theme.Text.DrawWrapped(x, y, text, scale, width, color ?? PixelTheme.ColText);
            y += h + gap * U;
            return h;
        }

        private float Box(float x, ref float y, float width, params string[] lines)
        {
            float inner = width - 24f * U;
            float textH = 0f;
            foreach (var l in lines) textH += MeasureHeight(l, inner) + 2f * U;
            float boxH = textH + 18f * U;
            GUI.Box(new Rect(x, y, width, boxH), GUIContent.none, _theme.Box);
            float cy = y + 9f * U;
            foreach (var l in lines)
            {
                float lh = _theme.Text.DrawWrapped(x + 12f * U, cy, l, PanelScale, inner, PixelTheme.ColText);
                cy += lh + 2f * U;
            }
            y += boxH + 8f * U;
            return boxH;
        }

        private float ButtonHeight(float width, string text) =>
            Mathf.Max(BtnH, MeasureHeight(text, Mathf.Max(1f, width - 16f * U)) + 12f * U);

        private bool Button(Rect r, string text, bool enabled = true, bool danger = false, bool selected = false)
        {
            bool hover = enabled && r.Contains(Event.current.mousePosition);
            var style = !enabled ? _theme.ButtonDisabled : hover ? _theme.ButtonHover : selected ? _theme.ButtonActive : _theme.Button;
            bool clicked = GUI.Button(r, GUIContent.none, style) && enabled;
            Color col = !enabled ? PixelTheme.ColDim : danger ? PixelTheme.ColDanger : selected ? PixelTheme.ColGold : PixelTheme.ColText;
            DrawCentered(r, text, PanelScale, col, 16f * U);
            return clicked;
        }

        private void DrawCentered(Rect rect, string text, int scale, Color color, float padding)
        {
            var font = _theme.Text;
            float w = Mathf.Min(Mathf.Max(1f, rect.width - padding), font.MeasureWidth(text, scale) + 1f);
            float h = font.MeasureHeight(text, scale, w);
            font.DrawWrapped(rect.x + (rect.width - w) * 0.5f, rect.y + (rect.height - h) * 0.5f, text, scale, w, color);
        }

        private void DrawHeader(ref float y, float width, string shortcut)
        {
            int ts = Mathf.Clamp(PanelScale + 1, 2, 3); // 1x→2, 2x/3x→3（标题也随字号缩小）
            string title = Localization.T("ui.launcher.title");
            string hint = Localization.T("ui.close_shortcut", shortcut);
            var font = _theme.Text;
            float hintW = Mathf.Min(width * 0.36f, font.MeasureWidth(hint, PanelScale) + 1f);
            float titleW = width - hintW - 12f * U;
            float titleH = font.DrawWrapped(0f, y, title, ts, titleW, PixelTheme.ColGold);
            float hintH = font.MeasureHeight(hint, PanelScale, hintW);
            font.DrawWrapped(width - hintW, y + Mathf.Max(0f, (titleH - hintH) * 0.5f), hint, PanelScale, hintW, PixelTheme.ColMuted);
            y += Mathf.Max(titleH, hintH) + 2f * U;
        }

        private void ShowToast(Func<string> message, float seconds = 3.5f)
        {
            _toast = message;
            _toastUntil = Time.unscaledTime + seconds;
        }

        // ------------------------------------------------------------------ F8 联机大厅（面向玩家，不展示技术细节）

        private static string RoomVisibility() => OnlineRuntime.RoomIsPublic
            ? Localization.T("ui.lobby.visibility_public") : Localization.T("ui.lobby.visibility_private");

        private static string RoomPasswordAction() => OnlineRuntime.RoomPasswordSet
            ? Localization.T("ui.lobby.password_change") : Localization.T("ui.lobby.password_set");

        private static string RoomIncompatibility(LobbySummary room)
        {
            // SteamLobbyService currently supplies the reason as text for incompatible rooms.
            string reason = room.Incompatibility ?? string.Empty;
            if (reason.Contains("协议", StringComparison.Ordinal)) return Localization.T("ui.lobby.protocol_mismatch");
            if (reason.Contains("模式", StringComparison.Ordinal)) return Localization.T("ui.lobby.mode_mismatch");
            if (reason.Contains("游戏版本", StringComparison.Ordinal)) return Localization.T("ui.lobby.build_mismatch");
            if (reason.Contains("房主", StringComparison.Ordinal)) return Localization.T("session.host_left");
            return Localization.T("ui.lobby.unavailable");
        }

        private void JoinWithCode()
        {
            if (ulong.TryParse(_joinCodeText, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code != 0)
            {
                _invalidJoinCode = false;
                OnlineRuntime.JoinFromUi(code);
            }
            else _invalidJoinCode = true;
        }

        private void DrawLobby(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var lobby = OnlineRuntime.Lobby;
            float W = ContentW;
            float y = 0f;
            bool showingFriends = ShowingFriends;
            var panel = showingFriends ? GamepadPanel.Friends : GamepadPanel.Lobby;
            _lobbyFocus.SetTab(showingFriends ? 1 : 0);
            BeginPanel(panel, _lobbyRect, ref _lobbyScroll, _lobbyContentHeight, _lobbyFocus);

            DrawHeader(ref y, W, "F8");
            Label(0f, ref y, W, Teal(Localization.T("ui.launcher.online_panel")), PanelScale, null, 10f);
            if (_toast != null && Time.unscaledTime < _toastUntil)
            {
                Box(0f, ref y, W, Gold(Localization.T("ui.lobby.toast", _toast())));
            }

            if (!plugin.OnlineEntryAvailable)
            {
                Box(0f, ref y, W, Danger(Localization.T("gate.online_disabled")), OnlineRuntime.Status);
                FinishPanel(panel, y, ref _lobbyContentHeight, ref _lobbyScroll);
                return;
            }
            if (!OnlineRuntime.OnlineEntryReady)
            {
                Box(0f, ref y, W, Localization.T("ui.lobby.connecting_steam"), Localization.T("ui.lobby.steam_login_hint"));
                FinishPanel(panel, y, ref _lobbyContentHeight, ref _lobbyScroll);
                return;
            }

            var role = OnlineRuntime.Role;
            if (showingFriends)
            {
                if (Time.unscaledTime >= _nextFriendsRefresh)
                {
                    _nextFriendsRefresh = Time.unscaledTime + 1f;
                    _friends = OnlineRuntime.GetFriendsForInvite();
                }
                DrawFriendList(ref y, W);
                FinishPanel(panel, y, ref _lobbyContentHeight, ref _lobbyScroll);
                return;
            }

            if (role == LobbyRole.None)
            {
                float half = (W - 12f * U) / 2f;
                string visibility = Localization.T("settings.room.new_visibility", RoomVisibility());
                string password = Localization.T("settings.room.new_password", RoomPasswordAction());
                float height = Mathf.Max(ButtonHeight(half, visibility), ButtonHeight(half, password));
                FocusButton("new-room-visibility", new Rect(0f, y, half, height), visibility,
                    OnlineRuntime.ToggleRoomVisibilityFromUi, !OnlineRuntime.Busy);
                FocusButton("new-room-password", new Rect(half + 12f * U, y, half, height), password,
                    () => OpenPrompt(() => Localization.T("prompt.new_room_password", LineBreak), PromptTextKind.RoomPassword,
                        OnlineRuntime.SetRoomPasswordFromUi), !OnlineRuntime.Busy);
                y += height + 10f * U;
                string create = Localization.T("ui.launcher.create_room");
                string search = Localization.T("ui.launcher.search_rooms");
                height = Mathf.Max(ButtonHeight(half, create), ButtonHeight(half, search));
                FocusButton("create-room", new Rect(0f, y, half, height), create, OnlineRuntime.HostFromUi, !OnlineRuntime.Busy);
                FocusButton("search-rooms", new Rect(half + 12f * U, y, half, height), search, OnlineRuntime.SearchFromUi, !OnlineRuntime.Busy);
                y += height + 10f * U;
                Label(0f, ref y, W, Muted(OnlineRuntime.RoomIsPublic
                    ? Localization.T("ui.lobby.public_room_hint") : Localization.T("ui.lobby.private_room_hint")), PanelScale, null, 8f);

                string join = Localization.T("ui.launcher.join");
                float joinW = Mathf.Min(W * 0.4f, Mathf.Max(118f * U, t.Text.MeasureWidth(join, PanelScale) + 18f * U));
                float fieldW = W - joinW - 12f * U;
                Label(0f, ref y, W, Gold(Localization.T("ui.lobby.join_with_code")), PanelScale, null, 4f);
                var codeField = new Rect(0f, y, fieldW, BtnH);
                DrawInlineJoinCode(codeField);
                RegisterFocus("join-code", codeField, true, OpenJoinCodePrompt);
                height = ButtonHeight(joinW, join);
                FocusButton("join-with-code", new Rect(fieldW + 12f * U, y, joinW, height), join,
                    JoinWithCode, _joinCodeText.Length >= 6 && !OnlineRuntime.Busy);
                y += height + 10f * U;
                Label(0f, ref y, W, Muted(Localization.T("ui.lobby.join_code_hint")), PanelScale, null, 8f);
                if (_invalidJoinCode) Label(0f, ref y, W, Danger(Localization.T("error.invalid_join_code")), PanelScale, null, 6f);

                string status = OnlineRuntime.Status;
                if (!string.IsNullOrEmpty(status) && !OnlineRuntime.IsSteamReadyStatus)
                {
                    Box(0f, ref y, W, OnlineRuntime.Busy ? Teal(status) : status);
                }
                Label(0f, ref y, W, Gold(Localization.T("ui.lobby.search_results", Muted(OnlineRuntime.SearchResults.Count.ToString(CultureInfo.InvariantCulture)))), PanelScale, null, 6f);
                int shown = 0;
                foreach (var s in OnlineRuntime.SearchResults)
                {
                    if (++shown > 5) break;
                    string stateText = s.State == "playing" ? Localization.T("ui.lobby.status_in_game") : Localization.T("ui.lobby.status_waiting");
                    string lockText = s.HasPassword ? Gold(Localization.T("ui.lobby.password_protected")) : Muted(Localization.T("ui.lobby.no_password"));
                    bool kickedHere = OnlineRuntime.IsKickedFromLobby(s.LobbyId);
                    string compat = kickedHere ? Teal(Localization.T("ui.lobby.requires_approval"))
                        : s.Compatible ? Success(Localization.T("ui.lobby.can_join")) : Danger(RoomIncompatibility(s));
                    string detail = Localization.T("ui.lobby.search_result", s.HostName ?? string.Empty, s.Members, s.MaxPlayers, stateText, lockText, compat);
                    string action = kickedHere ? Localization.T("ui.lobby.request_join") : join;
                    float buttonW = Mathf.Min(W * 0.4f, Mathf.Max(108f * U, t.Text.MeasureWidth(action, PanelScale) + 18f * U));
                    float buttonH = ButtonHeight(buttonW, action);
                    float textW = W - buttonW - 32f * U;
                    float textH = MeasureHeight(detail, textW);
                    height = Mathf.Max(textH, buttonH) + 12f * U;
                    var row = new Rect(0f, y, W, height);
                    GUI.Box(row, GUIContent.none, t.Box);
                    t.Text.DrawWrapped(12f * U, y + (height - textH) * 0.5f, detail, PanelScale, textW, PixelTheme.ColText);
                    FocusButton($"public-room/{s.LobbyId}", new Rect(W - buttonW - 8f * U, y + (height - buttonH) * 0.5f, buttonW, buttonH), action, () =>
                    {
                        if (s.HasPassword)
                        {
                            ulong targetId = s.LobbyId;
                            string hostName = s.HostName ?? string.Empty;
                            OpenPrompt(() => Localization.T("prompt.join_host_room", hostName), PromptTextKind.JoinPassword,
                                pwd => OnlineRuntime.JoinFromUi(targetId, pwd));
                        }
                        else OnlineRuntime.JoinFromUi(s.LobbyId, null);
                    }, s.Compatible && !OnlineRuntime.Busy, focusBounds: row);
                    y += height + 6f * U;
                }
                if (OnlineRuntime.SearchResults.Count == 0)
                {
                    Box(0f, ref y, W, Dim(Localization.T("ui.lobby.no_public_rooms")));
                }
                FocusButtonRow("settings", ref y, Mathf.Min(W, 260f * U), Localization.T("ui.launcher.settings"), OpenSettings);
            }
            else if (role == LobbyRole.Host && lobby != null)
            {
                Label(0f, ref y, W, Teal(Localization.T("ui.lobby.room_created")), PanelScale, null, 6f);
                Box(0f, ref y, W, Localization.T("ui.lobby.join_code_value", Gold(lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture))));
                string visibility = OnlineRuntime.RoomIsPublic ? Localization.T("ui.lobby.public_summary") : Localization.T("ui.lobby.private_summary");
                string password = OnlineRuntime.RoomPasswordSet ? Localization.T("ui.lobby.password_protected") : Localization.T("ui.lobby.no_password");
                Label(0f, ref y, W, Muted(Localization.T("ui.lobby.room_summary", visibility, password)), PanelScale, null, 6f);
                float third = (W - 24f * U) / 3f;
                string copy = Localization.T("ui.launcher.copy_join_code");
                string invite = Localization.T("ui.launcher.invites");
                string close = Localization.T("ui.lobby.close_room");
                float height = Mathf.Max(ButtonHeight(third, copy), ButtonHeight(third, invite), ButtonHeight(third, close));
                FocusButton("copy-join-code", new Rect(0f, y, third, height), copy, () =>
                {
                    GUIUtility.systemCopyBuffer = lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture);
                    _invalidJoinCode = false;
                    ShowToast(() => Localization.T("ui.lobby.join_code_copied"));
                });
                FocusButton("open-friends", new Rect(third + 12f * U, y, third, height), invite, () =>
                {
                    _friends = OnlineRuntime.GetFriendsForInvite();
                    _showFriendList = true;
                    _lobbyScroll = Vector2.zero;
                });
                FocusButton("close-room", new Rect((third + 12f * U) * 2f, y, third, height), close,
                    () => OnlineRuntime.LeaveFromUi(), !OnlineRuntime.Busy, danger: true);
                y += height + 10f * U;
                if (_invalidJoinCode) Label(0f, ref y, W, Muted(Localization.T("error.invalid_join_code")), PanelScale, null, 4f);
                if (!string.IsNullOrEmpty(OnlineRuntime.LastInviteMessage)) Label(0f, ref y, W, Teal(OnlineRuntime.LastInviteMessage), PanelScale, null, 4f);
                DrawMembers(lobby, ref y, W, true);
                float sh = (W - 12f * U) / 2f;
                string cutscene = Localization.T("settings.story.shared", CutsceneSync.Available ? OnOff(OnlineRuntime.RoomCoopCutscene) : Localization.T("common.unsupported"));
                string sync = Localization.T("settings.story.sync", OnOff(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value));
                height = Mathf.Max(ButtonHeight(sh, cutscene), ButtonHeight(sh, sync));
                FocusButton("shared-story", new Rect(0f, y, sh, height), cutscene,
                    () => ToggleStorySetting(InariOnlinePlugin.Cfg.CoopCutsceneAllPlayers, true), CutsceneSync.Available);
                FocusButton("sync-story", new Rect(sh + 12f * U, y, sh, height), sync,
                    () => ToggleStorySetting(InariOnlinePlugin.Cfg.SyncStoryWithHost, false));
                y += height + 10f * U;
                Label(0f, ref y, W, Muted(Localization.T("settings.story.host_hint")), PanelScale, null, 6f);
                FocusButtonRow("settings", ref y, Mathf.Min(W, 260f * U), Localization.T("ui.launcher.settings"), OpenSettings);
                string status;
                string sub;
                if (OnlineRuntime.HostInGame || (OnlineRuntime.HostInLoading && OnlineRuntime.HostPeerCount > 0))
                {
                    status = OnlineRuntime.HostInGame
                        ? Success(Localization.T("ui.lobby.host_in_game"))
                        : Teal(Localization.T("ui.lobby.waiting_for_guest_load"));
                    sub = Muted(Localization.T("ui.lobby.guest_auto_enters"));
                }
                else
                {
                    status = OnlineRuntime.HostPeerCount > 0
                        ? Success(Localization.T("ui.lobby.guests_connected", OnlineRuntime.HostPeerCount + 1, lobby.MaxPlayers))
                        : Localization.T("ui.lobby.waiting_for_guests");
                    sub = Muted(OnlineRuntime.HostPeerCount > 0 ? Localization.T("ui.lobby.host_can_start") : Localization.T("ui.lobby.guest_auto_connects"));
                }
                Box(0f, ref y, W, status, sub);
                if (OnlineRuntime.ShowHostHandoffStatus) Box(0f, ref y, W, OnlineRuntime.Status);
            }
            else if (role == LobbyRole.Guest && lobby != null)
            {
                Label(0f, ref y, W, Teal(Localization.T("ui.lobby.joined_room")), PanelScale, null, 6f);
                DrawMembers(lobby, ref y, W);
                float gh = (W - 12f * U) / 2f;
                string sync = Localization.T("settings.story.sync", OnOff(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value));
                string shared = Localization.T("settings.story.shared_host", OnOff(OnlineRuntime.RoomCoopCutscene));
                float height = Mathf.Max(ButtonHeight(gh, sync), ButtonHeight(gh, shared));
                FocusButton("sync-story", new Rect(0f, y, gh, height), sync,
                    () => ToggleStorySetting(InariOnlinePlugin.Cfg.SyncStoryWithHost, false));
                var sharedBox = new Rect(gh + 12f * U, y, gh, height);
                GUI.Box(sharedBox, GUIContent.none, t.Box);
                DrawCentered(sharedBox, shared, PanelScale, PixelTheme.ColMuted, 16f * U);
                y += height + 10f * U;
                Label(0f, ref y, W, Muted(Localization.T("settings.story.sync_hint")), PanelScale, null, 6f);
                string leave = Localization.T("ui.lobby.leave_room");
                string enter = Localization.T("ui.launcher.enter_game");
                height = Mathf.Max(ButtonHeight(gh, leave), ButtonHeight(gh, enter));
                FocusButton("leave-room", new Rect(0f, y, gh, height), leave, () => OnlineRuntime.LeaveFromUi(), danger: true);
                if (OnlineRuntime.CanEnterGameFromPanel)
                    FocusButton("enter-game", new Rect(gh + 12f * U, y, gh, height), enter, OnlineRuntime.EnterGameFromPanel);
                y += height + 10f * U;
                if (OnlineRuntime.HandoffPasswordNeeded)
                    FocusButtonRow("handoff-room-password", ref y, W, Localization.T("ui.launcher.enter_room_password"), OnlineRuntime.OpenHandoffPasswordPrompt);
                string status;
                string sub;
                if (OnlineRuntime.CanEnterGameFromPanel)
                {
                    status = Teal(Localization.T("ui.lobby.host_started"));
                    sub = Muted(Localization.T("ui.lobby.enter_game_hint"));
                }
                else if (OnlineRuntime.GuestSaveEntryNotice is string notice)
                {
                    status = Teal(Localization.T("ui.lobby.guest_regular_save"));
                    sub = Muted(notice);
                }
                else if (OnlineRuntime.ClientInGame)
                {
                    status = Success(Localization.T("ui.lobby.guest_in_game"));
                    sub = Muted(Localization.T("ui.lobby.guest_in_game_hint"));
                }
                else if (OnlineRuntime.TunnelReady)
                {
                    status = Success(Localization.T("ui.launcher.waiting_for_host"));
                    sub = Muted(Localization.T("ui.lobby.guest_waiting_hint"));
                }
                else
                {
                    status = OnlineRuntime.Busy ? Localization.T("ui.lobby.joining_room") : OnlineRuntime.Status;
                    sub = Muted(Localization.T("ui.lobby.guest_connection_hint"));
                }
                Box(0f, ref y, W, status, sub);
                FocusButtonRow("settings", ref y, Mathf.Min(W, 260f * U), Localization.T("ui.launcher.settings"), OpenSettings);
            }

            FinishPanel(panel, y, ref _lobbyContentHeight, ref _lobbyScroll);
        }

        private void DrawFriendList(ref float y, float W)
        {
            var t = _theme;
            Label(0f, ref y, W, Gold(Localization.T("ui.launcher.invites")), PanelScale, null, 4f);
            Label(0f, ref y, W, Muted(Localization.T("ui.friends.invite_hint")), PanelScale, null, 8f);
            string invite = Localization.T("ui.friends.invite");
            float buttonW = Mathf.Min(W * 0.4f, Mathf.Max(116f * U, t.Text.MeasureWidth(invite, PanelScale) + 18f * U));
            float buttonH = ButtonHeight(buttonW, invite);
            float textW = W - buttonW - 32f * U;
            int shown = 0;
            foreach (var f in _friends)
            {
                if (++shown > 9) break;
                string status = f.PlayingThisGame ? Success(f.Status) : Muted(f.Status);
                float nameH = MeasureHeight(f.Name, textW);
                float height = Mathf.Max(nameH + MeasureHeight(status, textW), buttonH) + 12f * U;
                var row = new Rect(0f, y, W, height);
                GUI.Box(row, GUIContent.none, t.Box);
                t.Text.DrawWrapped(12f * U, y + 6f * U, f.Name, PanelScale, textW, PixelTheme.ColText);
                t.Text.DrawWrapped(12f * U, y + 6f * U + nameH, status, PanelScale, textW, PixelTheme.ColText);
                FocusButton($"invite-friend/{f.SteamId}", new Rect(W - buttonW - 8f * U, y + (height - buttonH) * 0.5f, buttonW, buttonH), invite, () =>
                {
                    if (OnlineRuntime.InviteFriend(f.SteamId)) ShowToast(() => Localization.T("ui.friends.invite_sent"));
                }, !OnlineRuntime.Busy, focusBounds: row);
                y += height + 6f * U;
            }
            if (_friends.Count == 0) Box(0f, ref y, W, Dim(Localization.T("ui.friends.empty")));
            else if (_friends.Count > 9) Label(0f, ref y, W, Muted(Localization.T("ui.friends.list_limit", 9, _friends.Count)), PanelScale, null, 6f);
            if (!string.IsNullOrEmpty(OnlineRuntime.LastInviteMessage)) Box(0f, ref y, W, Teal(OnlineRuntime.LastInviteMessage));
            FocusButtonRow("back-to-room", ref y, Mathf.Min(W, 220f * U), Localization.T("ui.lobby.back_to_room"), CloseFriendList);
        }

        private void DrawMembers(SteamLobbyService lobby, ref float y, float W, bool allowKick = false)
        {
            var t = _theme;
            var members = lobby.GetMembers();
            Label(0f, ref y, W, Gold(Localization.T("ui.lobby.members_count", Muted($"{members.Count}/{lobby.MaxPlayers}"))), PanelScale, null, 6f);
            string kick = Localization.T("ui.lobby.kick");
            float buttonW = Mathf.Min(W * 0.4f, Mathf.Max(104f * U, t.Text.MeasureWidth(kick, PanelScale) + 18f * U));
            float buttonH = ButtonHeight(buttonW, kick);
            foreach (var m in members)
            {
                bool showKick = allowKick && !m.IsHost;
                float textW = showKick ? W - buttonW - 32f * U : W - 24f * U;
                string role = m.IsHost ? Gold(Localization.T("common.host")) : Teal(Localization.T("common.guest"));
                string name = Localization.T("ui.lobby.member", m.Name ?? string.Empty, role);
                string state = m.IsHost ? Localization.T("ui.lobby.room_creator")
                    : m.Ready == "1" ? Success(Localization.T("common.ready")) : Muted(Localization.T("ui.lobby.member_joined"));
                float nameH = MeasureHeight(name, textW);
                float height = Mathf.Max(nameH + MeasureHeight(state, textW), showKick ? buttonH : 0f) + 12f * U;
                var row = new Rect(0f, y, W, height);
                GUI.Box(row, GUIContent.none, t.Box);
                t.Text.DrawWrapped(12f * U, y + 6f * U, name, PanelScale, textW, PixelTheme.ColText);
                t.Text.DrawWrapped(12f * U, y + 6f * U + nameH, state, PanelScale, textW, PixelTheme.ColText);
                if (showKick)
                {
                    FocusButton($"kick-member/{m.SteamId}", new Rect(W - buttonW - 8f * U, y + (height - buttonH) * 0.5f, buttonW, buttonH), kick,
                        () => OnlineRuntime.KickMemberFromUi(m.SteamId, m.Name), !OnlineRuntime.Busy, danger: true, focusBounds: row);
                }
                y += height + 6f * U;
            }
        }

        // ------------------------------------------------------------------ 设置页（F8：隐藏 → 房间 → 留言板；房间面板点“设置”进入）

        private void SaveSettings()
        {
            InariOnlinePlugin.Cfg.Save();
            OnlineRuntime.OnLocalSettingsChanged();
            OnlineRuntime.UpdateHostRulesFromUi();
        }

        private void StepperRow(string id, ref float y, float width, string label, string value, Action onMinus, Action onPlus,
            bool enabled = true)
        {
            float plusW = Mathf.Min(width * 0.18f, Mathf.Max(48f * U, _theme.Text.LineHeight(PanelScale) + 8f * U));
            float valW = Mathf.Min(width * 0.32f, Mathf.Max(92f * U, _theme.Text.MeasureWidth(value, PanelScale) + 16f * U));
            float minusX = width - plusW * 2f - valW - 12f * U;
            float valX = minusX + plusW + 6f * U;
            float plusX = valX + valW + 6f * U;
            float labelW = Mathf.Max(1f, minusX - 10f * U);
            float labelH = MeasureHeight(label, labelW);
            float height = Mathf.Max(BtnH, Mathf.Max(labelH, MeasureHeight(value, Mathf.Max(1f, valW - 8f * U))) + 8f * U);
            RegisterFocus(id, new Rect(0f, y, width, height), enabled, onPlus, delta =>
            {
                if (delta < 0) onMinus();
                else onPlus();
            });
            bool minus = Button(new Rect(minusX, y, plusW, height), "-", enabled);
            var valueBox = new Rect(valX, y, valW, height);
            GUI.Box(valueBox, GUIContent.none, _theme.Box);
            DrawCentered(valueBox, value, PanelScale, PixelTheme.ColGold, 8f * U);
            bool plus = Button(new Rect(plusX, y, plusW, height), "+", enabled);
            _theme.Text.DrawWrapped(0f, y + (height - labelH) * 0.5f, label, PanelScale, labelW, PixelTheme.ColText);
            y += height + 10f * U;
            if (minus) onMinus();
            if (plus) onPlus();
        }

        private static string ScaleLabel(int scale) => scale switch
        {
            1 => Localization.T("settings.font.small"),
            2 => Localization.T("settings.font.standard"),
            _ => Localization.T("settings.font.large")
        };

        private static string BonusUnitLabel(CoopBonusUnit unit) => unit == CoopBonusUnit.Percent
            ? Localization.T("settings.balance.percent") : Localization.T("settings.balance.flat");

        private static string FormatBonus(float bonus, CoopBonusUnit unit)
        {
            string value = "+" + Number(bonus, "0.#");
            return unit == CoopBonusUnit.Percent ? Localization.T("common.percent", value) : value;
        }

        private static string DescribeBalance(CoopBalanceOptions options, int playerCount)
        {
            if (!options.Enabled) return Localization.T("common.off");
            var bonus = options.ComputeBonus(playerCount);
            string hp = FormatBonus(bonus.HealthBonus, options.HealthUnit);
            string poise = FormatBonus(bonus.PoiseBonus, options.PoiseUnit);
            return options.Mode == CoopBalanceMode.Fixed ? Localization.T("settings.balance.effect_fixed", hp, poise)
                : Localization.T("settings.balance.effect_per_player", hp, poise, Math.Max(1, playerCount));
        }

        private static readonly string[] VoicePushToTalkKeys = { "V", "B", "N", "G" };

        private void DrawSettings(int id)
        {
            var cfg = InariOnlinePlugin.Cfg;
            float W = ContentW;
            float y = 0f;
            const GamepadPanel panel = GamepadPanel.Settings;
            BeginPanel(panel, _settingsRect, ref _settingsScroll, _settingsContentHeight, _settingsFocus);
            DrawHeader(ref y, W, "F8");
            Label(0f, ref y, W, Teal(Localization.T("ui.launcher.settings")), PanelScale, null, 8f);

            var tabs = new string[_settingsFocus.TabCount];
            for (int i = 0; i < tabs.Length; i++) tabs[i] = SettingsTabName(i);
            float tabGap = 8f * U;
            float tabW = (W - tabGap * (tabs.Length - 1)) / tabs.Length;
            float tabH = BtnH;
            foreach (string tab in tabs) tabH = Mathf.Max(tabH, ButtonHeight(tabW, tab));
            for (int i = 0; i < tabs.Length; i++)
            {
                if (Button(new Rect((tabW + tabGap) * i, y, tabW, tabH), tabs[i], selected: _settingsFocus.TabIndex == i) && _settingsFocus.SetTab(i))
                    _settingsScroll = Vector2.zero;
            }
            y += tabH + 10f * U;

            if (_settingsFocus.TabIndex == 0)
            {
                var languages = Localization.Languages;
                int languageIndex = Localization.SelectedIndex;
                FocusChoiceRow(nameof(cfg.Language), ref y, W, Localization.T("settings.language", languages[languageIndex].DisplayName), delta =>
                {
                    cfg.Language.Value = languages[(languageIndex + delta + languages.Count) % languages.Count].Locale;
                    Localization.ApplyLanguage();
                    SaveSettings();
                }, languages.Count > 1);
                FocusChoiceRow(nameof(cfg.PanelFontScale), ref y, W, Localization.T("settings.font.panel", PanelScale, ScaleLabel(PanelScale)), delta =>
                {
                    cfg.PanelFontScale.Value = (PanelScale - 1 + delta + 3) % 3 + 1;
                    SaveSettings();
                });
                FocusChoiceRow(nameof(cfg.ChatFontScale), ref y, W, Localization.T("settings.font.chat", ChatScale, ScaleLabel(ChatScale)), delta =>
                {
                    cfg.ChatFontScale.Value = (ChatScale - 1 + delta + 3) % 3 + 1;
                    SaveSettings();
                });
                FocusButtonRow(nameof(cfg.SyncStoryWithHost), ref y, W, Localization.T("settings.story.sync_setting", OnOff(cfg.SyncStoryWithHost.Value)), () =>
                {
                    cfg.SyncStoryWithHost.Value = !cfg.SyncStoryWithHost.Value;
                    SaveSettings();
                });
                if (!CutsceneSync.Available)
                {
                    Label(0f, ref y, W, Muted(Localization.T("settings.story.shared_unavailable")), PanelScale, null, 6f);
                }
                else
                {
                    FocusButtonRow(nameof(cfg.CoopCutsceneAllPlayers), ref y, W,
                        Localization.T("settings.story.shared_host", OnOff(cfg.CoopCutsceneAllPlayers.Value)), () =>
                        {
                            cfg.CoopCutsceneAllPlayers.Value = !cfg.CoopCutsceneAllPlayers.Value;
                            SaveSettings();
                        });
                }
                Label(0f, ref y, W, Muted(Localization.T("settings.font.preview")), PanelScale, null, 4f);
                Label(0f, ref y, W, Muted(Localization.T("settings.story.saved_hint")), PanelScale, null, 6f);
            }
            else if (_settingsFocus.TabIndex == 1)
            {
                string deathMode = cfg.DeathMode.Value == DeathMode.RespawnAtLastRespawnPoint
                    ? Localization.T("settings.death.mode_respawn") : Localization.T("settings.death.mode_spectate");
                FocusChoiceRow(nameof(cfg.DeathMode), ref y, W, deathMode, _ =>
                {
                    cfg.DeathMode.Value = cfg.DeathMode.Value == DeathMode.RespawnAtLastRespawnPoint ? DeathMode.SpectateUntilNextRespawnPoint : DeathMode.RespawnAtLastRespawnPoint;
                    SaveSettings();
                });
                FocusButtonRow(nameof(cfg.DeathPenaltyEnabled), ref y, W, Localization.T("settings.death.penalty", OnOff(cfg.DeathPenaltyEnabled.Value)), () =>
                {
                    cfg.DeathPenaltyEnabled.Value = !cfg.DeathPenaltyEnabled.Value;
                    SaveSettings();
                });
                StepperRow(nameof(cfg.DeathPenaltyBaseSeconds), ref y, W, Localization.T("settings.death.base_delay"), Localization.T("common.seconds", Number(cfg.DeathPenaltyBaseSeconds.Value)),
                    () => { cfg.DeathPenaltyBaseSeconds.Value = Mathf.Max(0f, cfg.DeathPenaltyBaseSeconds.Value - 1f); SaveSettings(); },
                    () => { cfg.DeathPenaltyBaseSeconds.Value = Mathf.Min(60f, cfg.DeathPenaltyBaseSeconds.Value + 1f); SaveSettings(); });
                StepperRow(nameof(cfg.DeathPenaltyIncrementSeconds), ref y, W, Localization.T("settings.death.delay_per_death"), Localization.T("common.seconds", Number(cfg.DeathPenaltyIncrementSeconds.Value)),
                    () => { cfg.DeathPenaltyIncrementSeconds.Value = Mathf.Max(0f, cfg.DeathPenaltyIncrementSeconds.Value - 1f); SaveSettings(); },
                    () => { cfg.DeathPenaltyIncrementSeconds.Value = Mathf.Min(30f, cfg.DeathPenaltyIncrementSeconds.Value + 1f); SaveSettings(); });
                StepperRow(nameof(cfg.DeathPenaltyMaxSeconds), ref y, W, Localization.T("settings.death.max_delay"), Localization.T("common.seconds", Number(cfg.DeathPenaltyMaxSeconds.Value)),
                    () => { cfg.DeathPenaltyMaxSeconds.Value = Mathf.Max(0f, cfg.DeathPenaltyMaxSeconds.Value - 5f); SaveSettings(); },
                    () => { cfg.DeathPenaltyMaxSeconds.Value = Mathf.Min(120f, cfg.DeathPenaltyMaxSeconds.Value + 5f); SaveSettings(); });
                FocusButtonRow(nameof(cfg.CatchUpEnabled), ref y, W, Localization.T("settings.death.catch_up", OnOff(cfg.CatchUpEnabled.Value)), () =>
                {
                    cfg.CatchUpEnabled.Value = !cfg.CatchUpEnabled.Value;
                    SaveSettings();
                });
                StepperRow(nameof(cfg.CatchUpGapThreshold), ref y, W, Localization.T("settings.death.respawn_point_gap"), cfg.CatchUpGapThreshold.Value.ToString(CultureInfo.InvariantCulture),
                    () => { cfg.CatchUpGapThreshold.Value = Mathf.Max(1, cfg.CatchUpGapThreshold.Value - 1); SaveSettings(); },
                    () => { cfg.CatchUpGapThreshold.Value = Mathf.Min(6, cfg.CatchUpGapThreshold.Value + 1); SaveSettings(); });
                string limitMode = cfg.CatchUpLimit.Value switch
                {
                    CatchUpLimitMode.PerHour => Localization.T("settings.death.limit_per_hour"),
                    CatchUpLimitMode.PerSave => Localization.T("settings.death.limit_per_save"),
                    _ => Localization.T("common.unlimited")
                };
                FocusChoiceRow(nameof(cfg.CatchUpLimit), ref y, W, Localization.T("settings.death.catch_up_limit", limitMode), delta =>
                {
                    var current = cfg.CatchUpLimit.Value;
                    int index = current is CatchUpLimitMode.PerHour or CatchUpLimitMode.PerSave ? (int)current : 0;
                    cfg.CatchUpLimit.Value = (CatchUpLimitMode)((index + delta + 3) % 3);
                    SaveSettings();
                });
                if (cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour)
                {
                    StepperRow(nameof(cfg.CatchUpPerHourLimit), ref y, W, Localization.T("settings.death.uses_per_hour"), cfg.CatchUpPerHourLimit.Value.ToString(CultureInfo.InvariantCulture),
                        () => { cfg.CatchUpPerHourLimit.Value = Mathf.Max(0, cfg.CatchUpPerHourLimit.Value - 1); SaveSettings(); },
                        () => { cfg.CatchUpPerHourLimit.Value = Mathf.Min(20, cfg.CatchUpPerHourLimit.Value + 1); SaveSettings(); });
                }
                else if (cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave)
                {
                    StepperRow(nameof(cfg.CatchUpPerSaveLimit), ref y, W, Localization.T("settings.death.uses_per_save"), cfg.CatchUpPerSaveLimit.Value.ToString(CultureInfo.InvariantCulture),
                        () => { cfg.CatchUpPerSaveLimit.Value = Mathf.Max(0, cfg.CatchUpPerSaveLimit.Value - 1); SaveSettings(); },
                        () => { cfg.CatchUpPerSaveLimit.Value = Mathf.Min(20, cfg.CatchUpPerSaveLimit.Value + 1); SaveSettings(); });
                }
                FocusButtonRow(nameof(cfg.ForceTeleportEnabled), ref y, W, Localization.T("settings.death.force_teleport", OnOff(cfg.ForceTeleportEnabled.Value)), () =>
                {
                    cfg.ForceTeleportEnabled.Value = !cfg.ForceTeleportEnabled.Value;
                    SaveSettings();
                });
                StepperRow(nameof(cfg.ForceTeleportGapThreshold), ref y, W, Localization.T("settings.death.force_threshold"), cfg.ForceTeleportGapThreshold.Value.ToString(CultureInfo.InvariantCulture),
                    () => { cfg.ForceTeleportGapThreshold.Value = Mathf.Max(1, cfg.ForceTeleportGapThreshold.Value - 1); SaveSettings(); },
                    () => { cfg.ForceTeleportGapThreshold.Value = Mathf.Min(9, cfg.ForceTeleportGapThreshold.Value + 1); SaveSettings(); });
                StepperRow(nameof(cfg.ForceTeleportCountdownSeconds), ref y, W, Localization.T("settings.death.force_countdown"), Localization.T("common.seconds", Number(cfg.ForceTeleportCountdownSeconds.Value)),
                    () => { cfg.ForceTeleportCountdownSeconds.Value = Mathf.Max(1f, cfg.ForceTeleportCountdownSeconds.Value - 1f); SaveSettings(); },
                    () => { cfg.ForceTeleportCountdownSeconds.Value = Mathf.Min(60f, cfg.ForceTeleportCountdownSeconds.Value + 1f); SaveSettings(); });
            }
            else if (_settingsFocus.TabIndex == 2)
            {
                FocusButtonRow(nameof(cfg.BalanceEnabled), ref y, W, Localization.T("settings.balance.enabled", OnOff(cfg.BalanceEnabled.Value)), () =>
                {
                    cfg.BalanceEnabled.Value = !cfg.BalanceEnabled.Value;
                    SaveSettings();
                });
                string mode = cfg.BalanceMode.Value == CoopBalanceMode.Fixed ? Localization.T("settings.balance.fixed") : Localization.T("settings.balance.per_player");
                FocusChoiceRow(nameof(cfg.BalanceMode), ref y, W, Localization.T("settings.balance.mode", mode), _ =>
                {
                    cfg.BalanceMode.Value = cfg.BalanceMode.Value == CoopBalanceMode.Fixed ? CoopBalanceMode.PerAdditionalPlayer : CoopBalanceMode.Fixed;
                    SaveSettings();
                });
                FocusChoiceRow(nameof(cfg.BalanceHealthUnit), ref y, W, Localization.T("settings.balance.health_unit", BonusUnitLabel(cfg.BalanceHealthUnit.Value)), _ =>
                {
                    cfg.BalanceHealthUnit.Value = cfg.BalanceHealthUnit.Value == CoopBonusUnit.Percent ? CoopBonusUnit.Flat : CoopBonusUnit.Percent;
                    SaveSettings();
                });
                FocusChoiceRow(nameof(cfg.BalancePoiseUnit), ref y, W, Localization.T("settings.balance.poise_unit", BonusUnitLabel(cfg.BalancePoiseUnit.Value)), _ =>
                {
                    cfg.BalancePoiseUnit.Value = cfg.BalancePoiseUnit.Value == CoopBonusUnit.Percent ? CoopBonusUnit.Flat : CoopBonusUnit.Percent;
                    SaveSettings();
                });
                if (cfg.BalanceMode.Value == CoopBalanceMode.Fixed)
                {
                    StepperRow(nameof(cfg.BalanceFixedHealth), ref y, W, cfg.BalanceHealthUnit.Value == CoopBonusUnit.Percent ? Localization.T("settings.balance.fixed_health_percent") : Localization.T("settings.balance.fixed_health_flat"), Number(cfg.BalanceFixedHealth.Value),
                        () => { cfg.BalanceFixedHealth.Value = Mathf.Max(0f, cfg.BalanceFixedHealth.Value - 5f); SaveSettings(); },
                        () => { cfg.BalanceFixedHealth.Value = Mathf.Min(1000f, cfg.BalanceFixedHealth.Value + 5f); SaveSettings(); });
                    StepperRow(nameof(cfg.BalanceFixedPoise), ref y, W, cfg.BalancePoiseUnit.Value == CoopBonusUnit.Percent ? Localization.T("settings.balance.fixed_poise_percent") : Localization.T("settings.balance.fixed_poise_flat"), Number(cfg.BalanceFixedPoise.Value),
                        () => { cfg.BalanceFixedPoise.Value = Mathf.Max(0f, cfg.BalanceFixedPoise.Value - 5f); SaveSettings(); },
                        () => { cfg.BalanceFixedPoise.Value = Mathf.Min(1000f, cfg.BalanceFixedPoise.Value + 5f); SaveSettings(); });
                }
                else
                {
                    StepperRow(nameof(cfg.BalanceHealthPerExtraPlayer), ref y, W, cfg.BalanceHealthUnit.Value == CoopBonusUnit.Percent ? Localization.T("settings.balance.per_player_health_percent") : Localization.T("settings.balance.per_player_health_flat"), Number(cfg.BalanceHealthPerExtraPlayer.Value),
                        () => { cfg.BalanceHealthPerExtraPlayer.Value = Mathf.Max(0f, cfg.BalanceHealthPerExtraPlayer.Value - 5f); SaveSettings(); },
                        () => { cfg.BalanceHealthPerExtraPlayer.Value = Mathf.Min(1000f, cfg.BalanceHealthPerExtraPlayer.Value + 5f); SaveSettings(); });
                    StepperRow(nameof(cfg.BalancePoisePerExtraPlayer), ref y, W, cfg.BalancePoiseUnit.Value == CoopBonusUnit.Percent ? Localization.T("settings.balance.per_player_poise_percent") : Localization.T("settings.balance.per_player_poise_flat"), Number(cfg.BalancePoisePerExtraPlayer.Value),
                        () => { cfg.BalancePoisePerExtraPlayer.Value = Mathf.Max(0f, cfg.BalancePoisePerExtraPlayer.Value - 5f); SaveSettings(); },
                        () => { cfg.BalancePoisePerExtraPlayer.Value = Mathf.Min(1000f, cfg.BalancePoisePerExtraPlayer.Value + 5f); SaveSettings(); });
                }
                var roomRules = OnlineRuntime.DisplayRoomRules;
                Label(0f, ref y, W, Muted(Localization.T("settings.balance.effect", DescribeBalance(roomRules.ToBalance(), roomRules.MaxPlayers))), PanelScale, null, 6f);
            }
            else if (_settingsFocus.TabIndex == 3)
            {
                bool enabled = !OnlineRuntime.Busy;
                if (OnlineRuntime.Role == LobbyRole.Host && OnlineRuntime.Lobby != null)
                {
                    FocusButtonRow("room-visibility", ref y, W, Localization.T("settings.room.visibility", RoomVisibility()),
                        OnlineRuntime.ToggleRoomVisibilityFromUi, enabled);
                    FocusButtonRow("room-password", ref y, W, Localization.T("settings.room.password", RoomPasswordAction()),
                        () => OpenPrompt(() => Localization.T("prompt.change_room_password", LineBreak), PromptTextKind.RoomPassword, OnlineRuntime.SetRoomPasswordFromUi), enabled);
                    if (OnlineRuntime.RoomPasswordSet)
                        FocusButtonRow("clear-password", ref y, W, Localization.T("settings.room.clear_password"), OnlineRuntime.ClearRoomPasswordFromUi, enabled);
                    Label(0f, ref y, W, Muted(Localization.T("settings.room.visibility_hint")), PanelScale, null, 6f);
                    Label(0f, ref y, W, Muted(Localization.T("settings.room.kick_hint")), PanelScale, null, 6f);
                }
                else if (OnlineRuntime.Role == LobbyRole.Guest)
                {
                    Label(0f, ref y, W, Muted(Localization.T("settings.room.host_controls")), PanelScale, null, 6f);
                }
                else
                {
                    FocusButtonRow("room-visibility", ref y, W, Localization.T("settings.room.new_visibility", RoomVisibility()),
                        OnlineRuntime.ToggleRoomVisibilityFromUi, enabled);
                    FocusButtonRow("room-password", ref y, W, Localization.T("settings.room.new_password", RoomPasswordAction()),
                        () => OpenPrompt(() => Localization.T("prompt.set_room_password"), PromptTextKind.RoomPassword, OnlineRuntime.SetRoomPasswordFromUi), enabled);
                    Label(0f, ref y, W, Muted(Localization.T("settings.room.next_room_hint")), PanelScale, null, 6f);
                }
                if (OnlineRuntime.Role != LobbyRole.Guest)
                {
                    StepperRow(nameof(cfg.MaxPlayers), ref y, W, Localization.T("settings.room.next_room_capacity"), cfg.MaxPlayers.Value.ToString(CultureInfo.InvariantCulture),
                        () => { cfg.MaxPlayers.Value = LobbyPublication.NormalizeCapacity(cfg.MaxPlayers.Value - 1); cfg.Save(); },
                        () => { cfg.MaxPlayers.Value = LobbyPublication.NormalizeCapacity(cfg.MaxPlayers.Value + 1); cfg.Save(); }, enabled);
                }
            }
            else
            {
                string voiceEnabled = cfg.VoiceEnabled.Value ? Localization.T("settings.voice.on_hold_to_talk") : Localization.T("common.off");
                FocusButtonRow(nameof(cfg.VoiceEnabled), ref y, W, Localization.T("settings.voice.enabled", voiceEnabled), () =>
                {
                    cfg.VoiceEnabled.Value = !cfg.VoiceEnabled.Value;
                    VoiceEngine.RefreshEnabled();
                    SaveSettings();
                });
                string ptt = cfg.VoicePushToTalkKey.Value ?? VoicePushToTalkKeys[0];
                FocusChoiceRow(nameof(cfg.VoicePushToTalkKey), ref y, W, Localization.T("settings.voice.push_to_talk", ptt), delta =>
                {
                    int count = VoicePushToTalkKeys.Length;
                    int index = Array.IndexOf(VoicePushToTalkKeys, ptt.ToUpperInvariant());
                    cfg.VoicePushToTalkKey.Value = VoicePushToTalkKeys[index < 0 ? 0 : (index + delta + count) % count];
                    SaveSettings();
                });
                StepperRow(nameof(cfg.VoiceVolume), ref y, W, Localization.T("settings.voice.volume"), Localization.T("common.percent", Mathf.RoundToInt(cfg.VoiceVolume.Value * 100f)),
                    () => { cfg.VoiceVolume.Value = Mathf.Clamp01(cfg.VoiceVolume.Value - 0.1f); SaveSettings(); },
                    () => { cfg.VoiceVolume.Value = Mathf.Clamp01(cfg.VoiceVolume.Value + 0.1f); SaveSettings(); });
                StepperRow(nameof(cfg.VoiceJitterMs), ref y, W, Localization.T("settings.voice.jitter_buffer"), Localization.T("common.milliseconds", cfg.VoiceJitterMs.Value),
                    () => { cfg.VoiceJitterMs.Value = Mathf.Clamp(cfg.VoiceJitterMs.Value - 10, 40, 150); SaveSettings(); },
                    () => { cfg.VoiceJitterMs.Value = Mathf.Clamp(cfg.VoiceJitterMs.Value + 10, 40, 150); SaveSettings(); });
                string muted = VoiceEngine.SelfMuted ? Localization.T("voice.muted") : Localization.T("voice.unmuted");
                FocusButtonRow("self-mute", ref y, W, Localization.T("settings.voice.self_mute", muted, cfg.VoiceSelfMuteKey.Value ?? "M"),
                    VoiceEngine.ToggleSelfMute);
                string speaking = VoiceEngine.IsRecording ? Success(Localization.T("voice.speaking"))
                    : VoiceEngine.IsAnyRemoteSpeaking() ? Teal(Localization.T("voice.teammate_speaking")) : Muted(Localization.T("voice.status.idle"));
                Label(0f, ref y, W, Localization.T("settings.voice.status", VoiceEngine.Status, speaking, VoiceEngine.ActivePlaybacks,
                    VoiceEngine.PacketsSent, VoiceEngine.PacketsReceived, VoiceEngine.FramesDecoded, VoiceEngine.PcmBytesDecoded / 1024, VoiceEngine.DecodeErrors), PanelScale, null, 6f);
                _voicePeerScratch.Clear();
                OnlineRuntime.GetVoicePeerCandidates(_voicePeerScratch);
                if (_voicePeerScratch.Count == 0)
                {
                    Label(0f, ref y, W, Muted(Localization.T("settings.voice.peers_hint")), PanelScale, null, 4f);
                }
                else
                {
                    for (int pi = 0; pi < _voicePeerScratch.Count; pi++)
                    {
                        byte vpid = _voicePeerScratch[pi];
                        bool vmuted = VoiceEngine.IsSenderMuted(vpid);
                        string vname = OnlineRuntime.GetVoicePeerDisplayName(vpid) ?? string.Empty;
                        string player = $"P{vpid}";
                        string peerId = OnlineRuntime.ResolveVoiceSenderKey(vpid) ?? player;
                        string peerMuted = vmuted ? Localization.T("voice.muted") : Localization.T("voice.unmuted");
                        FocusButtonRow($"peer-mute/{peerId}", ref y, W, Localization.T("settings.voice.peer_mute", player, vname, peerMuted),
                            () => VoiceEngine.SetSenderMuted(vpid, !vmuted));
                        int vpct = Mathf.RoundToInt(VoiceEngine.GetSenderVolume(vpid) * 100f);
                        StepperRow($"peer-volume/{peerId}", ref y, W, Localization.T("settings.voice.peer_volume", player), Localization.T("common.percent", vpct),
                            () => VoiceEngine.SetSenderVolume(vpid, VoiceEngine.GetSenderVolume(vpid) - 0.1f),
                            () => VoiceEngine.SetSenderVolume(vpid, VoiceEngine.GetSenderVolume(vpid) + 0.1f));
                    }
                }
                Label(0f, ref y, W, Muted(Localization.T("settings.voice.hint")), PanelScale, null, 6f);
            }

            Label(0f, ref y, W, Muted(Localization.T("settings.room_rules_hint")), PanelScale, null, 6f);
            FocusButtonRow("back-to-room", ref y, Mathf.Min(W, 260f * U), Localization.T("ui.lobby.back_to_room"), () => SetF8Mode(1));
            FinishPanel(panel, y, ref _settingsContentHeight, ref _settingsScroll);
        }

        // ------------------------------------------------------------------ F9 诊断（技术细节都放这里）

        private void DrawDiagnostics(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var cfg = InariOnlinePlugin.Cfg;
            float W = ContentW;
            float y = 0f;
            const GamepadPanel panel = GamepadPanel.Diagnostics;
            BeginPanel(panel, _diagRect, ref _diagScroll, _diagContentHeight);

            DrawHeader(ref y, W, "F9");
            string role = CoopRuntime.Role switch
            {
                CoopNetRole.Host => Localization.T("common.host"),
                CoopNetRole.Guest => Localization.T("common.guest"),
                _ => Localization.T("diag.offline")
            };
            Label(0f, ref y, W, Localization.T("diag.heading", PluginInfo.Version, PluginInfo.ProtocolVersion, Gold(role), PumpProtocol.Version), PanelScale, null, 8f);
            var input = GamepadInput;
            if (input != null)
            {
                string device = input.CurrentDevice switch
                {
                    InputDeviceKind.KeyboardMouse => Localization.T("input.keyboard_mouse"),
                    InputDeviceKind.Gamepad => Localization.T("input.gamepad"),
                    _ => Localization.T("input.unknown")
                };
                string connection = input.HasGamepad ? Localization.T("session.connected") : Localization.T("session.disconnected");
                Label(0f, ref y, W, Localization.T("diag.input_devices", device, connection, input.ConflictCount), PanelScale, null, 4f);
                if (input.GamepadName is string gamepadName)
                    Label(0f, ref y, W, Localization.T("diag.gamepad_device", gamepadName, input.GamepadFamily), PanelScale, null, 4f);
            }

            var gate = plugin.Gate;
            if (gate != null)
            {
                string gateStatus = gate.MessageText == null ? gate.Message : Localization.Format(gate.MessageText);
                string versionGate = Localization.T("diag.version_gate", gateStatus);
                Label(0f, ref y, W, gate.OnlineAllowed ? Success(versionGate) : Danger(versionGate), PanelScale, null, 2f);
            }
            if (!string.IsNullOrEmpty(plugin.ProbeError))
                Label(0f, ref y, W, Muted(plugin.ProbeError), PanelScale, null, 4f);
            if (plugin.Fingerprint != null)
            {
                var fp = plugin.Fingerprint;
                Label(0f, ref y, W, Muted(Localization.T("diag.build_guid", fp.BuildGuid)), PanelScale, null, 2f);
                Label(0f, ref y, W, Muted(Localization.T("diag.fingerprint", fp.ShortTag)), PanelScale, null, 4f);
            }
            string available = plugin.OnlineEntryAvailable ? Success(Localization.T("diag.available")) : Danger(Localization.T("diag.disabled"));
            Label(0f, ref y, W, Localization.T("diag.online_entry", available), PanelScale, null, 4f);
            var report = plugin.Patches;
            if (report != null)
            {
                Label(0f, ref y, W, Localization.T("diag.patch_counts", report.RequiredAppliedCount, report.RequiredCount,
                    report.AppliedCount, report.Entries.Count, Hex(PixelTheme.ColGold)), PanelScale, null, 2f);
                foreach (var p in report.Entries)
                {
                    if (p.Applied) continue;
                    string kind = p.Required ? Danger(Localization.T("diag.patch_required")) : Muted(Localization.T("diag.patch_optional"));
                    Label(0f, ref y, W, Localization.T("diag.patch_entry", kind, p.Name ?? string.Empty, p.Error ?? string.Empty), PanelScale, null, 4f);
                }
            }

            string steam = OnlineRuntime.Attached ? Success(Localization.T("session.connected")) : Muted(Localization.T("diag.steam_unattached"));
            string relay = OnlineRuntime.RelayReady ? Success(OnlineRuntime.RelayStatus) : Muted(OnlineRuntime.RelayStatus);
            string tunnel = OnlineRuntime.TunnelReady ? Success(Localization.T("diag.tunnel_ready")) : Muted(Localization.T("diag.tunnel_pending"));
            Box(0f, ref y, W, Localization.T("diag.connection", steam, relay, tunnel, Hex(PixelTheme.ColTeal)),
                Localization.T("diag.status", OnlineRuntime.Status ?? string.Empty),
                string.IsNullOrEmpty(OnlineRuntime.TunnelInfo) ? Dim(" ") : OnlineRuntime.TunnelInfo);
            if (OnlineRuntime.GuestSaveEntryDetails is { } entryDetails)
                Label(0f, ref y, W, Localization.Format(entryDetails), PanelScale, null, 4f);

            var roomRules = OnlineRuntime.DisplayRoomRules;
            string penalty = roomRules.DeathPenaltyEnabled
                ? Localization.T("diag.death_penalty", Number(roomRules.DeathPenaltyBaseSeconds, "0.#"),
                    Number(roomRules.DeathPenaltyIncrementSeconds, "0.#"), Number(roomRules.DeathPenaltyMaxSeconds, "0.#"))
                : Localization.T("diag.no_death_penalty");
            string limit = roomRules.CatchUpLimitMode switch
            {
                CatchUpLimitMode.PerHour => Localization.T("diag.catch_up_per_hour", roomRules.CatchUpPerHourLimit),
                CatchUpLimitMode.PerSave => Localization.T("diag.catch_up_per_save", roomRules.CatchUpPerSaveLimit),
                _ => Localization.T("common.unlimited")
            };
            string forced = roomRules.ForceTeleportEnabled
                ? Localization.T("diag.forced_on", roomRules.ForceTeleportGapThreshold, Number(roomRules.ForceTeleportCountdownSeconds, "0.#"))
                : Localization.T("common.off");
            Box(0f, ref y, W,
                Localization.T("diag.death_rule", (int)roomRules.DeathMode, penalty, Hex(PixelTheme.ColGold)),
                Localization.T("diag.catch_up_rule", OnOff(roomRules.CatchUpEnabled), roomRules.CatchUpGapThreshold, limit, forced),
                Localization.T("diag.balance_rule", DescribeBalance(roomRules.ToBalance(), roomRules.MaxPlayers)),
                Localization.T("diag.story_rule", OnOff(cfg.SyncStoryWithHost.Value), OnOff(OnlineRuntime.RoomCoopCutscene)),
                Localization.T("diag.mark_ownership", OnOff(CoopRuntime.AuthoritativeMarkRules), CoopRuntime.Marks.GetAllOwners().Count));

            Label(0f, ref y, W, Muted(Localization.T("diag.font", t.Text.DescribeForUi())), PanelScale, null, 2f);
            Label(0f, ref y, W, Dim(Localization.T("diag.clone_keys")), PanelScale, null, 2f);

            FinishPanel(panel, y, ref _diagContentHeight, ref _diagScroll);
        }

        // ------------------------------------------------------------------ F7/F6 客人角色克隆实验（E1/E2）

        private void UpdateCloneExperiment(Keyboard kb)
        {
            var cfg = InariOnlinePlugin.Cfg;
            if (!cfg.EnableCloneExperiment.Value) return;
            if (kb != null && kb.f7Key.wasPressedThisFrame) StartCloneExperiment();
            if (kb != null && kb.f6Key.wasPressedThisFrame) StopCloneExperiment();
            if (_cloneExperimentActive) DriveCloneExperiment();
            if (cfg.AutoExperimentClone.Value && !_autoCloneTried && IsGameplayReady())
            {
                _autoCloneTried = true;
                InariOnlinePlugin.Log.LogInfo("[Clone] AutoExperimentClone：检测到游戏内玩家，自动开始克隆实验");
                StartCloneExperiment();
            }
        }

        private static bool IsGameplayReady()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                return gm != null && gm.PlayMode == PlayMode.GameMode && gm.PlayerStateMachine != null && gm.PlayerStateMachine.gameObject != null && gm.PlayerStateMachine.gameObject.activeInHierarchy;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void StartCloneExperiment()
        {
            if (_cloneExperimentActive) return;
            if (!IsGameplayReady())
            {
                InariOnlinePlugin.Log.LogWarning("[Clone] 当前不在游戏关卡内（未找到房主玩家实体），无法生成克隆");
                return;
            }
            var h = PlayerCloneService.Spawn(1, new Vector3(1.5f, 0f, 0f), out var error);
            if (h == null)
            {
                InariOnlinePlugin.Log.LogWarning("[Clone] 克隆实验启动失败：" + error);
                return;
            }
            _cloneExperimentActive = true;
            InariOnlinePlugin.Log.LogInfo("[Clone] 克隆实验已启动：P1 脚本输入（左右移动/周期跳跃/攻击/冲刺）；F6 清除");
        }

        private void StopCloneExperiment()
        {
            if (!_cloneExperimentActive) return;
            PlayerCloneService.DespawnAll();
            _cloneExperimentActive = false;
            InariOnlinePlugin.Log.LogInfo("[Clone] 克隆实验已停止");
        }

        private void DriveCloneExperiment()
        {
            float t = Time.unscaledTime;
            short mx = (short)(Mathf.Sin(t * 1.3f) >= 0f ? 32767 : -32767);
            ushort buttons = 0;
            if ((t % 1.8f) < 0.28f) buttons |= InputButtons.Jump;
            if ((t % 2.1f) < 0.06f) buttons |= InputButtons.Attack;
            if ((t % 3.7f) < 0.06f) buttons |= InputButtons.Dash;
            var sample = new InputSample { Seq = 0, MoveX = mx, MoveY = 0, Buttons = buttons };
            PlayerCloneService.ApplyInput(1, in sample);
        }
    }
}
