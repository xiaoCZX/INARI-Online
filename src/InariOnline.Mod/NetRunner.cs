using System;
using System.Globalization;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Rules;
using InariOnline.Game;
using InariOnline.Game.Coop;
using InariOnline.Core.Protocol;
using InariOnline.Steam;
using UnityEngine;
using UnityEngine.InputSystem;

namespace InariOnline.Mod
{
    /// <summary>
    /// 常驻驱动组件：每帧统一轮询 Steam 回调、大厅状态、回环泵与 LiteNetLib（全部主线程），
    /// 并使用 Zpix 位图字体 + 像素 9-slice 边框手绘 F9 诊断面板与 F8 联机大厅面板。
    /// </summary>
    public sealed class NetRunner : MonoBehaviour
    {
        private bool _showOverlay;
        private bool _showLobbyPanel;
        private bool _autoHostTried;
        private bool _autoCloneTried;
        private bool _cloneExperimentActive;
        private Rect _diagRect = new Rect(24f, 24f, 600f, 660f);
        private Rect _lobbyRect = new Rect(650f, 24f, 600f, 720f);
        private float _diagContentHeight, _lobbyContentHeight;
        private PixelTheme _theme;

        private void Start()
        {
            _showOverlay = InariOnlinePlugin.Cfg.ShowOverlay.Value;
            _showLobbyPanel = InariOnlinePlugin.Cfg.ShowLobbyPanel.Value;
            _theme = PixelTheme.Create();
            InariOnlinePlugin.Log.LogInfo("[UI] " + _theme.Text.Status);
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
            if (_showOverlay)
            {
                _diagRect = GUI.Window(0x494E4152, _diagRect, DrawDiagnostics, GUIContent.none, _theme.Window);
                _diagRect.height = Mathf.Clamp(_diagContentHeight + 34f, 160f, Mathf.Max(200f, Screen.height - _diagRect.y - 8f));
            }
            if (_showLobbyPanel)
            {
                _lobbyRect = GUI.Window(0x494E4153, _lobbyRect, DrawLobby, GUIContent.none, _theme.Window);
                _lobbyRect.height = Mathf.Clamp(_lobbyContentHeight + 34f, 160f, Mathf.Max(200f, Screen.height - _lobbyRect.y - 8f));
            }
        }

        // ------------------------------------------------------------------ 绘制辅助

        private static string Hex(Color c) => ColorUtility.ToHtmlStringRGB(c);
        private static string Gold(string s) => $"<color=#{Hex(PixelTheme.ColGold)}>{s}</color>";
        private static string Teal(string s) => $"<color=#{Hex(PixelTheme.ColTeal)}>{s}</color>";
        private static string Muted(string s) => $"<color=#{Hex(PixelTheme.ColMuted)}>{s}</color>";
        private static string Danger(string s) => $"<color=#{Hex(PixelTheme.ColDanger)}>{s}</color>";
        private static string Success(string s) => $"<color=#{Hex(PixelTheme.ColSuccess)}>{s}</color>";
        private static string Dim(string s) => $"<color=#{Hex(PixelTheme.ColDim)}>{s}</color>";

        private float Label(float x, ref float y, float width, string text, int scale = 1, Color? color = null, float gap = 2f)
        {
            float h = _theme.Text.DrawWrapped(x, y, text, scale, width, color ?? PixelTheme.ColText);
            y += h + gap;
            return h;
        }

        private float Box(float x, ref float y, float width, params string[] lines)
        {
            float inner = width - 16f;
            float textH = 0f;
            foreach (var l in lines) textH += _theme.Text.MeasureHeight(l, 1, inner) + 2f;
            float boxH = textH + 12f;
            GUI.Box(new Rect(x, y, width, boxH), GUIContent.none, _theme.Box);
            float cy = y + 6f;
            foreach (var l in lines)
            {
                float lh = _theme.Text.DrawWrapped(x + 8f, cy, l, 1, inner, PixelTheme.ColText);
                cy += lh + 2f;
            }
            y += boxH + 4f;
            return boxH;
        }

