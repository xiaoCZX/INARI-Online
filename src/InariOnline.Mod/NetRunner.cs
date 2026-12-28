using System;
using System.Collections.Generic;
using System.Globalization;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Game;
using InariOnline.Game.Coop;
using InariOnline.Steam;
using UnityEngine;
using UnityEngine.InputSystem;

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
        private const int BodyScale = 2;
        private const int TitleScale = 3;
        private const float ContentWidth = 852f; // 窗口宽 924 - 边框/内边距

        private bool _showOverlay;
        private bool _showLobbyPanel;
        private bool _showFriendList;
        private bool _autoHostTried;
        private bool _autoCloneTried;
        private bool _cloneExperimentActive;
        private Rect _diagRect = new Rect(24f, 92f, 924f, 860f);
        private Rect _lobbyRect = new Rect(24f, 92f, 924f, 860f);
        private float _diagContentHeight, _lobbyContentHeight;
        private PixelTheme _theme;
        private string _joinCodeText = string.Empty;
        private string _joinCodeMessage = string.Empty;
        private string _toast = string.Empty;
        private float _toastUntil;
        private List<OnlineRuntime.FriendEntry> _friends = new List<OnlineRuntime.FriendEntry>();
        private float _nextFriendsRefresh;

        private void Start()
        {
            _showOverlay = false;      // 默认隐藏；F9 打开
            _showLobbyPanel = false;   // 默认隐藏；F8 或左上角按钮打开
            _theme = PixelTheme.Create();
            InariOnlinePlugin.Log.LogInfo("[UI] " + _theme.Text.Status);
        }

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.f9Key.wasPressedThisFrame) _showOverlay = !_showOverlay;
                if (kb.f8Key.wasPressedThisFrame)
                {
                    _showLobbyPanel = !_showLobbyPanel;
                    if (!_showLobbyPanel) _showFriendList = false;
                }
            }

            OnlineRuntime.Poll();
            UpdateCloneExperiment(kb);

            if (InariOnlinePlugin.Cfg.AutoHostLobby.Value && !_autoHostTried && OnlineRuntime.Attached && !OnlineRuntime.Busy && OnlineRuntime.Role == LobbyRole.None)
            {
                _autoHostTried = true;
                InariOnlinePlugin.Log.LogInfo("[Online] AutoHostLobby 测试开关：自动创建大厅");
                OnlineRuntime.HostFromUi();
            }
        }

        private void OnGUI()
        {
            if (_theme == null) _theme = PixelTheme.Create();
            DrawLauncherButton();
            DrawGatherHud();
            if (_showOverlay)
            {
                _diagRect = GUI.Window(0x494E4152, _diagRect, DrawDiagnostics, GUIContent.none, _theme.Window);
                _diagRect.height = Mathf.Clamp(_diagContentHeight + 34f, 200f, Mathf.Max(240f, Screen.height - _diagRect.y - 8f));
            }
            if (_showLobbyPanel)
            {
                _lobbyRect = GUI.Window(0x494E4153, _lobbyRect, DrawLobby, GUIContent.none, _theme.Window);
                _lobbyRect.height = Mathf.Clamp(_lobbyContentHeight + 34f, 200f, Mathf.Max(240f, Screen.height - _lobbyRect.y - 8f));
            }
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
            var textCol = _showLobbyPanel ? PixelTheme.ColGold : new Color(PixelTheme.ColText.r, PixelTheme.ColText.g, PixelTheme.ColText.b, 0.92f);
            float w = t.Text.MeasureWidth("联机 F8", BodyScale);
            t.Text.DrawSingle(rect.x + (rect.width - w) * 0.5f, rect.y + (rect.height - t.Text.LineHeight(BodyScale)) * 0.5f + 5f, "联机 F8", BodyScale, textCol, rect.width - 12f);
            if (OnlineRuntime.Role != LobbyRole.None)
            {
                GUI.color = new Color(PixelTheme.ColGold.r, PixelTheme.ColGold.g, PixelTheme.ColGold.b, 0.95f);
                GUI.DrawTexture(new Rect(rect.x + 8f, rect.y + 8f, 8f, 8f), Texture2D.whiteTexture);
                GUI.color = prev;
            }
            if (clicked)
            {
                _showLobbyPanel = !_showLobbyPanel;
                if (!_showLobbyPanel) _showFriendList = false;
            }
        }

        // ------------------------------------------------------------------ 游戏内召集 HUD（始终可用，不需要打开大厅）

        private void DrawGatherHud()
        {
            if (OnlineRuntime.Role == LobbyRole.None) return;
            if (!OnlineRuntime.SelfInBossFight && !OnlineRuntime.CanGoToBoss && OnlineRuntime.PendingInvite == null &&
                string.IsNullOrEmpty(OnlineRuntime.GatherNotice)) return;
            var t = _theme;
            float x = 18f;
            float y = 80f;
            float w = 600f;

            var inv = OnlineRuntime.PendingInvite;
            if (inv != null && Time.unscaledTime < OnlineRuntime.PendingInviteDeadline)
            {
                float rem = Mathf.Max(0f, OnlineRuntime.PendingInviteDeadline - Time.unscaledTime);
                float boxH = 172f;
                GUI.Box(new Rect(x, y, w, boxH), GUIContent.none, t.Box);
                t.Text.DrawWrapped(x + 12f, y + 8f,
                    $"{Gold("【召集】")}{OnlineRuntime.GetPlayerDisplayName(inv.Summoner)} 邀请你传送到对方位置（{rem:0} 秒）",
                    BodyScale, w - 24f, PixelTheme.ColText);
                if (Button(new Rect(x + 12f, y + boxH - 62f, 220f, 52f), "同意前往")) OnlineRuntime.RespondInviteFromUi(true);
                if (Button(new Rect(x + 244f, y + boxH - 62f, 140f, 52f), "拒绝", true, true)) OnlineRuntime.RespondInviteFromUi(false);
                y += boxH + 8f;
            }

            float bx = x;
            if (OnlineRuntime.SelfInBossFight)
            {
                float activeRem = OnlineRuntime.ActiveGatherRemaining;
                string label = activeRem > 0f ? $"召集进行中 {activeRem:0}s" : "召集队友";
                if (Button(new Rect(bx, y, 250f, 54f), label, activeRem <= 0f)) OnlineRuntime.RequestGatherFromUi();
                bx += 262f;
            }
            if (OnlineRuntime.CanGoToBoss)
            {
                if (Button(new Rect(bx, y, 250f, 54f), "前往 BOSS 战")) OnlineRuntime.GoToBossFromUi();
                bx += 262f;
            }
            if (bx > x) y += 62f;

            if (!string.IsNullOrEmpty(OnlineRuntime.GatherNotice) && Time.unscaledTime < OnlineRuntime.GatherNoticeUntil)
            {
                float h = t.Text.MeasureHeight(OnlineRuntime.GatherNotice, BodyScale, w - 24f);
                GUI.Box(new Rect(x, y, w, h + 16f), GUIContent.none, t.Box);
                t.Text.DrawWrapped(x + 12f, y + 8f, OnlineRuntime.GatherNotice, BodyScale, w - 24f, PixelTheme.ColText);
            }
        }

        private void ToggleStorySetting(BepInEx.Configuration.ConfigEntry<bool> entry, bool isRoomRule)
        {
            entry.Value = !entry.Value;
            InariOnlinePlugin.Cfg.Save();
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

        private float MeasureHeight(string text, float width) => _theme.Text.MeasureHeight(text, BodyScale, width);

        private float Label(float x, ref float y, float width, string text, int scale = BodyScale, Color? color = null, float gap = 4f)
        {
            float h = _theme.Text.DrawWrapped(x, y, text, scale, width, color ?? PixelTheme.ColText);
            y += h + gap;
            return h;
        }

        private float Box(float x, ref float y, float width, params string[] lines)
        {
            float inner = width - 24f;
            float textH = 0f;
            foreach (var l in lines) textH += MeasureHeight(l, inner) + 2f;
            float boxH = textH + 18f;
            GUI.Box(new Rect(x, y, width, boxH), GUIContent.none, _theme.Box);
            float cy = y + 9f;
            foreach (var l in lines)
            {
                float lh = _theme.Text.DrawWrapped(x + 12f, cy, l, BodyScale, inner, PixelTheme.ColText);
                cy += lh + 2f;
            }
            y += boxH + 8f;
            return boxH;
        }

        private bool Button(Rect r, string text, bool enabled = true, bool danger = false)
        {
            bool hover = enabled && r.Contains(Event.current.mousePosition);
            var style = !enabled ? _theme.ButtonDisabled : (hover ? _theme.ButtonHover : _theme.Button);
            bool clicked = GUI.Button(r, GUIContent.none, style) && enabled;
            Color col = !enabled ? PixelTheme.ColDim : (danger ? PixelTheme.ColDanger : PixelTheme.ColText);
            float w = _theme.Text.MeasureWidth(text, BodyScale);
            if (w > r.width - 16f) w = r.width - 16f;
            float tx = r.x + (r.width - w) * 0.5f;
            float ty = r.y + (r.height - _theme.Text.LineHeight(BodyScale)) * 0.5f + 5f;
            _theme.Text.DrawSingle(tx, ty, text, BodyScale, col, r.width - 16f);
            return clicked;
        }

        private void DrawHeader(ref float y, float width, string title, string hint)
        {
            _theme.Text.DrawSingle(0f, y, title, TitleScale, PixelTheme.ColGold, width - 170f);
            float hw = _theme.Text.MeasureWidth(hint, BodyScale);
            _theme.Text.DrawSingle(width - hw, y + 14f, hint, BodyScale, PixelTheme.ColMuted, 170f);
            y += _theme.Text.LineHeight(TitleScale) + 2f;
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
            float W = ContentWidth;
            float y = 0f;
            GUI.BeginGroup(new Rect(18f, 13f, W + 8f, Mathf.Max(160f, _lobbyRect.height - 18f)));

            DrawHeader(ref y, W, "INARI ONLINE", "F8 关闭");
            Label(0f, ref y, W, Teal("双人合作 · 一起闯关"), BodyScale, null, 10f);
            if (!string.IsNullOrEmpty(_toast) && Time.unscaledTime < _toastUntil)
            {
                Box(0f, ref y, W, Gold("【提示】" + _toast));
            }

            if (plugin.Gate == null || !plugin.Gate.OnlineAllowed)
            {
                Box(0f, ref y, W, "当前游戏版本暂不支持联机。", "请等待模组更新；单机游戏不受影响。");
                FinishLobby(ref y);
                return;
            }
            if (!OnlineRuntime.Attached)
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
                float half = (W - 12f) / 2f;
                if (Button(new Rect(0f, y, half, 54f), "创建房间", !OnlineRuntime.Busy)) OnlineRuntime.HostFromUi();
                if (Button(new Rect(half + 12f, y, half, 54f), "搜索房间", !OnlineRuntime.Busy)) OnlineRuntime.SearchFromUi();
                y += 66f;

                float fieldW = W - 130f - 12f;
                Label(0f, ref y, W, Gold("输入加入码加入好友的房间"), BodyScale, null, 4f);
                float rowY = y;
                _joinCodeText = FilterDigits(GUI.TextField(new Rect(0f, rowY, fieldW, 52f), _joinCodeText, 24, t.TextField), 24);
                if (Button(new Rect(fieldW + 12f, rowY, 118f, 52f), "加入", _joinCodeText.Length >= 6 && !OnlineRuntime.Busy))
                {
                    if (ulong.TryParse(_joinCodeText, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code != 0)
                    {
                        _joinCodeMessage = string.Empty;
                        OnlineRuntime.JoinFromUi(code);
                    }
                    else _joinCodeMessage = "加入码格式不正确";
                }
                y += 60f;
                Label(0f, ref y, W, Muted("加入码是约 17~19 位的一长串数字，请完整粘贴（Ctrl+V）后点“加入”；或接受好友发来的 Steam 邀请。"), BodyScale, null, 8f);
                if (!string.IsNullOrEmpty(_joinCodeMessage)) Label(0f, ref y, W, Danger(_joinCodeMessage), BodyScale, null, 6f);

                if (!string.IsNullOrEmpty(OnlineRuntime.Status) && OnlineRuntime.Status != "Steam 已就绪")
                {
                    Box(0f, ref y, W, OnlineRuntime.Busy ? Teal(OnlineRuntime.Status) : OnlineRuntime.Status);
                }
                Label(0f, ref y, W, $"{Gold("可加入的房间")}  <color=#{Hex(PixelTheme.ColMuted)}>（{OnlineRuntime.SearchResults.Count}）</color>", BodyScale, null, 6f);
                int shown = 0;
                foreach (var s in OnlineRuntime.SearchResults)
                {
                    if (++shown > 5) break;
                    GUI.Box(new Rect(0f, y, W, 56f), GUIContent.none, t.Box);
                    string stateText = s.State == "playing" ? "游戏中" : "等待中";
                    string compat = s.Compatible ? Success("可加入") : Danger("版本不同");
                    t.Text.DrawSingle(12f, y + 14f, $"{s.HostName} · {s.Members}/{s.MaxPlayers} 人 · {stateText} · {compat}", BodyScale, PixelTheme.ColText, W - 140f);
                    if (Button(new Rect(W - 116f, y + 6f, 108f, 44f), "加入", s.Compatible && !OnlineRuntime.Busy)) OnlineRuntime.JoinFromUi(s.LobbyId);
                    y += 64f;
                }
                if (OnlineRuntime.SearchResults.Count == 0)
                {
                    Box(0f, ref y, W, Dim("还没有找到房间。可以让好友先创建房间，再用加入码加入。"));
                }
            }
            else if (role == LobbyRole.Host && lobby != null)
            {
                Label(0f, ref y, W, Teal("房间已创建，等待好友加入"), BodyScale, null, 6f);
                Box(0f, ref y, W, $"加入码：{Gold(lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture))}");
                float third = (W - 24f) / 3f;
                if (Button(new Rect(0f, y, third, 54f), "复制加入码"))
                {
                    GUIUtility.systemCopyBuffer = lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture);
                    _joinCodeMessage = string.Empty;
                    ShowToast("加入码已复制，发给好友即可");
                }
                if (Button(new Rect(third + 12f, y, third, 54f), "邀请好友"))
                {
                    _friends = OnlineRuntime.GetFriendsForInvite();
                    _showFriendList = true;
                }
                if (Button(new Rect((third + 12f) * 2f, y, third, 54f), "关闭房间", true, true)) OnlineRuntime.LeaveFromUi();
                y += 66f;
                if (!string.IsNullOrEmpty(_joinCodeMessage)) Label(0f, ref y, W, Muted(_joinCodeMessage), BodyScale, null, 4f);
                if (!string.IsNullOrEmpty(OnlineRuntime.LastInviteMessage)) Label(0f, ref y, W, Teal(OnlineRuntime.LastInviteMessage), BodyScale, null, 4f);
                DrawMembers(lobby, ref y, W);
                float sh = (W - 12f) / 2f;
                if (Button(new Rect(0f, y, sh, 52f), $"全员共同剧情：{(InariOnlinePlugin.Cfg.CoopCutsceneAllPlayers.Value ? "开" : "关")}")) ToggleStorySetting(InariOnlinePlugin.Cfg.CoopCutsceneAllPlayers, true);
                if (Button(new Rect(sh + 12f, y, sh, 52f), $"剧情与房主同步：{(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value ? "开" : "关")}")) ToggleStorySetting(InariOnlinePlugin.Cfg.SyncStoryWithHost, false);
                y += 60f;
                Label(0f, ref y, W, Muted("全员共同剧情（只取房主设置，默认关）：开启后任意一人触发新剧情时所有人同时展示。剧情与房主同步为个人设置：自动跳过房主已看过的剧情。"), BodyScale, null, 6f);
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
                Label(0f, ref y, W, Teal("已加入房间"), BodyScale, null, 6f);
                DrawMembers(lobby, ref y, W);
                float gh = (W - 12f) / 2f;
                if (Button(new Rect(0f, y, gh, 52f), $"剧情与房主同步：{(InariOnlinePlugin.Cfg.SyncStoryWithHost.Value ? "开" : "关")}")) ToggleStorySetting(InariOnlinePlugin.Cfg.SyncStoryWithHost, false);
                GUI.Box(new Rect(gh + 12f, y, gh, 52f), GUIContent.none, t.Box);
                t.Text.DrawSingle(gh + 24f, y + 17f, $"全员共同剧情：{(OnlineRuntime.RoomCoopCutscene ? "开" : "关")}（房主设置）", BodyScale, PixelTheme.ColMuted, gh - 20f);
                y += 60f;
                if (Button(new Rect(0f, y, gh, 54f), "离开房间", true, true)) OnlineRuntime.LeaveFromUi();
                y += 66f;
                string status;
                string sub;
                if (OnlineRuntime.ClientInGame)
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
            }

            FinishLobby(ref y);
        }

        private void DrawFriendList(ref float y, float W)
        {
            var t = _theme;
            Label(0f, ref y, W, Gold("邀请好友"), BodyScale, null, 4f);
            Label(0f, ref y, W, Muted("点好友右侧的“邀请”，对方在 Steam 中接受后会自动加入。状态可能有延迟，显示离线的好友也可尝试邀请。"), BodyScale, null, 8f);
            int shown = 0;
            foreach (var f in _friends)
            {
                if (++shown > 9) break;
                GUI.Box(new Rect(0f, y, W, 58f), GUIContent.none, t.Box);
                t.Text.DrawSingle(12f, y + 6f, f.Name, BodyScale, PixelTheme.ColText, W - 150f);
                t.Text.DrawSingle(12f, y + 28f, f.PlayingThisGame ? Success(f.Status) : Muted(f.Status), BodyScale, PixelTheme.ColText, W - 150f);
                if (Button(new Rect(W - 126f, y + 5f, 116f, 46f), "邀请", true))
                {
                    if (OnlineRuntime.InviteFriend(f.SteamId)) ShowToast("邀请已发送，等待对方在 Steam 中接受");
                }
                y += 66f;
            }
            if (_friends.Count == 0) Box(0f, ref y, W, Dim("好友列表为空（请先在 Steam 中添加好友）。"));
            else if (_friends.Count > 9) Label(0f, ref y, W, Muted($"仅显示前 9 位好友（共 {_friends.Count} 位）。"), BodyScale, null, 6f);
            if (!string.IsNullOrEmpty(OnlineRuntime.LastInviteMessage)) Box(0f, ref y, W, Teal(OnlineRuntime.LastInviteMessage));
            if (Button(new Rect(0f, y, 220f, 54f), "返回房间")) _showFriendList = false;
            y += 60f;
        }

        private void FinishLobby(ref float y)
        {
            GUI.EndGroup();
            _lobbyContentHeight = y + 4f;
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 34f));
        }

        private void DrawMembers(SteamLobbyService lobby, ref float y, float W)
        {
            var t = _theme;
            var members = lobby.GetMembers();
            Label(0f, ref y, W, $"{Gold("房间成员")}  <color=#{Hex(PixelTheme.ColMuted)}>{members.Count}/{lobby.MaxPlayers}</color>", BodyScale, null, 6f);
            foreach (var m in members)
            {
                GUI.Box(new Rect(0f, y, W, 58f), GUIContent.none, t.Box);
                string role = m.IsHost ? Gold("房主") : Teal("好友");
                t.Text.DrawSingle(12f, y + 6f, $"{m.Name}   {role}", BodyScale, PixelTheme.ColText, W - 24f);
                string state = m.IsHost ? "房间创建者" : (m.Ready == "1" ? Success("已准备") : Muted("已加入"));
                t.Text.DrawSingle(12f, y + 28f, state, BodyScale, PixelTheme.ColText, W - 24f);
                y += 66f;
            }
        }

        // ------------------------------------------------------------------ F9 诊断（技术细节都放这里）

        private void DrawDiagnostics(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var cfg = InariOnlinePlugin.Cfg;
            float W = ContentWidth;
            float y = 0f;
            GUI.BeginGroup(new Rect(18f, 13f, W + 8f, Mathf.Max(160f, _diagRect.height - 18f)));

            DrawHeader(ref y, W, "INARI ONLINE", "F9 关闭");
            Label(0f, ref y, W, $"诊断信息 · v{PluginInfo.Version} · 协议 {PluginInfo.ProtocolVersion} · 角色 {Gold(CoopRuntime.Role.ToString())}", BodyScale, null, 8f);

            var gate = plugin.Gate;
            if (gate != null)
            {
                Label(0f, ref y, W, gate.OnlineAllowed ? Success("版本门禁：" + gate.Status) : Danger("版本门禁：" + gate.Status), BodyScale, null, 2f);
            }
            if (plugin.Fingerprint != null)
            {
                var fp = plugin.Fingerprint;
                Label(0f, ref y, W, $"{Muted("Build GUID")} {fp.BuildGuid}", BodyScale, null, 2f);
                Label(0f, ref y, W, $"{Muted("指纹")} {fp.ShortTag}…（完整值见日志）", BodyScale, null, 4f);
            }
            Label(0f, ref y, W, $"联机入口 {(plugin.OnlineEntryAvailable ? Success("可用") : Danger("禁用"))} · 单机 {(cfg.Enabled.Value ? Success("开启") : Danger("关闭"))}", BodyScale, null, 8f);

            Box(0f, ref y, W,
                $"{Teal("STEAM")} {(OnlineRuntime.Attached ? Success("已连接") : Muted("连接中"))} · 中继 {(OnlineRuntime.RelayReady ? Success("就绪") : Muted("协商中"))} · 隧道 {(OnlineRuntime.TunnelReady ? Success("已建立") : Muted("未建立"))}",
                $"状态：{OnlineRuntime.Status}",
                string.IsNullOrEmpty(OnlineRuntime.TunnelInfo) ? Dim(" ") : OnlineRuntime.TunnelInfo);

            string patches = string.Empty;
            foreach (var p in plugin.Patches.Entries) patches += (p.Applied ? Success("◆") : Danger("◇")) + p.Name + "  ";
            Label(0f, ref y, W, $"{Gold("补丁")} {plugin.Patches.AppliedCount}/{plugin.Patches.Entries.Count}  {patches}", BodyScale, null, 6f);

            string penalty = cfg.DeathPenaltyEnabled.Value
                ? $"惩罚 {cfg.DeathPenaltyBaseSeconds.Value:0.#}s 起每次 +{cfg.DeathPenaltyIncrementSeconds.Value:0.#}s 上限 {cfg.DeathPenaltyMaxSeconds.Value:0.#}s"
                : "无惩罚";
            string limit = cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour ? $"{cfg.CatchUpPerHourLimit.Value} 次/小时/人"
                : cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave ? $"{cfg.CatchUpPerSaveLimit.Value} 次/存档/人" : "不限";
            Box(0f, ref y, W,
                $"{Gold("规则")} 死亡：模式 {(int)cfg.DeathMode.Value}（{penalty}）",
                $"追赶传送：{(cfg.CatchUpEnabled.Value ? "开" : "关")}，相差 ≥ {cfg.CatchUpGapThreshold.Value} 点，限制 {limit}；强制 {(cfg.ForceTeleportEnabled.Value ? $"开（超过 {cfg.ForceTeleportGapThreshold.Value} 点，{cfg.ForceTeleportCountdownSeconds.Value:0.#}s）" : "关")}",
                $"联机平衡：{cfg.BuildBalanceOptions().Describe(cfg.MaxPlayers.Value)}",
                $"剧情：与房主同步={(cfg.SyncStoryWithHost.Value ? "开" : "关")}，全员共同剧情={(OnlineRuntime.RoomCoopCutscene ? "开" : "关")}（房主设置）",
                $"记号归属：{(CoopRuntime.AuthoritativeMarkRules ? "已启用" : "未启用")} · 已登记 {CoopRuntime.Marks.GetAllOwners().Count} 个");

            Label(0f, ref y, W, Muted($"字体：{t.Text.Status}"), BodyScale, null, 2f);
            Label(0f, ref y, W, Dim("F6 清除克隆 / F7 生成克隆实验（仅关卡内）。"), BodyScale, null, 2f);

            GUI.EndGroup();
            _diagContentHeight = y + 4f;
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
