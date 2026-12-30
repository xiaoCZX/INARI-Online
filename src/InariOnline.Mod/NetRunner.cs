using System;
using System.Collections.Generic;
using System.Globalization;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Game;
using InariOnline.Game.Coop;
using InariOnline.Game.Input;
using InariOnline.Steam;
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
    public sealed class NetRunner : MonoBehaviour
    {
        private const int FixedScale = 2; // 左上角按钮/召集HUD/头顶名牌固定 2x，不随面板字号变化
        private const float ContentWidth = 852f; // 基准（2x）内容宽度
        // 面板字号（1=12px 2=24px 3=36px）与留言板字号可由设置页调整；整个面板布局（窗口宽度/按钮/行距/内边距）按 U=PanelScale/2 等比缩放
        private int PanelScale => Mathf.Clamp(InariOnlinePlugin.Cfg.PanelFontScale.Value, 1, 3);
        private int ChatScale => Mathf.Clamp(InariOnlinePlugin.Cfg.ChatFontScale.Value, 1, 3);
        private float U => PanelScale / 2f;
        private int BodyScale => PanelScale;
        private float BtnH => 40f * U + 14f;               // 1x:34  2x:54  3x:74
        private float RowStep => BtnH + 10f * U;
        private float TwoLineBoxH => _theme.Text.LineHeight(PanelScale) * 2f + 12f * U;
        private float GroupX => Mathf.Max(14f, 18f * U);
        private float GroupY => Mathf.Max(10f, 13f * U);
        private float ContentW => ContentWidth * U;
        private float WinW => ContentW + 2f * GroupX + 8f;

        private bool _showOverlay;
        private int _f8Mode; // 0=隐藏 1=房间面板 2=留言板
        private bool _showFriendList;
        private bool _chatInputActive;
        private string _chatInputText = string.Empty;
        private bool _chatDisabledGameInput;
        private bool _promptActive;
        private string _promptTitle = string.Empty;
        private bool _promptMasked;
        private string _promptText = string.Empty;
        private System.Action<string> _promptOnSubmit;
        private bool _autoHostTried;
        private bool _autoCloneTried;
        private bool _cloneExperimentActive;
        private Rect _diagRect = new Rect(24f, 92f, 924f, 860f);
        private Rect _lobbyRect = new Rect(24f, 92f, 924f, 860f);
        private Rect _settingsRect = new Rect(24f, 92f, 924f, 900f);
        private float _settingsContentHeight;
        private int _settingsTab;
        private float _diagContentHeight, _lobbyContentHeight;
        private PixelTheme _theme;
        private string _joinCodeText = string.Empty;
        private string _joinCodeMessage = string.Empty;
        private string _toast = string.Empty;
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

        private void Start()
        {
            _showOverlay = false;      // 默认隐藏；F9 打开
            _f8Mode = 0;               // F8 循环：隐藏 → 房间面板 → 留言板 → 隐藏
            // 重要：所有初始化必须彼此独立、不能让某项异常中断后面的关键接线（旧版 Start 在 PixelTheme.Create 访问 GUI.skin 抛异常，
            // 导致 JoinPasswordPrompt / UiInputGate / InputSystem.onEvent 全部没接线，鼠标劫持因此从未生效）。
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
                OnlineRuntime.JoinPasswordPrompt = (lobbyId, message) =>
                    OpenPrompt(message + "\n请输入房间密码（Enter 确认，Esc 取消）", true,
                        pwd => OnlineRuntime.JoinFromUi(lobbyId, pwd));
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[UI] 注册密码弹窗回调异常：" + ex.Message); }
            try
            {
                UiInputGate.IsPointerOverPanel = IsPointerOverBlockingPanel;
                UiInputGate.LeftClickHijacked = IsLeftClickHijacked;
                UiInputGate.RightClickHijacked = IsRightClickHijacked;
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[UI] 注册鼠标劫持判定异常：" + ex.Message); }
            try
            {
                // 最底层拦截：在 Input System 处理事件之前，把指针位于联机 UI 上时的鼠标按键事件标记为 handled，
                // 游戏的 InputAction（MS_Attack/MS_Throw 等）/UI 模块完全收不到这次点击；IMGUI（我们的面板按钮）不受影响。
                if (!_inputEventSubscribed)
                {
                    InputSystem.onEvent += OnInputSystemEvent;
                    _inputEventSubscribed = true;
                    InariOnlinePlugin.Log.LogInfo("[UI] 鼠标劫持已就绪：已订阅 InputSystem.onEvent（面板/设置/诊断/输入弹窗/左上按钮劫持，留言板穿透）");
                }
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[UI] 订阅 InputSystem.onEvent 异常：" + ex.Message); }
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
            hasButtons = coveredStart <= 24 && coveredStart + coveredSize >= 26;
            hasPos = coveredStart == 0 && coveredSize >= 8;
            return true;
        }

        private void OnInputSystemEvent(InputEventPtr eventPtr, InputDevice device)
        {
            try
            {
                if (!(device is Mouse)) return;
                if (!eventPtr.valid) return;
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
                if (pressed == 0) return;
                bool over = IsPointerOverBlockingPanelForEvent(evPos, hasPos);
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

        private bool IsPointerOverBlockingPanelForEvent(Vector2 evPos, bool hasPosition)
        {
            if (_hasGuiMousePos && HitTestBlocking(_lastGuiMousePos)) return true;
            if (hasPosition && HitTestBlocking(new Vector2(evPos.x, Screen.height - evPos.y))) return true;
            var mouse = Mouse.current;
            if (mouse != null)
            {
                Vector2 mp = mouse.position.ReadValue();
                if (HitTestBlocking(new Vector2(mp.x, Screen.height - mp.y))) return true;
            }
            return false;
        }

        private bool HitTestBlocking(Vector2 p)
        {
            if (LauncherRect.Contains(p)) return true;
            if (_promptActive) return true;
            if (_showOverlay && _diagRect.Contains(p)) return true;
            for (int i = 0; i < _gatherHitRects.Count; i++)
                if (_gatherHitRects[i].Contains(p)) return true;
            if (_f8Mode == 2) return false; // 留言板穿透：无边框/背景，不拦截鼠标
            if (_f8Mode == 1 && _lobbyRect.Contains(p)) return true;
            if (_f8Mode == 3 && _settingsRect.Contains(p)) return true;
            return false;
        }

        private bool IsPointerOverBlockingPanel()
        {
            // 同时使用 OnGUI 缓存的 IMGUI 坐标（与面板矩形完全同一坐标系的权威值）与 Input System 实时坐标，任一命中即劫持
            if (_hasGuiMousePos && HitTestBlocking(_lastGuiMousePos)) return true;
            var mouse = Mouse.current;
            if (mouse == null) return false;
            Vector2 mp = mouse.position.ReadValue();
            var p = new Vector2(mp.x, Screen.height - mp.y); // Input System 原点在左下，IMGUI 在左上
            return HitTestBlocking(p);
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
            if (mouse == null) return false;
            bool down = RawButtonValue(mouse.leftButton) > 0.01f || mouse.leftButton.wasPressedThisFrame || mouse.leftButton.isPressed;
            if (!down) return false;
            bool hit = IsPointerOverBlockingPanel();
            if (hit) LogHijackIfNeeded("左键");
            return hit;
        }

        private bool IsRightClickHijacked()
        {
            var mouse = Mouse.current;
            if (mouse == null) return false;
            bool down = RawButtonValue(mouse.rightButton) > 0.01f || mouse.rightButton.wasPressedThisFrame || mouse.rightButton.isPressed;
            if (!down) return false;
            bool hit = IsPointerOverBlockingPanel();
            if (hit) LogHijackIfNeeded("右键");
            return hit;
        }

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.f9Key.wasPressedThisFrame) _showOverlay = !_showOverlay;
                if (_promptActive) HandlePromptUpdate(kb);
                else if (_chatInputActive) HandleChatInputUpdate(kb);
                else
                {
                    if (kb.f8Key.wasPressedThisFrame) CycleF8();
                    if (kb.tKey.wasPressedThisFrame) OpenChatInput();
                    // Q 快捷键：收到召集时 Q = 同意前往；自己在 BOSS 战中时 Q = 发起召集（F8 面板/设置页/聊天输入时无效）
                    if (kb.qKey.wasPressedThisFrame && _f8Mode != 1 && _f8Mode != 3) TryQuickGatherKey();
                    // 房主处理被踢客人加入申请：Y 同意 / N 拒绝（10 秒有效；聊天输入/弹窗时不触发）
                    if (OnlineRuntime.HasPendingJoinRequest)
                    {
                        if (kb.yKey.wasPressedThisFrame) OnlineRuntime.RespondJoinRequestFromUi(true);
                        else if (kb.nKey.wasPressedThisFrame) OnlineRuntime.RespondJoinRequestFromUi(false);
                    }
                }
            }

            OnlineRuntime.Poll();
            if (InariOnlinePlugin.State.OnlineEntryAvailable) UpdateCloneExperiment(kb);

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

        private void OnGUI()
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
            DrawNameplates();
            DrawChatBoard();
            DrawLauncherButton();
            DrawGatherHud();
            DrawJoinRequestHud();
            DrawRespawnHud();
            DrawVoiceHud();
            float winW = WinW;
            if (_showOverlay)
            {
                _diagRect.width = winW;
                _diagRect = GUI.Window(0x494E4152, _diagRect, DrawDiagnostics, GUIContent.none, _theme.Window);
                _diagRect.height = Mathf.Clamp(_diagContentHeight + 2f * GroupY + 6f, 120f, Mathf.Max(140f, Screen.height - _diagRect.y - 8f));
            }
            if (_f8Mode == 1)
            {
                _lobbyRect.width = winW;
                _lobbyRect = GUI.Window(0x494E4153, _lobbyRect, DrawLobby, GUIContent.none, _theme.Window);
                _lobbyRect.height = Mathf.Clamp(_lobbyContentHeight + 2f * GroupY + 6f, 120f, Mathf.Max(140f, Screen.height - _lobbyRect.y - 8f));
            }
            if (_f8Mode == 3)
            {
                _settingsRect.width = winW;
                _settingsRect = GUI.Window(0x494E4154, _settingsRect, DrawSettings, GUIContent.none, _theme.Window);
                _settingsRect.height = Mathf.Clamp(_settingsContentHeight + 2f * GroupY + 6f, 120f, Mathf.Max(140f, Screen.height - _settingsRect.y - 8f));
            }
            if (_promptActive) DrawPrompt();
        }

        // ------------------------------------------------------------------ 左上角半透明入口按钮

        private void DrawLauncherButton()
        {
            var t = _theme;
            var rect = new Rect(18f, 16f, 188f, 54f);
            bool hover = rect.Contains(Event.current.mousePosition);
            var prev = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, hover ? 0.82f : 0.52f);
            bool clicked = GUI.Button(rect, GUIContent.none, hover ? t.ButtonHover : t.Button);
            GUI.color = prev;
            var textCol = _f8Mode != 0 ? PixelTheme.ColGold : new Color(PixelTheme.ColText.r, PixelTheme.ColText.g, PixelTheme.ColText.b, 0.92f);
            float w = t.Text.MeasureWidth("联机 F8", FixedScale);
            t.Text.DrawSingle(rect.x + (rect.width - w) * 0.5f, rect.y + (rect.height - t.Text.LineHeight(FixedScale)) * 0.5f + 5f, "联机 F8", FixedScale, textCol, rect.width - 12f);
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
            _f8Mode = _f8Mode >= 2 ? 0 : _f8Mode + 1;
            if (_f8Mode != 1) _showFriendList = false;
        }

        private void OpenSettings()
        {
            _showFriendList = false;
            _f8Mode = 3;
            _settingsTab = 0;
        }

        private void OnDisable()
        {
            if (_inputEventSubscribed)
            {
                InputSystem.onEvent -= OnInputSystemEvent;
                _inputEventSubscribed = false;
            }
            _swallowedMouseButtons = 0;
            UiInputGate.IsPointerOverPanel = null;
            UiInputGate.LeftClickHijacked = null;
            UiInputGate.RightClickHijacked = null;
            _promptActive = false;
            _promptOnSubmit = null;
            if (Keyboard.current != null) Keyboard.current.onTextInput -= OnPromptTextInput;
            if (_chatDisabledGameInput) { _chatDisabledGameInput = false; SetGameInputable(true); }
        }

        private void OnDestroy() => _theme?.Dispose();

        private void SetGameInputable(bool value)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm != null && gm.PlayerStateMachine != null && gm.PlayerStateMachine.InputController != null)
                    gm.PlayerStateMachine.InputController.SetInputable(value);
            }
            catch (Exception) { }
        }

        private void OpenChatInput()
        {
            _chatInputActive = true;
            _chatInputText = string.Empty;
            _f8Mode = 2;
            if (!_chatDisabledGameInput) { _chatDisabledGameInput = true; SetGameInputable(false); }
            if (Keyboard.current != null) Keyboard.current.onTextInput += OnChatTextInput;
        }

        private void CloseChatInput(bool restoreInput = true)
        {
            _chatInputActive = false;
            if (Keyboard.current != null) Keyboard.current.onTextInput -= OnChatTextInput;
            if (_chatDisabledGameInput && restoreInput) { _chatDisabledGameInput = false; SetGameInputable(true); }
        }

        // 通过 Unity Input System 的文本输入事件接收字符（比 IMGUI KeyDown 更可靠，中文输入法提交的字符也能收到）
        private void OnChatTextInput(char c)
        {
            if (!_chatInputActive) return;
            if (c < 32 || c == 127) return;
            if (_chatInputText.Length >= 60) return;
            _chatInputText += c;
        }

        private void HandleChatInputUpdate(Keyboard kb)
        {
            if (kb == null) return;
            if (kb.backspaceKey.wasPressedThisFrame && _chatInputText.Length > 0)
                _chatInputText = _chatInputText.Substring(0, _chatInputText.Length - 1);
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
            {
                SendChatInput();
                return;
            }
            if (kb.escapeKey.wasPressedThisFrame)
            {
                _chatInputText = string.Empty;
                CloseChatInput();
            }
        }

        private void SendChatInput()
        {
            string text = _chatInputText;
            _chatInputText = string.Empty;
            CloseChatInput();
            if (!string.IsNullOrWhiteSpace(text)) OnlineRuntime.SendChatFromUi(text);
            _f8Mode = 2; // 发送后停留在留言板查看历史
        }

        // ------------------------------------------------------------------ 通用输入弹窗（设置房间密码 / 加入加密房间）

        private void OpenPrompt(string title, bool masked, System.Action<string> onSubmit)
        {
            if (string.IsNullOrEmpty(title) && onSubmit == null) return;
            if (_chatInputActive) CloseChatInput();
            _promptActive = true;
            _promptTitle = title ?? string.Empty;
            _promptMasked = masked;
            _promptText = string.Empty;
            _promptOnSubmit = onSubmit;
            if (!_chatDisabledGameInput) { _chatDisabledGameInput = true; SetGameInputable(false); }
            if (Keyboard.current != null)
            {
                Keyboard.current.onTextInput -= OnPromptTextInput;
                Keyboard.current.onTextInput += OnPromptTextInput;
            }
        }

        private void ClosePrompt(bool restoreInput = true)
        {
            _promptActive = false;
            if (Keyboard.current != null) Keyboard.current.onTextInput -= OnPromptTextInput;
            _promptOnSubmit = null;
            if (_chatDisabledGameInput && restoreInput) { _chatDisabledGameInput = false; SetGameInputable(true); }
        }

        private void OnPromptTextInput(char c)
        {
            if (!_promptActive) return;
            if (c < 32 || c == 127) return;
            int max = _promptMasked ? 32 : 60;
            if (_promptText.Length >= max) return;
            _promptText += c;
        }

        private void HandlePromptUpdate(Keyboard kb)
        {
            if (kb == null) return;
            if (kb.backspaceKey.wasPressedThisFrame && _promptText.Length > 0)
                _promptText = _promptText.Substring(0, _promptText.Length - 1);
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)
            {
                SubmitPrompt();
                return;
            }
            if (kb.escapeKey.wasPressedThisFrame) ClosePrompt();
        }

        private void SubmitPrompt()
        {
            var cb = _promptOnSubmit;
            string text = _promptText;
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
            float titleH = t.Text.MeasureHeight(_promptTitle, PanelScale, innerW);
            float lineH = t.Text.LineHeight(PanelScale);
            float h = titleH + lineH + 92f * u;
            float x = (Screen.width - w) * 0.5f;
            float y = Mathf.Max(24f, Screen.height * 0.26f);
            var prev = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.35f);
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), Texture2D.whiteTexture);
            GUI.color = prev;
            GUI.Box(new Rect(x, y, w, h), GUIContent.none, t.Window);
            float cy = y + 16f * u;
            t.Text.DrawWrapped(x + 18f * u, cy, _promptTitle, PanelScale, innerW, PixelTheme.ColGold);
            cy += titleH + 8f * u;
            GUI.Box(new Rect(x + 18f * u, cy, innerW, lineH + 14f * u), GUIContent.none, t.Box);
            string shown = _promptMasked ? new string('*', _promptText.Length) : _promptText;
            bool caret = ((int)(Time.unscaledTime * 2f) & 1) == 0;
            t.Text.DrawSingle(x + 28f * u, cy + 7f * u, shown + (caret ? "_" : ""), PanelScale, PixelTheme.ColText, innerW - 20f * u);
            cy += lineH + 22f * u;
            t.Text.DrawSingle(x + 18f * u, cy, "Enter 确认 · Esc 取消 · Backspace 删除", PanelScale, PixelTheme.ColMuted, innerW);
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

        private void HandleChatKeyEvents()
        {
            var e = Event.current;
            if (e == null || e.type != EventType.KeyDown) return;
            if (e.keyCode == KeyCode.Backspace)
            {
                if (_chatInputText.Length > 0) _chatInputText = _chatInputText.Substring(0, _chatInputText.Length - 1);
                e.Use();
                return;
            }
            if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
            {
                SendChatInput();
                e.Use();
                return;
            }
            if (e.keyCode == KeyCode.Escape)
            {
                _chatInputText = string.Empty;
                CloseChatInput();
                e.Use();
                return;
            }
            char c = e.character;
            if (c >= 32 && c != 127 && c != '\n' && c != '\r' && c != '\t' && !e.control && !e.alt && !e.command)
            {
                if (_chatInputText.Length < 60) _chatInputText += c;
                e.Use();
            }
        }

        private void DrawChatBoard()
        {
            if (_f8Mode != 2 && !_chatInputActive) return;
            var t = _theme;
            float cu = ChatScale / 2f; // 留言板整体随字号等比缩放
            float x = 18f;
            float width = Mathf.Min(826f * cu, Screen.width * 0.55f);
            float top = 86f;
            float chatLine = t.Text.LineHeight(ChatScale);
            float inputBoxH = chatLine + 24f * cu;
            float bottom = Screen.height - (_chatInputActive ? (inputBoxH + chatLine + 70f * cu) : 46f * cu);
            float availH = Mathf.Max(60f, bottom - top);
            var entries = OnlineRuntime.GetChatEntries(); // 60 秒留存、最多 20 条，旧→新

            var blocks = new List<KeyValuePair<string, float>>();
            float total = 0f;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var e = entries[i];
                string name = e.IsSystem ? "系统" : e.SenderName;
                string hex = e.IsSystem ? Hex(PixelTheme.ColMuted) : PlayerHex(e.Sender.Value);
                string formatted = $"<color=#{hex}>{name}</color> {e.Text}";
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

            if (_chatInputActive)
            {
                float iy = bottom + 8f;
                GUI.Box(new Rect(x, iy, width, inputBoxH), GUIContent.none, t.Box);
                string caret = ((int)(Time.unscaledTime * 2f) % 2 == 0) ? "|" : " ";
                float textY = iy + Mathf.Max(4f, (inputBoxH - chatLine) * 0.5f);
                t.Text.DrawSingle(x + 14f * cu, textY, "说：" + _chatInputText + caret, ChatScale, PixelTheme.ColText, width - 28f * cu);
                t.Text.DrawSingle(x + 14f * cu, iy + inputBoxH + 8f * cu, "Enter 发送 · Esc 取消 · 输入中已暂停角色操作", ChatScale, PixelTheme.ColMuted, width - 28f * cu);
            }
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
                    for (byte id = 1; id < 4; id++)
                    {
                        var h = PlayerCloneService.Find(id);
                        if (h != null && h.Machine != null) DrawNameplateFor(cam, id, h.Machine.transform);
                    }
                }
                else if (role == LobbyRole.Guest)
                {
                    // 客人端：本地角色 + 房主操控角色的镜像（快照驱动）
                    byte self = OnlineRuntime.LocalPlayerIdValue;
                    if (self < 4 && gm.PlayerStateMachine != null) DrawNameplateFor(cam, self, gm.PlayerStateMachine.transform);
                    var hostView = CoopRemotePlayerView.HostTransform;
                    if (hostView != null && self != 0 && CoopRemotePlayerView.Visible) DrawNameplateFor(cam, 0, hostView);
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
            if (!OnlineRuntime.LocalInGameplay) return; // 标题/主菜单/加载中不显示游戏内按键
            if (!OnlineRuntime.SelfInBossFight && !OnlineRuntime.CanGoToBoss && OnlineRuntime.PendingInvite == null &&
                !OnlineRuntime.CatchUpCanUse && !OnlineRuntime.CatchUpForceActive &&
                string.IsNullOrEmpty(OnlineRuntime.GatherNotice)) return;
            var t = _theme;
            float u = U;
            float x = 18f;
            float y = 80f;
            float w = Mathf.Min(600f * u, Mathf.Max(220f, Screen.width - x * 2f));

            var inv = OnlineRuntime.PendingInvite;
            if (inv != null && Time.unscaledTime < OnlineRuntime.PendingInviteDeadline)
            {
                float rem = Mathf.Max(0f, OnlineRuntime.PendingInviteDeadline - Time.unscaledTime);
                string prompt = $"{Gold("【召集】")}{OnlineRuntime.GetPlayerDisplayName(inv.Summoner)} 邀请你传送到对方位置（{rem:0} 秒）\n按 <color=#{Hex(PixelTheme.ColGold)}>Q</color> 快速同意";
                float innerW = w - 24f * u;
                float textH = t.Text.MeasureHeight(prompt, PanelScale, innerW);
                float boxH = textH + 12f * u + BtnH + 12f * u;
                var boxRect = new Rect(x, y, w, boxH);
                GUI.Box(boxRect, GUIContent.none, t.Box);
                _gatherHitRects.Add(boxRect);
                t.Text.DrawWrapped(x + 12f * u, y + 8f * u, prompt, PanelScale, innerW, PixelTheme.ColText);
                float by = y + boxH - BtnH - 8f * u;
                float inner = innerW - 8f * u;
                float okW = Mathf.Min(220f * u, inner * 0.62f);
                float noW = Mathf.Min(140f * u, inner * 0.34f);
                var okRect = new Rect(x + 12f * u, by, okW, BtnH);
                var noRect = new Rect(okRect.xMax + 8f * u, by, noW, BtnH);
                _gatherHitRects.Add(okRect);
                _gatherHitRects.Add(noRect);
                if (Button(okRect, "同意前往 (Q)")) OnlineRuntime.RespondInviteFromUi(true);
                if (Button(noRect, "拒绝", true, true)) OnlineRuntime.RespondInviteFromUi(false);
                y += boxH + 8f * u;
            }

            float bx = x;
            float bw = 250f * u;
            float gap = 12f * u;
            if (OnlineRuntime.SelfInBossFight)
            {
                float activeRem = OnlineRuntime.ActiveGatherRemaining;
                string label = activeRem > 0f ? $"召集进行中 {activeRem:0}s" : "召集队友 (Q)";
                var r = new Rect(bx, y, bw, BtnH);
                _gatherHitRects.Add(r);
                if (Button(r, label, activeRem <= 0f)) OnlineRuntime.RequestGatherFromUi();
                bx += bw + gap;
            }
            if (OnlineRuntime.CanGoToBoss)
            {
                var r = new Rect(bx, y, bw, BtnH);
                _gatherHitRects.Add(r);
                if (Button(r, "前往 BOSS 战")) OnlineRuntime.GoToBossFromUi();
                bx += bw + gap;
            }
            if (bx > x) y += BtnH + 8f * u;

            if (OnlineRuntime.CatchUpCanUse)
            {
                string lbl = OnlineRuntime.CatchUpRemainingUses < 0 ? "追赶传送（不限次数）" : $"追赶传送（剩余 {OnlineRuntime.CatchUpRemainingUses} 次）";
                float cw = Mathf.Min(360f * u, w);
                var r = new Rect(x, y, cw, BtnH);
                _gatherHitRects.Add(r);
                if (Button(r, lbl)) OnlineRuntime.RequestCatchUpFromUi();
                y += BtnH + 8f * u;
            }
            if (OnlineRuntime.CatchUpForceActive)
            {
                string ftxt = $"落后过多：{OnlineRuntime.CatchUpForceRemaining:0.0} 秒后强制传送到最新重生点（激活新重生点可取消；当前相差 {OnlineRuntime.CatchUpGap} 个重生点）";
                float innerWf = w - 24f * u;
                float fh = t.Text.MeasureHeight(ftxt, PanelScale, innerWf);
                var fr = new Rect(x, y, w, fh + 16f * u);
                GUI.Box(fr, GUIContent.none, t.Box);
                _gatherHitRects.Add(fr);
                t.Text.DrawWrapped(x + 12f * u, y + 8f * u, ftxt, PanelScale, innerWf, PixelTheme.ColText);
                y += fr.height + 8f * u;
            }

            if (!string.IsNullOrEmpty(OnlineRuntime.GatherNotice) && Time.unscaledTime < OnlineRuntime.GatherNoticeUntil)
            {
                float innerW = w - 24f * u;
                float h = t.Text.MeasureHeight(OnlineRuntime.GatherNotice, PanelScale, innerW);
                var nr = new Rect(x, y, w, h + 16f * u);
                GUI.Box(nr, GUIContent.none, t.Box);
                _gatherHitRects.Add(nr);
                t.Text.DrawWrapped(x + 12f * u, y + 8f * u, OnlineRuntime.GatherNotice, PanelScale, innerW, PixelTheme.ColText);
            }
        }

        private void DrawJoinRequestHud()
        {
            if (!OnlineRuntime.HasPendingJoinRequest) return;
            var t = _theme;
            float u = U;
            float rem = OnlineRuntime.PendingJoinRequestRemaining;
            string name = OnlineRuntime.PendingJoinRequestName;
            string prompt = $"{Gold("【加入申请】")}{name} 曾被踢出，请求重新加入房间（剩 {rem:0} 秒）\n按 <color=#{Hex(PixelTheme.ColGold)}>Y</color> 同意 / 按 <color=#{Hex(PixelTheme.ColDanger)}>N</color> 拒绝（同意后本次房间后续无需再申请）";
            float w = Mathf.Min(620f * u, Mathf.Max(240f, Screen.width - 40f));
            float innerW = w - 24f * u;
            float th = t.Text.MeasureHeight(prompt, PanelScale, innerW);
            float boxH = th + 12f * u + BtnH + 12f * u;
            float x = (Screen.width - w) * 0.5f;
            float y = 96f;
            // 与死亡/召集 HUD 错开一点（避免重叠时看不清）
            if (RespawnRuleRuntime.WaitingRespawn) y += 70f * u;
            var boxRect = new Rect(x, y, w, boxH);
            GUI.Box(boxRect, GUIContent.none, t.Box);
            _gatherHitRects.Add(boxRect);
            t.Text.DrawWrapped(x + 12f * u, y + 8f * u, prompt, PanelScale, innerW, PixelTheme.ColText);
            float by = y + boxH - BtnH - 8f * u;
            float okW = Mathf.Min(220f * u, (innerW - 8f * u) * 0.55f);
            float noW = Mathf.Min(160f * u, (innerW - 8f * u) * 0.4f);
            var okRect = new Rect(x + 12f * u, by, okW, BtnH);
            var noRect = new Rect(okRect.xMax + 8f * u, by, noW, BtnH);
            _gatherHitRects.Add(okRect);
            _gatherHitRects.Add(noRect);
            if (Button(okRect, "同意 (Y)")) OnlineRuntime.RespondJoinRequestFromUi(true);
            if (Button(noRect, "拒绝 (N)", true, true)) OnlineRuntime.RespondJoinRequestFromUi(false);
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
            string text = string.Empty;
            if (VoiceEngine.SelfMuted) text += "自己已静音  ";
            else if (rec) text += "自己说话中  ";
            for (int i = 0; i < _voiceSpeakScratch.Count; i++) text += $"P{_voiceSpeakScratch[i]} 说话中  ";
            if (string.IsNullOrEmpty(text)) return;
            int scale = FixedScale;
            float u = scale / 2f;
            float w = t.Text.MeasureWidth(text, scale) + 28f * u;
            float h = t.Text.LineHeight(scale) + 16f * u;
            var r = new Rect(Screen.width - w - 18f, 16f, w, h);
            GUI.Box(r, GUIContent.none, t.Box);
            t.Text.DrawSingle(r.x + 12f * u, r.y + 8f * u, text, scale, PixelTheme.ColGold, w - 20f * u);
        }

        private void DrawRespawnHud()
        {
            if (!RespawnRuleRuntime.WaitingRespawn) return;
            if (OnlineRuntime.Role == LobbyRole.None) return;
            if (!OnlineRuntime.LocalInGameplay) return;
            var t = _theme;
            float u = U;
            string text = RespawnRuleRuntime.Spectating
                ? "你已阵亡：观战中，等待新重生点被激活后复活（任意玩家首次激活新重生点即可）"
                : $"你已阵亡：{RespawnRuleRuntime.Remaining:0.0} 秒后在上一个重生点复活（本重生点周期第 {RespawnRuleRuntime.DeathCount} 次死亡；激活新重生点可重置）";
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
        }

        private void ToggleStorySetting(BepInEx.Configuration.ConfigEntry<bool> entry, bool isRoomRule)
        {
            entry.Value = !entry.Value;
            InariOnlinePlugin.Cfg.Save();
            OnlineRuntime.OnLocalSettingsChanged();
            if (isRoomRule) OnlineRuntime.UpdateHostRulesFromUi();
            ShowToast(isRoomRule
                ? $"全员共同剧情：{(entry.Value ? "开启" : "关闭")}（只取房主设置）"
                : $"剧情与房主同步：{(entry.Value ? "开启" : "关闭")}");
        }

        // ------------------------------------------------------------------ 绘制辅助（正文 2x，标题 3x）

        private static string Hex(Color c) => ColorUtility.ToHtmlStringRGB(c);
        private static string Gold(string s) => $"<color=#{Hex(PixelTheme.ColGold)}>{s}</color>";
        private static string Teal(string s) => $"<color=#{Hex(PixelTheme.ColTeal)}>{s}</color>";
        private static string Muted(string s) => $"<color=#{Hex(PixelTheme.ColMuted)}>{s}</color>";
        private static string Danger(string s) => $"<color=#{Hex(PixelTheme.ColDanger)}>{s}</color>";
        private static string Success(string s) => $"<color=#{Hex(PixelTheme.ColSuccess)}>{s}</color>";
        private static string Dim(string s) => $"<color=#{Hex(PixelTheme.ColDim)}>{s}</color>";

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

        private bool Button(Rect r, string text, bool enabled = true, bool danger = false)
        {
            bool hover = enabled && r.Contains(Event.current.mousePosition);
            var style = !enabled ? _theme.ButtonDisabled : (hover ? _theme.ButtonHover : _theme.Button);
            bool clicked = GUI.Button(r, GUIContent.none, style) && enabled;
            Color col = !enabled ? PixelTheme.ColDim : (danger ? PixelTheme.ColDanger : PixelTheme.ColText);
            float w = _theme.Text.MeasureWidth(text, PanelScale);
            float pad = 16f * U;
            if (w > r.width - pad) w = r.width - pad;
            float tx = r.x + (r.width - w) * 0.5f;
            float ty = r.y + (r.height - _theme.Text.LineHeight(PanelScale)) * 0.5f + 3f * U;
            _theme.Text.DrawSingle(tx, ty, text, PanelScale, col, r.width - pad);
            return clicked;
        }

        private void DrawHeader(ref float y, float width, string title, string hint)
        {
            int ts = Mathf.Clamp(PanelScale + 1, 2, 3); // 1x→2, 2x/3x→3（标题也随字号缩小）
            float reserve = 150f * U + 16f;
            _theme.Text.DrawSingle(0f, y, title, ts, PixelTheme.ColGold, width - reserve);
            float hw = _theme.Text.MeasureWidth(hint, PanelScale);
            float ty = y + (_theme.Text.LineHeight(ts) - _theme.Text.LineHeight(PanelScale)) * 0.5f;
            _theme.Text.DrawSingle(width - hw, ty, hint, PanelScale, PixelTheme.ColMuted, reserve);
            y += _theme.Text.LineHeight(ts) + 2f * U;
        }

        private static string FilterDigits(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var chars = new List<char>(s.Length);
            for (int i = 0; i < s.Length && chars.Count < maxLen; i++)
                if (s[i] >= '0' && s[i] <= '9') chars.Add(s[i]);
            return new string(chars.ToArray());
        }

        private void ShowToast(string message, float seconds = 3.5f)
        {
            _toast = message ?? string.Empty;
            _toastUntil = Time.unscaledTime + seconds;
        }

        // ------------------------------------------------------------------ F8 联机大厅（面向玩家，不展示技术细节）

        private void DrawLobby(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var lobby = OnlineRuntime.Lobby;
            float W = ContentW;
            float y = 0f;
            GUI.BeginGroup(new Rect(GroupX, GroupY, W + 8f, Mathf.Max(120f, _lobbyRect.height - GroupY - 4f)));

            DrawHeader(ref y, W, "INARI ONLINE", "F8 关闭");
            Label(0f, ref y, W, Teal("双人合作 · 一起闯关"), PanelScale, null, 10f);
            if (!string.IsNullOrEmpty(_toast) && Time.unscaledTime < _toastUntil)
            {
                Box(0f, ref y, W, Gold("【提示】" + _toast));
            }

            if (!plugin.OnlineEntryAvailable)
            {
                Box(0f, ref y, W, Danger("联机入口已禁用"), plugin.OnlineEntryBlockReason);
                FinishLobby(ref y);
                return;
            }
            if (!OnlineRuntime.OnlineEntryReady)
            {
                Box(0f, ref y, W, "正在连接 Steam……", "请确认已通过 Steam 启动游戏并登录。");
                FinishLobby(ref y);
                return;
            }

            var role = OnlineRuntime.Role;
            if (_showFriendList && role == LobbyRole.Host)
            {
                if (Time.unscaledTime >= _nextFriendsRefresh)
                {
                    _nextFriendsRefresh = Time.unscaledTime + 1f;
                    _friends = OnlineRuntime.GetFriendsForInvite();
                }
                DrawFriendList(ref y, W);
                FinishLobby(ref y);
                return;
            }

            if (role == LobbyRole.None)
            {
                float half = (W - 12f * U) / 2f;
                if (Button(new Rect(0f, y, half, BtnH), $"新建房间类型：{(OnlineRuntime.RoomIsPublic ? "公开" : "私密")}")) OnlineRuntime.ToggleRoomVisibilityFromUi();
                if (Button(new Rect(half + 12f * U, y, half, BtnH), $"新建房间密码：{(OnlineRuntime.RoomPasswordSet ? "已设置（点击修改）" : "不设（点击设置）")}"))
                    OpenPrompt("设置房间密码（留空则取消加密）\n公开/私密与密码创建后可在“设置 → 房间”中调整", true,
                        pwd => OnlineRuntime.SetRoomPasswordFromUi(pwd));
                y += RowStep;
                if (Button(new Rect(0f, y, half, BtnH), "创建房间", !OnlineRuntime.Busy)) OnlineRuntime.HostFromUi();
                if (Button(new Rect(half + 12f * U, y, half, BtnH), "搜索房间", !OnlineRuntime.Busy)) OnlineRuntime.SearchFromUi();
                y += RowStep;
                Label(0f, ref y, W, Muted(OnlineRuntime.RoomIsPublic
                    ? "公开房间会出现在其他玩家的“可加入的房间”列表里并显示当前人数；加密房间加入时需要输入密码。"
                    : "私密房间不会出现在公开列表，只能通过好友邀请或加入码加入。"), PanelScale, null, 8f);

                float fieldW = W - 130f * U - 12f * U;
                Label(0f, ref y, W, Gold("输入加入码加入好友的房间"), PanelScale, null, 4f);
                float rowY = y;
                _joinCodeText = FilterDigits(GUI.TextField(new Rect(0f, rowY, fieldW, BtnH), _joinCodeText, 24, t.TextField), 24);
                if (Button(new Rect(fieldW + 12f * U, rowY, 118f * U, BtnH), "加入", _joinCodeText.Length >= 6 && !OnlineRuntime.Busy))
                {
                    if (ulong.TryParse(_joinCodeText, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code != 0)
                    {
                        _joinCodeMessage = string.Empty;
                        OnlineRuntime.JoinFromUi(code);
                    }
                    else _joinCodeMessage = "加入码格式不正确";
                }
                y += RowStep;
                Label(0f, ref y, W, Muted("加入码是约 17~19 位的一长串数字，请完整粘贴（Ctrl+V）后点“加入”；或接受好友发来的 Steam 邀请。"), PanelScale, null, 8f);
                if (!string.IsNullOrEmpty(_joinCodeMessage)) Label(0f, ref y, W, Danger(_joinCodeMessage), PanelScale, null, 6f);

                if (!string.IsNullOrEmpty(OnlineRuntime.Status) && OnlineRuntime.Status != "Steam 已就绪")
                {
                    Box(0f, ref y, W, OnlineRuntime.Busy ? Teal(OnlineRuntime.Status) : OnlineRuntime.Status);
                }
                Label(0f, ref y, W, $"{Gold("可加入的房间")}  <color=#{Hex(PixelTheme.ColMuted)}>（{OnlineRuntime.SearchResults.Count}）</color>", PanelScale, null, 6f);
                int shown = 0;
                foreach (var s in OnlineRuntime.SearchResults)
                {
                    if (++shown > 5) break;
                    GUI.Box(new Rect(0f, y, W, BtnH + 2f), GUIContent.none, t.Box);
                    string stateText = s.State == "playing" ? "游戏中" : "等待中";
                    string lockText = s.HasPassword ? Gold("加密") : Muted("无密码");
                    string reasonShort = "不可加入";
                    if (!s.Compatible)
                    {
                        string inc = s.Incompatibility ?? string.Empty;
                        if (inc.Contains("协议")) reasonShort = "协议不同";
                        else if (inc.Contains("模式")) reasonShort = "模式不同";
                        else if (inc.Contains("游戏版本")) reasonShort = "版本不同";
                        else if (inc.Contains("房主")) reasonShort = "房主已离开";
                        else if (!string.IsNullOrEmpty(inc)) reasonShort = inc;
                    }
                    bool kickedHere = OnlineRuntime.IsKickedFromLobby(s.LobbyId);
                    string compat = kickedHere ? Teal("需申请") : (s.Compatible ? Success("可加入") : Danger(reasonShort));
                    t.Text.DrawSingle(12f * U, y + 12f * U, $"{s.HostName} · {s.Members}/{s.MaxPlayers} 人 · {stateText} · {lockText} · {compat}", PanelScale, PixelTheme.ColText, W - 140f * U);
                    if (Button(new Rect(W - 116f * U, y + 6f * U, 108f * U, BtnH - 10f * U), kickedHere ? "申请" : "加入", s.Compatible && !OnlineRuntime.Busy))
                    {
                        if (s.HasPassword)
                        {
                            ulong targetId = s.LobbyId;
                            string hostName = s.HostName;
                            OpenPrompt($"加入「{hostName}」的房间需要密码\n请输入房间密码（Enter 确认，Esc 取消）", true,
                                pwd => OnlineRuntime.JoinFromUi(targetId, pwd));
                        }
                        else OnlineRuntime.JoinFromUi(s.LobbyId, null);
                    }
                    y += RowStep;
                }
                if (OnlineRuntime.SearchResults.Count == 0)
                {
                    Box(0f, ref y, W, Dim("还没有找到公开房间。可以让好友创建公开房间，或用加入码加入私密房间。"));
                }
                if (Button(new Rect(0f, y, 260f * U, BtnH), "设置")) OpenSettings();
                y += RowStep;
            }
            else if (role == LobbyRole.Host && lobby != null)
            {
                Label(0f, ref y, W, Teal("房间已创建，等待好友加入"), PanelScale, null, 6f);
                Box(0f, ref y, W, $"加入码：{Gold(lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture))}");
                Label(0f, ref y, W, Muted($"房间类型：{(OnlineRuntime.RoomIsPublic ? "公开（联机大厅可见）" : "私密（仅邀请/加入码）")} · 密码：{(OnlineRuntime.RoomPasswordSet ? "已设置" : "无")}（可在“设置 → 房间”修改）"), PanelScale, null, 6f);
                float third = (W - 24f * U) / 3f;
                if (Button(new Rect(0f, y, third, BtnH), "复制加入码"))
                {
                    GUIUtility.systemCopyBuffer = lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture);
                    _joinCodeMessage = string.Empty;
                    ShowToast("加入码已复制，发给好友即可");
                }
                if (Button(new Rect(third + 12f * U, y, third, BtnH), "邀请好友"))
                {
                    _friends = OnlineRuntime.GetFriendsForInvite();
                    _showFriendList = true;
                }
                if (Button(new Rect((third + 12f * U) * 2f, y, third, BtnH), "关闭房间", true, true)) OnlineRuntime.LeaveFromUi();
                y += RowStep;
                if (!string.IsNullOrEmpty(_joinCodeMessage)) Label(0f, ref y, W, Muted(_joinCodeMessage), PanelScale, null, 4f);
                if (!string.IsNullOrEmpty(OnlineRuntime.LastInviteMessage)) Label(0f, ref y, W, Teal(OnlineRuntime.LastInviteMessage), PanelScale, null, 4f);
                DrawMembers(lobby, ref y, W, true);
                float sh = (W - 12f * U) / 2f;
                string cutscene = CutsceneSync.Available ? (OnlineRuntime.RoomCoopCutscene ? "开" : "关") : "不支持";
                if (Button(new Rect(0f, y, sh, BtnH), $"全员共同剧情：{cutscene}", CutsceneSync.Available))
                    ToggleStorySetting(InariOnlinePlugin.Cfg.CoopCutsceneAllPlayers, true);
                if (Button(new Rect(sh + 12f * U, y, sh, BtnH), $"剧情与房主同步：{(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value ? "开" : "关")}")) ToggleStorySetting(InariOnlinePlugin.Cfg.SyncStoryWithHost, false);
                y += RowStep;
                Label(0f, ref y, W, Muted("全员共同剧情（只取房主设置，默认关）：任意一人触发新剧情时所有人同时播放。剧情与房主同步：仅在客人加入房间时执行一次，跳过房主已过的剧情并传送到房主位置。"), PanelScale, null, 6f);
                if (Button(new Rect(0f, y, 260f * U, BtnH), "设置")) OpenSettings();
                y += RowStep;
                string status;
                string sub;
                if (OnlineRuntime.HostInGame || (OnlineRuntime.HostInLoading && OnlineRuntime.HostPeerCount > 0))
                {
                    status = OnlineRuntime.HostInGame
                        ? Success("游戏进行中：好友角色已进入你的世界（输入同步）")
                        : Teal("游戏已开始，正在等待好友进入游戏……");
                    sub = Muted("好友接受邀请或输入加入码后会自动连接并进入游戏。");
                }
                else
                {
                    status = OnlineRuntime.HostPeerCount > 0
                        ? Success($"好友已连接（{OnlineRuntime.HostPeerCount + 1}/{lobby.MaxPlayers}）")
                        : "等待好友加入……";
                    sub = Muted(OnlineRuntime.HostPeerCount > 0 ? "现在可以进入游戏（开始游戏）了，好友会自动跟随进入。" : "好友接受邀请或输入加入码后会自动连接。");
                }
                Box(0f, ref y, W, status, sub);
            }
            else if (role == LobbyRole.Guest && lobby != null)
            {
                Label(0f, ref y, W, Teal("已加入房间"), PanelScale, null, 6f);
                DrawMembers(lobby, ref y, W);
                float gh = (W - 12f * U) / 2f;
                if (Button(new Rect(0f, y, gh, BtnH), $"剧情与房主同步：{(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value ? "开" : "关")}")) ToggleStorySetting(InariOnlinePlugin.Cfg.SyncStoryWithHost, false);
                GUI.Box(new Rect(gh + 12f * U, y, gh, BtnH), GUIContent.none, t.Box);
                t.Text.DrawSingle(gh + 24f * U, y + (BtnH - _theme.Text.LineHeight(PanelScale)) * 0.5f + 3f * U, $"全员共同剧情：{(OnlineRuntime.RoomCoopCutscene ? "开" : "关")}（房主设置）", PanelScale, PixelTheme.ColMuted, gh - 24f * U);
                y += RowStep;
                Label(0f, ref y, W, Muted("剧情与房主同步：加入房间时执行一次，跳过房主已过的剧情并传送到房主位置。"), PanelScale, null, 6f);
                if (Button(new Rect(0f, y, gh, BtnH), "离开房间", true, true)) OnlineRuntime.LeaveFromUi();
                if (OnlineRuntime.CanEnterGameFromPanel)
                {
                    if (Button(new Rect(gh + 12f * U, y, gh, BtnH), "进入游戏")) OnlineRuntime.EnterGameFromPanel();
                }
                y += RowStep;
                string status;
                string sub;
                if (OnlineRuntime.CanEnterGameFromPanel)
                {
                    status = Teal("房主已经开始游戏，你还在标题页");
                    sub = Muted("点击上方“进入游戏”即可回到房主的游戏中。");
                }
                else if (OnlineRuntime.GuestSaveEntryNotice is string notice)
                {
                    status = Teal("已加入房间，当前仍在普通存档");
                    sub = Muted(notice);
                }
                else if (OnlineRuntime.ClientInGame)
                {
                    status = Success("已进入游戏：你的操作正在同步给房主");
                    sub = Muted("好友操作会显示在房主世界中；客人端独立世界同步仍在开发中。");
                }
                else if (OnlineRuntime.TunnelReady)
                {
                    status = Success("已连接房主，等待房主开始游戏");
                    sub = Muted("房主开始游戏后，你会自动进入游戏。");
                }
                else
                {
                    status = OnlineRuntime.Busy ? "正在加入房间……" : OnlineRuntime.Status;
                    sub = Muted("若超过 20 秒没有反应，会提示连接失败；请离开房间后重新加入。");
                }
                Box(0f, ref y, W, status, sub);
                if (Button(new Rect(0f, y, 260f * U, BtnH), "设置")) OpenSettings();
                y += RowStep;
            }

            FinishLobby(ref y);
        }

        private void DrawFriendList(ref float y, float W)
        {
            var t = _theme;
            Label(0f, ref y, W, Gold("邀请好友"), PanelScale, null, 4f);
            Label(0f, ref y, W, Muted("点好友右侧的“邀请”，对方在 Steam 中接受后会自动加入。状态可能有延迟，显示离线的好友也可尝试邀请。"), PanelScale, null, 8f);
            int shown = 0;
            foreach (var f in _friends)
            {
                if (++shown > 9) break;
                GUI.Box(new Rect(0f, y, W, TwoLineBoxH), GUIContent.none, t.Box);
                t.Text.DrawSingle(12f * U, y + 4f * U, f.Name, PanelScale, PixelTheme.ColText, W - 150f * U);
                t.Text.DrawSingle(12f * U, y + 4f * U + _theme.Text.LineHeight(PanelScale), f.PlayingThisGame ? Success(f.Status) : Muted(f.Status), PanelScale, PixelTheme.ColText, W - 150f * U);
                if (Button(new Rect(W - 126f * U, y + 4f * U, 116f * U, BtnH - 8f * U), "邀请", true))
                {
                    if (OnlineRuntime.InviteFriend(f.SteamId)) ShowToast("邀请已发送，等待对方在 Steam 中接受");
                }
                y += RowStep;
            }
            if (_friends.Count == 0) Box(0f, ref y, W, Dim("好友列表为空（请先在 Steam 中添加好友）。"));
            else if (_friends.Count > 9) Label(0f, ref y, W, Muted($"仅显示前 9 位好友（共 {_friends.Count} 位）。"), PanelScale, null, 6f);
            if (!string.IsNullOrEmpty(OnlineRuntime.LastInviteMessage)) Box(0f, ref y, W, Teal(OnlineRuntime.LastInviteMessage));
            if (Button(new Rect(0f, y, 220f * U, BtnH), "返回房间")) _showFriendList = false;
            y += RowStep;
        }

        private void FinishLobby(ref float y)
        {
            GUI.EndGroup();
            _lobbyContentHeight = y + 4f * U;
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 34f));
        }

        private void DrawMembers(SteamLobbyService lobby, ref float y, float W, bool allowKick = false)
        {
            var t = _theme;
            var members = lobby.GetMembers();
            Label(0f, ref y, W, $"{Gold("房间成员")}  <color=#{Hex(PixelTheme.ColMuted)}>{members.Count}/{lobby.MaxPlayers}</color>", PanelScale, null, 6f);
            foreach (var m in members)
            {
                bool showKick = allowKick && !m.IsHost;
                float textW = showKick ? W - 128f * U : W - 24f * U;
                GUI.Box(new Rect(0f, y, W, TwoLineBoxH), GUIContent.none, t.Box);
                string role = m.IsHost ? Gold("房主") : Teal("好友");
                t.Text.DrawSingle(12f * U, y + 4f * U, $"{m.Name}   {role}", PanelScale, PixelTheme.ColText, textW);
                string state = m.IsHost ? "房间创建者" : (m.Ready == "1" ? Success("已准备") : Muted("已加入"));
                t.Text.DrawSingle(12f * U, y + 4f * U + _theme.Text.LineHeight(PanelScale), state, PanelScale, PixelTheme.ColText, textW);
                if (showKick)
                {
                    if (Button(new Rect(W - 112f * U, y + (TwoLineBoxH - BtnH) * 0.5f, 104f * U, BtnH), "踢出", true, true))
                        OnlineRuntime.KickMemberFromUi(m.SteamId, m.Name);
                }
                y += RowStep;
            }
        }

        // ------------------------------------------------------------------ 设置页（F8：隐藏 → 房间 → 留言板；房间面板点“设置”进入）

        private void SaveSettings()
        {
            InariOnlinePlugin.Cfg.Save();
            OnlineRuntime.OnLocalSettingsChanged();
            OnlineRuntime.UpdateHostRulesFromUi();
        }

        private bool ChoiceRow(float x, ref float y, float width, string text, float rowStep)
        {
            bool clicked = Button(new Rect(x, y, width, BtnH), text);
            y += rowStep;
            return clicked;
        }

        private bool StepperRow(float x, ref float y, float width, float rowStep, string label, string value, System.Action onMinus, System.Action onPlus)
        {
            float by = y;
            float plusW = Mathf.Max(48f * U, _theme.Text.LineHeight(PanelScale) + 8f * U);
            float valW = Mathf.Max(92f * U, plusW + 28f * U);
            float minusX = x + width - plusW * 2f - valW - 12f * U;
            float valX = minusX + plusW + 6f * U;
            float plusX = valX + valW + 6f * U;
            float labelW = Mathf.Max(80f * U, minusX - x - 10f * U);
            float lineH = _theme.Text.LineHeight(PanelScale);
            bool minus = Button(new Rect(minusX, by, plusW, BtnH), "-");
            GUI.Box(new Rect(valX, by, valW, BtnH), GUIContent.none, _theme.Box);
            float vw = _theme.Text.MeasureWidth(value, PanelScale);
            if (vw > valW - 8f * U) vw = valW - 8f * U;
            _theme.Text.DrawSingle(valX + (valW - vw) * 0.5f, by + (BtnH - lineH) * 0.5f + 3f * U, value, PanelScale, PixelTheme.ColGold, valW - 8f * U);
            bool plus = Button(new Rect(plusX, by, plusW, BtnH), "+");
            _theme.Text.DrawWrapped(x, by + Mathf.Max(0f, (BtnH - lineH) * 0.5f + 2f * U), label, PanelScale, labelW, PixelTheme.ColText);
            y += rowStep;
            if (minus && onMinus != null) onMinus();
            if (plus && onPlus != null) onPlus();
            return minus || plus;
        }

        private void DrawSettings(int id)
        {
            var t = _theme;
            var cfg = InariOnlinePlugin.Cfg;
            float W = ContentW;
            float y = 0f;
            GUI.BeginGroup(new Rect(GroupX, GroupY, W + 8f, Mathf.Max(120f, _settingsRect.height - GroupY - 4f)));
            DrawHeader(ref y, W, "INARI ONLINE", "F8 关闭");
            Label(0f, ref y, W, Teal("设置"), PanelScale, null, 8f);

            float tabGap = 8f * U;
            float tabW = (W - tabGap * 4f) / 5f;
            // 注意：不要用 _settingsTab==n 作为 Button 的 enabled 参数（那样未选中的分页会被禁用、点不了）；选中分页用 ◆ 标记
            if (Button(new Rect(0f, y, tabW, BtnH), _settingsTab == 0 ? "◆ 界面/剧情" : "界面/剧情")) _settingsTab = 0;
            if (Button(new Rect(tabW + tabGap, y, tabW, BtnH), _settingsTab == 1 ? "◆ 死亡/追赶" : "死亡/追赶")) _settingsTab = 1;
            if (Button(new Rect((tabW + tabGap) * 2f, y, tabW, BtnH), _settingsTab == 2 ? "◆ 联机平衡" : "联机平衡")) _settingsTab = 2;
            if (Button(new Rect((tabW + tabGap) * 3f, y, tabW, BtnH), _settingsTab == 3 ? "◆ 房间" : "房间")) _settingsTab = 3;
            if (Button(new Rect((tabW + tabGap) * 4f, y, tabW, BtnH), _settingsTab == 4 ? "◆ 语音" : "语音")) _settingsTab = 4;
            y += RowStep;
            float step = RowStep;

            if (_settingsTab == 0)
            {
                var languages = Localization.Languages;
                int languageIndex = Localization.SelectedIndex;
                if (ChoiceRow(0f, ref y, W, $"语言：{languages[languageIndex].DisplayName}（点击切换）", step) && languages.Count > 1)
                {
                    cfg.Language.Value = languages[(languageIndex + 1) % languages.Count].Locale;
                    Localization.ApplyLanguage();
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"联机面板字号：{PanelScale}x（{(PanelScale == 1 ? "小" : PanelScale == 2 ? "标准" : "大")}）点击切换", step))
                {
                    cfg.PanelFontScale.Value = cfg.PanelFontScale.Value % 3 + 1;
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"留言板字号：{ChatScale}x（{(ChatScale == 1 ? "小" : ChatScale == 2 ? "标准" : "大")}）点击切换", step))
                {
                    cfg.ChatFontScale.Value = cfg.ChatFontScale.Value % 3 + 1;
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"剧情与房主同步：{(cfg.SyncStoryWithHost.Value ? "开" : "关")}（加入时跳过房主已过剧情并传送到房主位置）", step))
                {
                    cfg.SyncStoryWithHost.Value = !cfg.SyncStoryWithHost.Value;
                    SaveSettings();
                }
                if (!CutsceneSync.Available)
                {
                    Label(0f, ref y, W, Muted("当前版本无法使用全员共同剧情，补丁状态见 F9。"), PanelScale, null, 6f);
                }
                else if (ChoiceRow(0f, ref y, W, $"全员共同剧情（房主设置）：{(cfg.CoopCutsceneAllPlayers.Value ? "开" : "关")}", step))
                {
                    cfg.CoopCutsceneAllPlayers.Value = !cfg.CoopCutsceneAllPlayers.Value;
                    SaveSettings();
                }
                Label(0f, ref y, W, Muted("面板字号预览：合作闯关 ABC 123"), PanelScale, null, 4f);
                Label(0f, ref y, W, Muted("改动立即生效并保存；全员共同剧情只取房主设置，默认关闭。"), PanelScale, null, 6f);
            }
            else if (_settingsTab == 1)
            {
                if (ChoiceRow(0f, ref y, W, $"死亡模式：{(cfg.DeathMode.Value == DeathMode.RespawnAtLastRespawnPoint ? "模式2 · 上一重生点复活" : "模式1 · 观战到新重生点激活")}", step))
                {
                    cfg.DeathMode.Value = cfg.DeathMode.Value == DeathMode.RespawnAtLastRespawnPoint ? DeathMode.SpectateUntilNextRespawnPoint : DeathMode.RespawnAtLastRespawnPoint;
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"死亡惩罚（模式2）：{(cfg.DeathPenaltyEnabled.Value ? "开" : "关")}", step))
                {
                    cfg.DeathPenaltyEnabled.Value = !cfg.DeathPenaltyEnabled.Value;
                    SaveSettings();
                }
                StepperRow(0f, ref y, W, step, "首次死亡等待", $"{cfg.DeathPenaltyBaseSeconds.Value:0}s",
                    () => { cfg.DeathPenaltyBaseSeconds.Value = Mathf.Max(0f, cfg.DeathPenaltyBaseSeconds.Value - 1f); SaveSettings(); },
                    () => { cfg.DeathPenaltyBaseSeconds.Value = Mathf.Min(60f, cfg.DeathPenaltyBaseSeconds.Value + 1f); SaveSettings(); });
                StepperRow(0f, ref y, W, step, "每次死亡增加", $"{cfg.DeathPenaltyIncrementSeconds.Value:0}s",
                    () => { cfg.DeathPenaltyIncrementSeconds.Value = Mathf.Max(0f, cfg.DeathPenaltyIncrementSeconds.Value - 1f); SaveSettings(); },
                    () => { cfg.DeathPenaltyIncrementSeconds.Value = Mathf.Min(30f, cfg.DeathPenaltyIncrementSeconds.Value + 1f); SaveSettings(); });
                StepperRow(0f, ref y, W, step, "等待上限", $"{cfg.DeathPenaltyMaxSeconds.Value:0}s",
                    () => { cfg.DeathPenaltyMaxSeconds.Value = Mathf.Max(0f, cfg.DeathPenaltyMaxSeconds.Value - 5f); SaveSettings(); },
                    () => { cfg.DeathPenaltyMaxSeconds.Value = Mathf.Min(120f, cfg.DeathPenaltyMaxSeconds.Value + 5f); SaveSettings(); });
                if (ChoiceRow(0f, ref y, W, $"追赶传送：{(cfg.CatchUpEnabled.Value ? "开" : "关")}（落后可传到最新重生点）", step))
                {
                    cfg.CatchUpEnabled.Value = !cfg.CatchUpEnabled.Value;
                    SaveSettings();
                }
                StepperRow(0f, ref y, W, step, "相差重生点数", $"{cfg.CatchUpGapThreshold.Value} 个",
                    () => { cfg.CatchUpGapThreshold.Value = Mathf.Max(1, cfg.CatchUpGapThreshold.Value - 1); SaveSettings(); },
                    () => { cfg.CatchUpGapThreshold.Value = Mathf.Min(6, cfg.CatchUpGapThreshold.Value + 1); SaveSettings(); });
                if (ChoiceRow(0f, ref y, W, $"追赶次数限制：{(cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour ? "每人每小时" : cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave ? "每人每存档" : "不限次数")}", step))
                {
                    cfg.CatchUpLimit.Value = cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour ? CatchUpLimitMode.PerSave : cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave ? CatchUpLimitMode.None : CatchUpLimitMode.PerHour;
                    SaveSettings();
                }
                if (cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour)
                {
                    StepperRow(0f, ref y, W, step, "每小时次数", $"{cfg.CatchUpPerHourLimit.Value} 次",
                        () => { cfg.CatchUpPerHourLimit.Value = Mathf.Max(0, cfg.CatchUpPerHourLimit.Value - 1); SaveSettings(); },
                        () => { cfg.CatchUpPerHourLimit.Value = Mathf.Min(20, cfg.CatchUpPerHourLimit.Value + 1); SaveSettings(); });
                }
                else if (cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave)
                {
                    StepperRow(0f, ref y, W, step, "每存档次数", $"{cfg.CatchUpPerSaveLimit.Value} 次",
                        () => { cfg.CatchUpPerSaveLimit.Value = Mathf.Max(0, cfg.CatchUpPerSaveLimit.Value - 1); SaveSettings(); },
                        () => { cfg.CatchUpPerSaveLimit.Value = Mathf.Min(20, cfg.CatchUpPerSaveLimit.Value + 1); SaveSettings(); });
                }
                if (ChoiceRow(0f, ref y, W, $"强制传送：{(cfg.ForceTeleportEnabled.Value ? "开" : "关")}（落后超过阈值时倒计时强制传送）", step))
                {
                    cfg.ForceTeleportEnabled.Value = !cfg.ForceTeleportEnabled.Value;
                    SaveSettings();
                }
                StepperRow(0f, ref y, W, step, "强制阈值（超过）", $"{cfg.ForceTeleportGapThreshold.Value} 个",
                    () => { cfg.ForceTeleportGapThreshold.Value = Mathf.Max(1, cfg.ForceTeleportGapThreshold.Value - 1); SaveSettings(); },
                    () => { cfg.ForceTeleportGapThreshold.Value = Mathf.Min(9, cfg.ForceTeleportGapThreshold.Value + 1); SaveSettings(); });
                StepperRow(0f, ref y, W, step, "强制倒计时", $"{cfg.ForceTeleportCountdownSeconds.Value:0}s",
                    () => { cfg.ForceTeleportCountdownSeconds.Value = Mathf.Max(1f, cfg.ForceTeleportCountdownSeconds.Value - 1f); SaveSettings(); },
                    () => { cfg.ForceTeleportCountdownSeconds.Value = Mathf.Min(60f, cfg.ForceTeleportCountdownSeconds.Value + 1f); SaveSettings(); });
            }
            else if (_settingsTab == 2)
            {
                if (ChoiceRow(0f, ref y, W, $"联机平衡：{(cfg.BalanceEnabled.Value ? "开" : "关")}（对怪物血量/韧性条增幅）", step))
                {
                    cfg.BalanceEnabled.Value = !cfg.BalanceEnabled.Value;
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"增幅方式：{(cfg.BalanceMode.Value == CoopBalanceMode.Fixed ? "固定值" : "每多加入 1 人")}", step))
                {
                    cfg.BalanceMode.Value = cfg.BalanceMode.Value == CoopBalanceMode.Fixed ? CoopBalanceMode.PerAdditionalPlayer : CoopBalanceMode.Fixed;
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"血量增幅单位：{(cfg.BalanceHealthUnit.Value == CoopBonusUnit.Percent ? "百分比 %" : "固定数值")}", step))
                {
                    cfg.BalanceHealthUnit.Value = cfg.BalanceHealthUnit.Value == CoopBonusUnit.Percent ? CoopBonusUnit.Flat : CoopBonusUnit.Percent;
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"韧性增幅单位：{(cfg.BalancePoiseUnit.Value == CoopBonusUnit.Percent ? "百分比 %" : "固定数值")}", step))
                {
                    cfg.BalancePoiseUnit.Value = cfg.BalancePoiseUnit.Value == CoopBonusUnit.Percent ? CoopBonusUnit.Flat : CoopBonusUnit.Percent;
                    SaveSettings();
                }
                if (cfg.BalanceMode.Value == CoopBalanceMode.Fixed)
                {
                    StepperRow(0f, ref y, W, step, cfg.BalanceHealthUnit.Value == CoopBonusUnit.Percent ? "固定血量增幅" : "固定血量数值", $"{cfg.BalanceFixedHealth.Value:0}",
                        () => { cfg.BalanceFixedHealth.Value = Mathf.Max(0f, cfg.BalanceFixedHealth.Value - 5f); SaveSettings(); },
                        () => { cfg.BalanceFixedHealth.Value = Mathf.Min(1000f, cfg.BalanceFixedHealth.Value + 5f); SaveSettings(); });
                    StepperRow(0f, ref y, W, step, cfg.BalancePoiseUnit.Value == CoopBonusUnit.Percent ? "固定韧性增幅" : "固定韧性数值", $"{cfg.BalanceFixedPoise.Value:0}",
                        () => { cfg.BalanceFixedPoise.Value = Mathf.Max(0f, cfg.BalanceFixedPoise.Value - 5f); SaveSettings(); },
                        () => { cfg.BalanceFixedPoise.Value = Mathf.Min(1000f, cfg.BalanceFixedPoise.Value + 5f); SaveSettings(); });
                }
                else
                {
                    StepperRow(0f, ref y, W, step, cfg.BalanceHealthUnit.Value == CoopBonusUnit.Percent ? "每多 1 人血量增幅" : "每多 1 人血量数值", $"{cfg.BalanceHealthPerExtraPlayer.Value:0}",
                        () => { cfg.BalanceHealthPerExtraPlayer.Value = Mathf.Max(0f, cfg.BalanceHealthPerExtraPlayer.Value - 5f); SaveSettings(); },
                        () => { cfg.BalanceHealthPerExtraPlayer.Value = Mathf.Min(1000f, cfg.BalanceHealthPerExtraPlayer.Value + 5f); SaveSettings(); });
                    StepperRow(0f, ref y, W, step, cfg.BalancePoiseUnit.Value == CoopBonusUnit.Percent ? "每多 1 人韧性增幅" : "每多 1 人韧性数值", $"{cfg.BalancePoisePerExtraPlayer.Value:0}",
                        () => { cfg.BalancePoisePerExtraPlayer.Value = Mathf.Max(0f, cfg.BalancePoisePerExtraPlayer.Value - 5f); SaveSettings(); },
                        () => { cfg.BalancePoisePerExtraPlayer.Value = Mathf.Min(1000f, cfg.BalancePoisePerExtraPlayer.Value + 5f); SaveSettings(); });
                }
                Label(0f, ref y, W, Muted("当前效果：" + cfg.BuildBalanceOptions().Describe(cfg.MaxPlayers.Value)), PanelScale, null, 6f);
            }
            else if (_settingsTab == 3)
            {
                if (OnlineRuntime.Role == LobbyRole.Host && OnlineRuntime.Lobby != null)
                {
                    if (ChoiceRow(0f, ref y, W, $"房间类型：{(OnlineRuntime.RoomIsPublic ? "公开" : "私密")}（点击切换）", step))
                        OnlineRuntime.ToggleRoomVisibilityFromUi();
                    if (ChoiceRow(0f, ref y, W, $"房间密码：{(OnlineRuntime.RoomPasswordSet ? "已设置（点击修改）" : "未设置（点击设置）")}", step))
                        OpenPrompt("设置房间密码（留空则取消加密）\n确认后立即生效：之后新加入的玩家需要输入新密码", true,
                            pwd => OnlineRuntime.SetRoomPasswordFromUi(pwd));
                    if (OnlineRuntime.RoomPasswordSet)
                    {
                        if (ChoiceRow(0f, ref y, W, "清除房间密码", step)) OnlineRuntime.ClearRoomPasswordFromUi();
                    }
                    Label(0f, ref y, W, Muted("公开：房间会出现在“可加入的房间”列表并显示当前人数，任何玩家可见可加入。私密：不出现在公开列表，只能通过好友邀请或加入码加入。密码：加密房间加入时需输入密码；修改密码后已连接的玩家不受影响。"), PanelScale, null, 6f);
                    Label(0f, ref y, W, Muted("踢人：在“房间成员”列表中点击好友右侧的“踢出”按钮，对方会离开房间并无法再次加入本次房间。"), PanelScale, null, 6f);
                }
                else if (OnlineRuntime.Role == LobbyRole.Guest)
                {
                    Label(0f, ref y, W, Muted("房间类型与密码由房主设置。"), PanelScale, null, 6f);
                }
                else
                {
                    if (ChoiceRow(0f, ref y, W, $"新建房间类型：{(OnlineRuntime.RoomIsPublic ? "公开" : "私密")}（点击切换）", step))
                        OnlineRuntime.ToggleRoomVisibilityFromUi();
                    if (ChoiceRow(0f, ref y, W, $"新建房间密码：{(OnlineRuntime.RoomPasswordSet ? "已设置（点击修改）" : "不设（点击设置）")}", step))
                        OpenPrompt("设置房间密码（留空则取消加密）", true, pwd => OnlineRuntime.SetRoomPasswordFromUi(pwd));
                    Label(0f, ref y, W, Muted("以上设置在你下次“创建房间”时生效。"), PanelScale, null, 6f);
                }
            }
            else
            {
                if (ChoiceRow(0f, ref y, W, $"语音收发（Steam Voice）：{(cfg.VoiceEnabled.Value ? "开（按住说话）" : "关")} 点击切换", step))
                {
                    cfg.VoiceEnabled.Value = !cfg.VoiceEnabled.Value;
                    VoiceEngine.RefreshEnabled();
                    SaveSettings();
                }
                if (ChoiceRow(0f, ref y, W, $"按键说话：当前 {cfg.VoicePushToTalkKey.Value}（点击切换 V→B→N→G）", step))
                {
                    string cur = (cfg.VoicePushToTalkKey.Value ?? "V").ToUpperInvariant();
                    string next = cur == "V" ? "B" : cur == "B" ? "N" : cur == "N" ? "G" : "V";
                    cfg.VoicePushToTalkKey.Value = next;
                    SaveSettings();
                }
                StepperRow(0f, ref y, W, step, "语音音量", $"{Mathf.RoundToInt(cfg.VoiceVolume.Value * 100f)}%",
                    () => { cfg.VoiceVolume.Value = Mathf.Clamp01(cfg.VoiceVolume.Value - 0.1f); SaveSettings(); },
                    () => { cfg.VoiceVolume.Value = Mathf.Clamp01(cfg.VoiceVolume.Value + 0.1f); SaveSettings(); });
                StepperRow(0f, ref y, W, step, "抖动缓冲", $"{cfg.VoiceJitterMs.Value}ms",
                    () => { cfg.VoiceJitterMs.Value = Mathf.Clamp(cfg.VoiceJitterMs.Value - 10, 40, 150); SaveSettings(); },
                    () => { cfg.VoiceJitterMs.Value = Mathf.Clamp(cfg.VoiceJitterMs.Value + 10, 40, 150); SaveSettings(); });
                if (ChoiceRow(0f, ref y, W, $"自己静音：{(VoiceEngine.SelfMuted ? "静音中" : "正常")}（快捷键 {cfg.VoiceSelfMuteKey.Value}）点击切换", step))
                    VoiceEngine.ToggleSelfMute();
                string speaking = VoiceEngine.IsRecording ? Success("说话中") : (VoiceEngine.IsAnyRemoteSpeaking() ? Teal("队友说话中") : Muted("安静"));
                Label(0f, ref y, W, $"状态：{VoiceEngine.Status} · 本机 {speaking} · 远端 {VoiceEngine.ActivePlaybacks} 人 · 已发 {VoiceEngine.PacketsSent} 包 / 收 {VoiceEngine.PacketsReceived} 包 / 解码 {VoiceEngine.FramesDecoded} 帧（PCM {VoiceEngine.PcmBytesDecoded / 1024} KB，失败 {VoiceEngine.DecodeErrors}）", PanelScale, null, 6f);
                _voicePeerScratch.Clear();
                OnlineRuntime.GetVoicePeerCandidates(_voicePeerScratch);
                if (_voicePeerScratch.Count == 0)
                {
                    Label(0f, ref y, W, Muted("进入联机游戏后，可在这里调节队友的静音与音量。"), PanelScale, null, 4f);
                }
                else
                {
                    for (int pi = 0; pi < _voicePeerScratch.Count; pi++)
                    {
                        byte vpid = _voicePeerScratch[pi];
                        bool vmuted = VoiceEngine.IsSenderMuted(vpid);
                        string vname = OnlineRuntime.GetVoicePeerDisplayName(vpid);
                        if (ChoiceRow(0f, ref y, W, $"P{vpid} {vname}：{(vmuted ? "已静音" : "正常")} 点击切换静音", step))
                            VoiceEngine.SetSenderMuted(vpid, !vmuted);
                        int vpct = Mathf.RoundToInt(VoiceEngine.GetSenderVolume(vpid) * 100f);
                        StepperRow(0f, ref y, W, step, $"P{vpid} 语音音量", $"{vpct}%",
                            () => VoiceEngine.SetSenderVolume(vpid, VoiceEngine.GetSenderVolume(vpid) - 0.1f),
                            () => VoiceEngine.SetSenderVolume(vpid, VoiceEngine.GetSenderVolume(vpid) + 0.1f));
                    }
                }
                Label(0f, ref y, W, Muted("收发开关只影响本机，房主仍会为其他客人转发。语音使用系统默认麦克风。队友偏好按 SteamID 保存。"), PanelScale, null, 6f);
            }

            Label(0f, ref y, W, Muted("提示：字号、剧情开关为个人设置；其余为房间规则，以房主设置为准。"), PanelScale, null, 6f);
            if (Button(new Rect(0f, y, 260f * U, BtnH), "返回房间")) _f8Mode = 1;
            y += RowStep;

            GUI.EndGroup();
            _settingsContentHeight = y + 4f * U;
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 34f));
        }

        // ------------------------------------------------------------------ F9 诊断（技术细节都放这里）

        private void DrawDiagnostics(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var cfg = InariOnlinePlugin.Cfg;
            float W = ContentW;
            float y = 0f;
            GUI.BeginGroup(new Rect(GroupX, GroupY, W + 8f, Mathf.Max(120f, _diagRect.height - GroupY - 4f)));

            DrawHeader(ref y, W, "INARI ONLINE", "F9 关闭");
            Label(0f, ref y, W, $"诊断信息 · v{PluginInfo.Version} · 协议 {PluginInfo.ProtocolVersion} · 角色 {Gold(CoopRuntime.Role.ToString())}", PanelScale, null, 8f);

            var gate = plugin.Gate;
            if (gate != null)
            {
                Label(0f, ref y, W, gate.OnlineAllowed ? Success("版本门禁：" + gate.Status) : Danger("版本门禁：" + gate.Status), PanelScale, null, 2f);
            }
            if (plugin.Fingerprint != null)
            {
                var fp = plugin.Fingerprint;
                Label(0f, ref y, W, $"{Muted("Build GUID")} {fp.BuildGuid}", PanelScale, null, 2f);
                Label(0f, ref y, W, $"{Muted("指纹")} {fp.ShortTag}…（完整值见日志）", PanelScale, null, 4f);
            }
            Label(0f, ref y, W, $"联机入口 {(plugin.OnlineEntryAvailable ? Success("可用") : Danger("禁用"))}", PanelScale, null, 4f);
            var report = plugin.Patches;
            if (report != null)
            {
                Label(0f, ref y, W, $"{Gold("必需补丁")} {report.RequiredAppliedCount}/{report.RequiredCount} · 全部 {report.AppliedCount}/{report.Entries.Count}", PanelScale, null, 2f);
                foreach (var p in report.Entries)
                {
                    if (p.Applied) continue;
                    string kind = p.Required ? Danger("必需") : Muted("可选");
                    Label(0f, ref y, W, $"{kind} {p.Name} · {p.Error}", PanelScale, null, 4f);
                }
            }

            Box(0f, ref y, W,
                $"{Teal("STEAM")} {(OnlineRuntime.Attached ? Success("已连接") : Muted("未附着"))} · 中继 {(OnlineRuntime.RelayReady ? Success("就绪") : Muted("未就绪"))} · 隧道 {(OnlineRuntime.TunnelReady ? Success("已建立") : Muted("未建立"))}",
                $"状态：{OnlineRuntime.Status}",
                string.IsNullOrEmpty(OnlineRuntime.TunnelInfo) ? Dim(" ") : OnlineRuntime.TunnelInfo);

            string penalty = cfg.DeathPenaltyEnabled.Value
                ? $"惩罚 {cfg.DeathPenaltyBaseSeconds.Value:0.#}s 起每次 +{cfg.DeathPenaltyIncrementSeconds.Value:0.#}s 上限 {cfg.DeathPenaltyMaxSeconds.Value:0.#}s"
                : "无惩罚";
            string limit = cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour ? $"{cfg.CatchUpPerHourLimit.Value} 次/小时/人"
                : cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave ? $"{cfg.CatchUpPerSaveLimit.Value} 次/存档/人" : "不限";
            Box(0f, ref y, W,
                $"{Gold("规则")} 死亡：模式 {(int)cfg.DeathMode.Value}（{penalty}）",
                $"追赶传送：{(cfg.CatchUpEnabled.Value ? "开" : "关")}，相差 ≥ {cfg.CatchUpGapThreshold.Value} 点，限制 {limit}；强制 {(cfg.ForceTeleportEnabled.Value ? $"开（超过 {cfg.ForceTeleportGapThreshold.Value} 点，{cfg.ForceTeleportCountdownSeconds.Value:0.#}s）" : "关")}",
                $"联机平衡：{cfg.BuildBalanceOptions().Describe(cfg.MaxPlayers.Value)}",
                $"剧情：与房主同步（仅加入时执行）={(cfg.SyncStoryWithHost.Value ? "开" : "关")}，全员共同剧情={(OnlineRuntime.RoomCoopCutscene ? "开" : "关")}（房主设置）",
                $"记号归属：{(CoopRuntime.AuthoritativeMarkRules ? "已启用" : "未启用")} · 已登记 {CoopRuntime.Marks.GetAllOwners().Count} 个");

            Label(0f, ref y, W, Muted($"字体：{t.Text.Status}"), PanelScale, null, 2f);
            Label(0f, ref y, W, Dim("F6 清除克隆 / F7 生成克隆实验（仅关卡内）。"), PanelScale, null, 2f);

            GUI.EndGroup();
            _diagContentHeight = y + 4f * U;
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 34f));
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