        private bool Button(Rect r, string text, bool enabled = true, int scale = 1, bool danger = false)
        {
            bool hover = enabled && r.Contains(Event.current.mousePosition);
            var style = !enabled ? _theme.ButtonDisabled : (hover ? _theme.ButtonHover : _theme.Button);
            bool clicked = GUI.Button(r, GUIContent.none, style) && enabled;
            Color col = !enabled ? PixelTheme.ColDim : (danger ? PixelTheme.ColDanger : PixelTheme.ColText);
            float w = _theme.Text.MeasureWidth(text, scale);
            if (w > r.width - 10f) w = r.width - 10f;
            float tx = r.x + (r.width - w) * 0.5f;
            float ty = r.y + (r.height - _theme.Text.LineHeight(scale)) * 0.5f + 2f * scale;
            _theme.Text.DrawSingle(tx, ty, text, scale, col, r.width - 10f);
            return clicked;
        }

        private void DrawTitle(ref float y, float width, string title, string hint)
        {
            _theme.Text.DrawSingle(0f, y, title, 2, PixelTheme.ColGold, width - 90f);
            float hw = _theme.Text.MeasureWidth(hint, 1);
            _theme.Text.DrawSingle(width - hw, y + 8f, hint, 1, PixelTheme.ColMuted, 90f);
            y += _theme.Text.LineHeight(2) + 2f;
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
            // 简单脚本输入：正弦左右走，周期跳跃/攻击/冲刺；验证 E1（克隆角色同场）与 E2（输入注入）
            float t = Time.unscaledTime;
            short mx = (short)(Mathf.Sin(t * 1.3f) >= 0f ? 32767 : -32767);
            ushort buttons = 0;
            if ((t % 1.8f) < 0.28f) buttons |= InputButtons.Jump;
            if ((t % 2.1f) < 0.06f) buttons |= InputButtons.Attack;
            if ((t % 3.7f) < 0.06f) buttons |= InputButtons.Dash;
            var sample = new InputSample { Seq = 0, MoveX = mx, MoveY = 0, Buttons = buttons };
            PlayerCloneService.ApplyInput(1, in sample);
        }

        // ------------------------------------------------------------------ F8 联机大厅

