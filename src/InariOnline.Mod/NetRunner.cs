using System.Globalization;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Rules;
using InariOnline.Game;
using InariOnline.Steam;
using UnityEngine;
using UnityEngine.InputSystem;

namespace InariOnline.Mod
{
    /// <summary>
    /// 常驻驱动组件：每帧统一轮询 Steam 回调、大厅状态、回环泵与 LiteNetLib（全部主线程），
    /// 并提供像素风 F9 诊断覆盖层与 F8 联机大厅面板（Zpix 字体）。
    /// </summary>
    public sealed class NetRunner : MonoBehaviour
    {
        private bool _showOverlay;
        private bool _showLobbyPanel;
        private bool _autoHostTried;
        private Rect _window = new Rect(24f, 24f, 600f, 560f);
        private Rect _lobbyWindow = new Rect(640f, 24f, 600f, 620f);
        private PixelTheme _theme;

        private void Start()
        {
            _showOverlay = InariOnlinePlugin.Cfg.ShowOverlay.Value;
            _showLobbyPanel = InariOnlinePlugin.Cfg.ShowLobbyPanel.Value;
            _theme = PixelTheme.Create();
        }

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.f9Key.wasPressedThisFrame) _showOverlay = !_showOverlay;
                if (kb.f8Key.wasPressedThisFrame) _showLobbyPanel = !_showLobbyPanel;
            }

            OnlineRuntime.Poll();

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
            if (_showOverlay)
            {
                _window = GUI.Window(0x494E4152, _window, DrawDiagnostics, GUIContent.none, _theme.Window);
            }
            if (_showLobbyPanel)
            {
                _lobbyWindow = GUI.Window(0x494E4153, _lobbyWindow, DrawLobby, GUIContent.none, _theme.Window);
            }
        }

        private static string C(Color c) => ColorUtility.ToHtmlStringRGB(c);
        private string Gold(string s) => $"<color=#{C(PixelTheme.ColGold)}>{s}</color>";
        private string Teal(string s) => $"<color=#{C(PixelTheme.ColTeal)}>{s}</color>";
        private string Muted(string s) => $"<color=#{C(PixelTheme.ColMuted)}>{s}</color>";
        private string Danger(string s) => $"<color=#{C(PixelTheme.ColDanger)}>{s}</color>";
        private string Success(string s) => $"<color=#{C(PixelTheme.ColSuccess)}>{s}</color>";

        private void DrawTitle(string text, string hint)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(text, _theme.Title);
            GUILayout.FlexibleSpace();
            GUILayout.Label(Muted(hint), _theme.Small);
            GUILayout.EndHorizontal();
            GUILayout.Space(2f);
        }

        // ------------------------------------------------------------------ F9 诊断

        private void DrawDiagnostics(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var cfg = InariOnlinePlugin.Cfg;
            DrawTitle("INARI ONLINE · 诊断", "F9 关闭");
            GUILayout.Label($"v{PluginInfo.Version} · 协议 {PluginInfo.ProtocolVersion} · 角色 {Gold(CoopRuntime.Role.ToString())}", t.SubTitle);
            GUILayout.Space(4f);

            var gate = plugin.Gate;
            if (gate != null)
            {
                string state = gate.OnlineAllowed ? Success("版本门禁：" + gate.Status) : Danger("版本门禁：" + gate.Status);
                GUILayout.Label(state, t.Label);
                GUILayout.Label(gate.Message, t.Label);
            }
            if (plugin.Fingerprint != null)
            {
                var fp = plugin.Fingerprint;
                GUILayout.Label($"{Muted("Build GUID")}  {fp.BuildGuid}", t.Label);
                GUILayout.Label($"{Muted("构建指纹")}  {fp.ShortTag}…（完整值见日志）", t.Label);
            }
            GUILayout.Label($"联机入口 {(plugin.OnlineEntryAvailable ? Success("可用") : Danger("禁用"))}　单机模式 {(cfg.Enabled.Value ? Success("开启") : Danger("关闭"))}", t.Label);

            GUILayout.Space(4f);
            GUILayout.BeginVertical(t.Box);
            GUILayout.Label($"{Teal("STEAM")}  {(OnlineRuntime.Attached ? Success("已连接") : Muted("连接中…"))}　中继 {(OnlineRuntime.RelayReady ? Success("就绪") : Muted("协商中"))}　隧道 {(OnlineRuntime.TunnelReady ? Success("已建立") : Muted("未建立"))}", t.Label);
            GUILayout.Label($"状态：{OnlineRuntime.Status}", t.Label);
            if (!string.IsNullOrEmpty(OnlineRuntime.TunnelInfo)) GUILayout.Label(OnlineRuntime.TunnelInfo, t.Small);
            GUILayout.EndVertical();

            GUILayout.Space(4f);
            GUILayout.Label($"补丁健康检查  {plugin.Patches.AppliedCount}/{plugin.Patches.Entries.Count}", t.SubTitle);
            foreach (var p in plugin.Patches.Entries)
            {
                GUILayout.Label($"  {(p.Applied ? Success("◆") : Danger("◇"))} {(p.Applied ? p.Name : Danger(p.Name + "  [" + p.Error + "]"))}", t.Small);
            }

            GUILayout.Space(4f);
            GUILayout.Label("合作规则（房主生效）", t.SubTitle);
            string penalty = cfg.DeathPenaltyEnabled.Value
                ? $"（{cfg.DeathPenaltyBaseSeconds.Value:0.#}s 起，每次 +{cfg.DeathPenaltyIncrementSeconds.Value:0.#}s，上限 {cfg.DeathPenaltyMaxSeconds.Value:0.#}s）"
                : "（关闭：立即复活）";
            GUILayout.Label($"  {Gold("死亡")}　模式 {(int)cfg.DeathMode.Value}·{cfg.DeathMode.Value}　死亡惩罚 {cfg.DeathPenaltyEnabled.Value}{penalty}", t.Label);
            string limit = cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour ? $"{cfg.CatchUpPerHourLimit.Value} 次/小时/人"
                : cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave ? $"{cfg.CatchUpPerSaveLimit.Value} 次/存档/人" : "不限次数";
            GUILayout.Label($"  {Gold("追赶")}　{(cfg.CatchUpEnabled.Value ? "开启" : "关闭")}　相差 ≥ {cfg.CatchUpGapThreshold.Value} 个重生点可传送到最新重生点　限制：{limit}", t.Label);
            GUILayout.Label($"  {Gold("强制")}　{(cfg.ForceTeleportEnabled.Value ? $"开启（落后超过 {cfg.ForceTeleportGapThreshold.Value} 个重生点，倒计时 {cfg.ForceTeleportCountdownSeconds.Value:0.#}s）" : "关闭（默认）")}", t.Label);
            GUILayout.Label($"  {Gold("平衡")}　{cfg.BuildBalanceOptions().Describe(cfg.MaxPlayers.Value)}", t.Label);

            GUILayout.Space(4f);
            GUILayout.Label($"记号归属（房主会话生效）：{(CoopRuntime.AuthoritativeMarkRules ? Success("已启用") : Muted("未启用"))}　已登记目标 {CoopRuntime.Marks.GetAllOwners().Count} 个记号", t.Small);
            GUILayout.Label(Muted($"字体：{t.FontStatus}"), t.Small);
            GUILayout.Label(Muted("世界同步（双人角色/敌人、死亡与追赶传送的实际执行）尚未接入；本构建可验证门禁、记号/引爆资格补丁、联机平衡规则与 P2P 隧道。"), t.Small);

            GUI.DragWindow(new Rect(0f, 0f, 2000f, 26f));
        }

        // ------------------------------------------------------------------ F8 联机大厅

        private void DrawLobby(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var lobby = OnlineRuntime.Lobby;
            var gate = plugin.Gate;
            DrawTitle("INARI ONLINE · 联机大厅", "F8 关闭");

            if (gate == null || !gate.OnlineAllowed)
            {
                GUILayout.Label(Danger("版本门禁未通过：联机入口已禁用（单机仍可正常游玩）。"), t.Label);
                GUILayout.Label(gate != null ? gate.Message : "版本探测失败", t.Label);
                GUI.DragWindow(new Rect(0f, 0f, 2000f, 26f));
                return;
            }

            if (!OnlineRuntime.Attached)
            {
                GUILayout.Label("Steam 尚未就绪或正在附着…（请确认通过 Steam 启动并已登录）", t.Label);
                GUILayout.Label(Muted($"状态：{OnlineRuntime.Status}"), t.Small);
                GUI.DragWindow(new Rect(0f, 0f, 2000f, 26f));
                return;
            }

            GUILayout.BeginVertical(t.Box);
            GUILayout.Label($"{Gold(SteamGateway.LocalPersonaName)} · SteamID {SteamGateway.LocalSteamId} · AppID {SteamGateway.AppId}", t.Small);
            string overlay = SteamGateway.IsOverlayEnabled ? Success("可用") : Danger("不可用");
            GUILayout.Label($"覆盖层 {overlay}　中继网络 {(OnlineRuntime.RelayReady ? Success("就绪") : Muted("协商中"))}　构建 {Teal(plugin.Fingerprint?.ShortTag ?? "?")}　模组 v{PluginInfo.Version}", t.Small);
            GUILayout.EndVertical();
            GUILayout.Space(4f);

            var role = OnlineRuntime.Role;
            if (role == LobbyRole.None)
            {
                GUILayout.BeginHorizontal();
                GUI.enabled = !OnlineRuntime.Busy;
                if (GUILayout.Button("创建大厅（2 人合作 · 房主）", t.Button, GUILayout.Height(30f))) OnlineRuntime.HostFromUi();
                if (GUILayout.Button("搜索大厅", t.Button, GUILayout.Height(30f), GUILayout.Width(120f))) OnlineRuntime.SearchFromUi();
                GUI.enabled = true;
                GUILayout.EndHorizontal();
                GUILayout.Label(Muted("大厅为 Steam 好友可见（FriendsOnly）。创建后点“邀请好友”，好友接受邀请即会自动尝试加入。"), t.Small);

                GUILayout.Space(4f);
                GUILayout.Label($"可加入的大厅（{OnlineRuntime.SearchResults.Count}）", t.SubTitle);
                int shown = 0;
                foreach (var s in OnlineRuntime.SearchResults)
                {
                    if (++shown > 8) break;
                    GUILayout.BeginHorizontal(t.Box);
                    string stateText = s.State == "playing" ? "游戏中" : "大厅";
                    string compat = s.Compatible ? Success("兼容") : Danger(s.Incompatibility);
                    GUILayout.Label($"{s.HostName} · {s.Members}/{s.MaxPlayers} 人 · {stateText} · {compat}", t.Label);
                    GUILayout.FlexibleSpace();
                    GUI.enabled = s.Compatible && !OnlineRuntime.Busy;
                    if (GUILayout.Button("加入", t.ButtonSmall, GUILayout.Width(64f), GUILayout.Height(26f))) OnlineRuntime.JoinFromUi(s.LobbyId);
                    GUI.enabled = true;
                    GUILayout.EndHorizontal();
                }
            }
            else if (role == LobbyRole.Host && lobby != null)
            {
                ulong lobbyId = lobby.CurrentLobbyId;
                GUILayout.Label($"房主大厅　{Gold(lobbyId.ToString(CultureInfo.InvariantCulture))}", t.SubTitle);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("复制大厅 ID", t.Button)) GUIUtility.systemCopyBuffer = lobbyId.ToString(CultureInfo.InvariantCulture);
                if (GUILayout.Button("邀请好友", t.Button)) OnlineRuntime.InviteFromUi();
                if (GUILayout.Button("关闭大厅", t.Button)) OnlineRuntime.LeaveFromUi("已关闭大厅");
                GUILayout.EndHorizontal();
                GUILayout.Label(Muted($"nonce {lobby.SessionNonce:x16} · 隧道监听 {(OnlineRuntime.HostListening ? "开" : "关")} · 已接入客人 {OnlineRuntime.HostPeerCount}"), t.Small);
                DrawMembers(lobby);
            }
            else if (role == LobbyRole.Guest && lobby != null)
            {
                GUILayout.Label($"已加入大厅　{Gold(lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture))}　房主 {lobby.HostSteamId}", t.SubTitle);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("标记准备", t.Button)) OnlineRuntime.SetReadyFromUi(true);
                if (GUILayout.Button("离开大厅", t.Button)) OnlineRuntime.LeaveFromUi();
                if (GUILayout.Button("邀请好友", t.Button)) lobby.OpenInviteDialog();
                GUILayout.EndHorizontal();
                GUILayout.Label(Muted($"nonce {lobby.SessionNonce:x16} · 隧道 {(OnlineRuntime.TunnelReady ? Success("已建立") : Muted("连接中…"))}"), t.Small);
                DrawMembers(lobby);
            }

            GUILayout.Space(4f);
            GUILayout.BeginVertical(t.Box);
            GUILayout.Label(OnlineRuntime.Busy ? Teal("处理中…") : Gold("状态"), t.Small);
            GUILayout.Label(OnlineRuntime.Status, t.Label);
            if (!string.IsNullOrEmpty(OnlineRuntime.TunnelInfo)) GUILayout.Label(OnlineRuntime.TunnelInfo, t.Small);
            GUILayout.EndVertical();
            GUILayout.Label(Muted("当前构建已接通“大厅 + P2P 隧道（回环泵 + LiteNetLib）”；双人角色/敌人同步在下一阶段接入。像素字体 Zpix（个人/教育免费，商业使用需授权）。"), t.Small);

            GUI.DragWindow(new Rect(0f, 0f, 2000f, 26f));
        }

        private void DrawMembers(SteamLobbyService lobby)
        {
            var t = _theme;
            var members = lobby.GetMembers();
            GUILayout.Space(2f);
            GUILayout.Label($"成员  {members.Count}/{lobby.MaxPlayers}", t.SubTitle);
            foreach (var m in members)
            {
                string tags = (m.IsHost ? Gold("房主") : Teal("客人")) +
                              (string.IsNullOrEmpty(m.Slot) ? string.Empty : $" · 槽位 {m.Slot}") +
                              (string.IsNullOrEmpty(m.Ready) ? string.Empty : $" · 准备 {(m.Ready == "1" ? Success("是") : Muted("否"))}") +
                              (string.IsNullOrEmpty(m.Version) ? string.Empty : $" · v{m.Version}");
                GUILayout.BeginVertical(t.Box);
                GUILayout.Label($"{m.Name}  {Muted(m.SteamId.ToString(CultureInfo.InvariantCulture))}", t.Label);
                GUILayout.Label($"  {tags}", t.Small);
                GUILayout.EndVertical();
            }
        }
    }
}