        private void DrawLobby(int id)
        {
            if (Event.current.type == EventType.Repaint && GUIUtility.hotControl != 0) { }
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var lobby = OnlineRuntime.Lobby;
            var gate = plugin.Gate;
            float W = 552f;
            float y = 0f;
            GUI.BeginGroup(new Rect(18f, 13f, 560f, Mathf.Max(120f, _lobbyRect.height - 18f)));

            DrawTitle(ref y, W, "INARI ONLINE", "F8 关闭");
            Label(0f, ref y, W, Teal("2 人合作 · 主机权威 · Steam P2P"), 1, null, 6f);

            if (gate == null || !gate.OnlineAllowed)
            {
                Label(0f, ref y, W, Danger("版本门禁未通过：联机入口已禁用（单机仍可正常游玩）。"), 1, null, 4f);
                Box(0f, ref y, W, gate != null ? gate.Message : "版本探测失败");
                FinishLobby(ref y);
                return;
            }

            if (!OnlineRuntime.Attached)
            {
                Box(0f, ref y, W, "Steam 尚未就绪或正在附着……", Muted("请确认通过 Steam 启动并已登录。"));
                Label(0f, ref y, W, Muted("状态：" + OnlineRuntime.Status));
                FinishLobby(ref y);
                return;
            }

            string overlay = SteamGateway.IsOverlayEnabled ? Success("可用") : Danger("不可用");
            Box(0f, ref y, W,
                $"{Gold(SteamGateway.LocalPersonaName)}  {Muted("SteamID " + SteamGateway.LocalSteamId)}",
                $"AppID {SteamGateway.AppId} · 覆盖层 {overlay} · 中继 {(OnlineRuntime.RelayReady ? Success("就绪") : Muted("协商中"))}",
                $"构建指纹 {Teal(plugin.Fingerprint?.ShortTag ?? "?")} · 模组 v{PluginInfo.Version} · 协议 {PluginInfo.ProtocolVersion}");

            var role = OnlineRuntime.Role;
            float by = y;
            if (role == LobbyRole.None)
            {
                float w1 = 300f, w2 = W - w1 - 8f;
                if (Button(new Rect(0f, by, w1, 32f), "创建大厅（2 人合作 · 房主）", !OnlineRuntime.Busy)) OnlineRuntime.HostFromUi();
                if (Button(new Rect(w1 + 8f, by, w2, 32f), "搜索大厅", !OnlineRuntime.Busy)) OnlineRuntime.SearchFromUi();
                y += 38f;
                Label(0f, ref y, W, Muted("大厅为 Steam 好友可见（FriendsOnly）。创建后点“邀请好友”，好友接受邀请会自动尝试加入。"), 1, null, 6f);

                Label(0f, ref y, W, $"{Gold("可加入的大厅")}  <color=#{Hex(PixelTheme.ColMuted)}>（{OnlineRuntime.SearchResults.Count}）</color>", 1, null, 4f);
                int shown = 0;
                foreach (var s in OnlineRuntime.SearchResults)
                {
                    if (++shown > 8) break;
                    GUI.Box(new Rect(0f, y, W, 40f), GUIContent.none, t.Box);
                    string stateText = s.State == "playing" ? "游戏中" : "大厅";
                    string compat = s.Compatible ? Success("兼容") : Danger(s.Incompatibility);
                    t.Text.DrawSingle(8f, y + 12f, $"{s.HostName} · {s.Members}/{s.MaxPlayers} · {stateText} · {compat}", 1, PixelTheme.ColText, W - 92f);
                    if (Button(new Rect(W - 76f, y + 6f, 68f, 28f), "加入", s.Compatible && !OnlineRuntime.Busy)) OnlineRuntime.JoinFromUi(s.LobbyId);
                    y += 44f;
                }
                if (OnlineRuntime.SearchResults.Count == 0)
                {
                    Box(0f, ref y, W, Dim("尚未搜索到大厅：让对方先创建，再点“搜索大厅”；或让对方用“邀请好友”。"));
                }
            }
            else if (role == LobbyRole.Host && lobby != null)
            {
                ulong lobbyId = lobby.CurrentLobbyId;
                Label(0f, ref y, W, $"房主大厅  {Gold(lobbyId.ToString(CultureInfo.InvariantCulture))}", 1, null, 6f);
                float bw = (W - 12f) / 3f;
                if (Button(new Rect(0f, by, bw, 32f), "复制大厅 ID")) GUIUtility.systemCopyBuffer = lobbyId.ToString(CultureInfo.InvariantCulture);
                if (Button(new Rect(bw + 6f, by, bw, 32f), "邀请好友")) OnlineRuntime.InviteFromUi();
                if (Button(new Rect((bw + 6f) * 2f, by, bw, 32f), "关闭大厅", true, 1, true)) OnlineRuntime.LeaveFromUi("已关闭大厅");
                y += 38f;
                Box(0f, ref y, W,
                    $"nonce {Muted(lobby.SessionNonce.ToString("x16", CultureInfo.InvariantCulture))} · 隧道监听 {(OnlineRuntime.HostListening ? Success("开") : Danger("关"))} · 已接入客人 {OnlineRuntime.HostPeerCount}",
                    $"隧道：{(OnlineRuntime.TunnelReady ? Success("已建立") : Muted("等待好友加入…"))}");
                DrawMembers(lobby, ref y, W);
            }
            else if (role == LobbyRole.Guest && lobby != null)
            {
                Label(0f, ref y, W, $"已加入大厅  {Gold(lobby.CurrentLobbyId.ToString(CultureInfo.InvariantCulture))}", 1, null, 6f);
                float bw = (W - 12f) / 3f;
                if (Button(new Rect(0f, by, bw, 32f), "标记准备")) OnlineRuntime.SetReadyFromUi(true);
                if (Button(new Rect(bw + 6f, by, bw, 32f), "邀请好友")) lobby.OpenInviteDialog();
                if (Button(new Rect((bw + 6f) * 2f, by, bw, 32f), "离开大厅", true, 1, true)) OnlineRuntime.LeaveFromUi();
                y += 38f;
                Box(0f, ref y, W,
                    $"房主 SteamID {lobby.HostSteamId} · nonce {lobby.SessionNonce.ToString("x16", CultureInfo.InvariantCulture)}",
                    $"隧道：{(OnlineRuntime.TunnelReady ? Success("已建立") : Muted("连接中…"))}");
                DrawMembers(lobby, ref y, W);
            }

            Box(0f, ref y, W, OnlineRuntime.Busy ? Teal("处理中……") : Gold("状态"), OnlineRuntime.Status,
                string.IsNullOrEmpty(OnlineRuntime.TunnelInfo) ? Dim(" ") : OnlineRuntime.TunnelInfo);
            Label(0f, ref y, W, Dim("当前已接通“大厅 + P2P 隧道（回环泵 + LiteNetLib）”；双人角色/敌人同步将在下一阶段接入。"), 1, null, 2f);
            FinishLobby(ref y);
        }

        private void FinishLobby(ref float y)
        {
            GUI.EndGroup();
            _lobbyContentHeight = y + 4f;
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 28f));
        }

        private void DrawMembers(SteamLobbyService lobby, ref float y, float W)
        {
            var t = _theme;
            var members = lobby.GetMembers();
            Label(0f, ref y, W, $"{Gold("成员")}  <color=#{Hex(PixelTheme.ColMuted)}>{members.Count}/{lobby.MaxPlayers}</color>", 1, null, 4f);
            foreach (var m in members)
            {
                string tags = (m.IsHost ? Gold("房主") : Teal("客人")) +
                              (string.IsNullOrEmpty(m.Slot) ? string.Empty : $" · 槽位 {m.Slot}") +
                              (string.IsNullOrEmpty(m.Ready) ? string.Empty : $" · 准备 {(m.Ready == "1" ? Success("是") : Muted("否"))}") +
                              (string.IsNullOrEmpty(m.Version) ? string.Empty : $" · v{m.Version}");
                GUI.Box(new Rect(0f, y, W, 46f), GUIContent.none, t.Box);
                t.Text.DrawSingle(8f, y + 6f, $"{m.Name}  <color=#{Hex(PixelTheme.ColMuted)}>{m.SteamId}</color>", 1, PixelTheme.ColText, W - 16f);
                t.Text.DrawSingle(8f, y + 24f, tags, 1, PixelTheme.ColText, W - 16f);
                y += 50f;
            }
        }

        // ------------------------------------------------------------------ F9 诊断

        private void DrawDiagnostics(int id)
        {
            var t = _theme;
            var plugin = InariOnlinePlugin.State;
            var cfg = InariOnlinePlugin.Cfg;
            float W = 552f;
            float y = 0f;
            GUI.BeginGroup(new Rect(18f, 13f, 560f, Mathf.Max(120f, _diagRect.height - 18f)));

            DrawTitle(ref y, W, "INARI ONLINE", "F9 关闭");
            Label(0f, ref y, W, $"v{PluginInfo.Version} · 协议 {PluginInfo.ProtocolVersion} · 角色 {Gold(CoopRuntime.Role.ToString())}", 1, null, 6f);

            var gate = plugin.Gate;
            if (gate != null)
            {
                Label(0f, ref y, W, (gate.OnlineAllowed ? Success("版本门禁：" + gate.Status) : Danger("版本门禁：" + gate.Status)), 1, null, 2f);
                Label(0f, ref y, W, gate.Message, 1, null, 6f);
            }
            if (plugin.Fingerprint != null)
            {
                var fp = plugin.Fingerprint;
                Label(0f, ref y, W, $"{Muted("Build GUID")}  {fp.BuildGuid}", 1, null, 2f);
                Label(0f, ref y, W, $"{Muted("构建指纹")}  {fp.ShortTag}…（完整值见日志）", 1, null, 4f);
            }
            Label(0f, ref y, W, $"联机入口 {(plugin.OnlineEntryAvailable ? Success("可用") : Danger("禁用"))}　单机模式 {(cfg.Enabled.Value ? Success("开启") : Danger("关闭"))}", 1, null, 6f);

            Box(0f, ref y, W,
                $"{Teal("STEAM")}  {(OnlineRuntime.Attached ? Success("已连接") : Muted("连接中…"))}　中继 {(OnlineRuntime.RelayReady ? Success("就绪") : Muted("协商中"))}　隧道 {(OnlineRuntime.TunnelReady ? Success("已建立") : Muted("未建立"))}",
                $"状态：{OnlineRuntime.Status}",
                string.IsNullOrEmpty(OnlineRuntime.TunnelInfo) ? Dim(" ") : OnlineRuntime.TunnelInfo);

            Label(0f, ref y, W, $"{Gold("补丁健康检查")}  {plugin.Patches.AppliedCount}/{plugin.Patches.Entries.Count}", 1, null, 4f);
            foreach (var p in plugin.Patches.Entries)
            {
                Label(4f, ref y, W - 4f, p.Applied ? $"  {Success("◆")} {p.Name}" : $"  {Danger("◇")} {p.Name}  [{p.Error}]", 1, null, 1f);
            }
            y += 4f;

            Label(0f, ref y, W, $"{Gold("合作规则")}（房主生效）", 1, null, 4f);
            string penalty = cfg.DeathPenaltyEnabled.Value
                ? $"（{cfg.DeathPenaltyBaseSeconds.Value:0.#}s 起，每次 +{cfg.DeathPenaltyIncrementSeconds.Value:0.#}s，上限 {cfg.DeathPenaltyMaxSeconds.Value:0.#}s）"
                : "（关闭：立即复活）";
            Box(0f, ref y, W,
                $"{Gold("死亡")}　模式 {(int)cfg.DeathMode.Value} · {cfg.DeathMode.Value}　死亡惩罚 {cfg.DeathPenaltyEnabled.Value}{penalty}",
                $"{Gold("追赶")}　{(cfg.CatchUpEnabled.Value ? "开启" : "关闭")}　相差 ≥ {cfg.CatchUpGapThreshold.Value} 个重生点可传送到最新重生点　限制：{DescribeLimit(cfg)}",
                $"{Gold("强制")}　{(cfg.ForceTeleportEnabled.Value ? $"开启（落后超过 {cfg.ForceTeleportGapThreshold.Value} 个重生点，倒计时 {cfg.ForceTeleportCountdownSeconds.Value:0.#}s）" : "关闭（默认）")}",
                $"{Gold("平衡")}　{cfg.BuildBalanceOptions().Describe(cfg.MaxPlayers.Value)}");

            Label(0f, ref y, W, $"记号归属（房主会话生效）：{(CoopRuntime.AuthoritativeMarkRules ? Success("已启用") : Muted("未启用"))}　已登记记号 {CoopRuntime.Marks.GetAllOwners().Count} 个", 1, null, 2f);
            Label(0f, ref y, W, Muted($"字体：{t.Text.Status}"), 1, null, 2f);
            Label(0f, ref y, W, Dim("世界同步（双人角色/敌人、死亡与追赶传送的实际执行）尚未接入。"), 1, null, 2f);

            GUI.EndGroup();
            _diagContentHeight = y + 4f;
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 28f));
        }

        private static string DescribeLimit(OnlineConfig cfg)
        {
            if (cfg.CatchUpLimit.Value == CatchUpLimitMode.PerHour) return $"{cfg.CatchUpPerHourLimit.Value} 次/小时/人";
            if (cfg.CatchUpLimit.Value == CatchUpLimitMode.PerSave) return $"{cfg.CatchUpPerSaveLimit.Value} 次/存档/人";
            return "不限次数";
        }
    }
}
