using System;
using System.Collections.Generic;
using System.Threading;
using BepInEx.Configuration;
using InariOnline.Core.Input;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;

namespace InariOnline.Mod
{
    /// <summary>BepInEx 配置（inari.online.cfg）。规则默认值：模式 2 + 死亡惩罚；追赶传送开启、每小时 3 次、不强制传送。</summary>
    public sealed class OnlineConfig
    {
        private readonly ConfigFile _file;
        public ConfigEntry<bool> Enabled { get; }
        public ConfigEntry<int> MaxPlayers { get; }

        public ConfigEntry<string> Language { get; }
        public ConfigEntry<int> PanelFontScale { get; }
        public ConfigEntry<int> ChatFontScale { get; }
        public ConfigEntry<bool> SyncStoryWithHost { get; }
        public ConfigEntry<bool> CoopCutsceneAllPlayers { get; }

        public ConfigEntry<bool> BalanceEnabled { get; }
        public ConfigEntry<CoopBalanceMode> BalanceMode { get; }
        public ConfigEntry<CoopBonusUnit> BalanceHealthUnit { get; }
        public ConfigEntry<CoopBonusUnit> BalancePoiseUnit { get; }
        public ConfigEntry<float> BalanceFixedHealth { get; }
        public ConfigEntry<float> BalanceFixedPoise { get; }
        public ConfigEntry<float> BalanceHealthPerExtraPlayer { get; }
        public ConfigEntry<float> BalancePoisePerExtraPlayer { get; }
        public ConfigEntry<bool> AllowUnverifiedGameBuild { get; }
        public ConfigEntry<bool> ShowOverlay { get; }
        public ConfigEntry<bool> ShowLobbyPanel { get; }
        public ConfigEntry<bool> ForceRelay { get; }
        public ConfigEntry<bool> AutoHostLobby { get; }
        public ConfigEntry<bool> EnableCloneExperiment { get; }
        public ConfigEntry<bool> AutoExperimentClone { get; }

        public ConfigEntry<DeathMode> DeathMode { get; }
        public ConfigEntry<bool> DeathPenaltyEnabled { get; }
        public ConfigEntry<float> DeathPenaltyBaseSeconds { get; }
        public ConfigEntry<float> DeathPenaltyIncrementSeconds { get; }
        public ConfigEntry<float> DeathPenaltyMaxSeconds { get; }

        public ConfigEntry<bool> CatchUpEnabled { get; }
        public ConfigEntry<int> CatchUpGapThreshold { get; }
        public ConfigEntry<CatchUpLimitMode> CatchUpLimit { get; }
        public ConfigEntry<int> CatchUpPerHourLimit { get; }
        public ConfigEntry<int> CatchUpPerSaveLimit { get; }
        public ConfigEntry<bool> ForceTeleportEnabled { get; }
        public ConfigEntry<int> ForceTeleportGapThreshold { get; }
        public ConfigEntry<float> ForceTeleportCountdownSeconds { get; }

        public ConfigEntry<bool> VoiceEnabled { get; }
        public ConfigEntry<float> VoiceVolume { get; }
        public ConfigEntry<string> VoicePushToTalkKey { get; }
        public ConfigEntry<int> VoiceJitterMs { get; }
        public ConfigEntry<string> VoiceSelfMuteKey { get; }

        private static readonly GamepadBindings DefaultGamepadBindings = new GamepadBindings();
        private readonly Dictionary<GamepadAction, ConfigEntry<string>> _gamepadBindings = new Dictionary<GamepadAction, ConfigEntry<string>>();
        private int _gamepadRevision;
        public ConfigEntry<bool> GamepadEnabled { get; }
        internal int GamepadRevision => Volatile.Read(ref _gamepadRevision);

        public OnlineConfig(ConfigFile cfg)
        {
            _file = cfg;
            Enabled = cfg.Bind("General", "Enabled", true, "模组总开关；关闭后等同原版单机。");
            MaxPlayers = cfg.Bind(new ConfigDefinition("Network", "MaxPlayers"), ProtocolConstants.MaxPlayers,
                new ConfigDescription("房间支持 2–4 人（含房主），默认 4 人，房主可调低新房间的人数上限。",
                    new AcceptableValueRange<int>(ProtocolConstants.MinPlayers, ProtocolConstants.MaxPlayers)));
            Language = cfg.Bind("Ui", "Language", LanguageChoice.Auto, "界面语言：Auto 跟随游戏，也可填入 lang 目录中的 locale（例如 ko-KR）。");
            PanelFontScale = cfg.Bind(new ConfigDefinition("Ui", "PanelFontScale"), 2, new ConfigDescription("联机面板（房间/设置/诊断）字号倍率：1=小(12px) 2=标准(24px) 3=大(36px)。", new AcceptableValueRange<int>(1, 3)));
            ChatFontScale = cfg.Bind(new ConfigDefinition("Ui", "ChatFontScale"), 2, new ConfigDescription("留言板字号倍率：1=小(12px) 2=标准(24px) 3=大(36px)。", new AcceptableValueRange<int>(1, 3)));
            SyncStoryWithHost = cfg.Bind("Story", "SyncStoryWithHost", false,
                "默认关闭；开启后在客人加入房间时同步房主剧情和能力，并传送到房主位置；关闭时客人复制自己最新的本地存档到临时档 #99，保留自身进度。没有兼容存档时使用全新临时档。");
            CoopCutsceneAllPlayers = cfg.Bind("Story", "CoopCutsceneAllPlayers", false, "全员共同剧情（只取房主设置，默认关闭）：开启后任意一名玩家触发新剧情时，所有玩家同时播放同一段剧情（除非各自手动跳过）。");
            BalanceEnabled = cfg.Bind("Rules.CoopBalance", "Enabled", false, "联机平衡（可选，默认关闭）：开启后对怪物血量与韧性条应用下面的增幅。");
            BalanceMode = cfg.Bind("Rules.CoopBalance", "Mode", CoopBalanceMode.PerAdditionalPlayer, "增幅方式：Fixed（固定值，与人数无关）/ PerAdditionalPlayer（每多加入 1 名客人增加一份）。");
            BalanceHealthUnit = cfg.Bind("Rules.CoopBalance", "HealthUnit", CoopBonusUnit.Percent, "怪物血量增幅单位：Percent（百分比）/ Flat（固定数值）。");
            BalancePoiseUnit = cfg.Bind("Rules.CoopBalance", "PoiseUnit", CoopBonusUnit.Percent, "怪物韧性条增幅单位：Percent（百分比）/ Flat（固定数值）。");
            BalanceFixedHealth = cfg.Bind("Rules.CoopBalance", "FixedHealthBonus", 0f, "Fixed 模式：怪物血量固定增幅。");
            BalanceFixedPoise = cfg.Bind("Rules.CoopBalance", "FixedPoiseBonus", 0f, "Fixed 模式：怪物韧性条固定增幅。");
            BalanceHealthPerExtraPlayer = cfg.Bind("Rules.CoopBalance", "HealthBonusPerAdditionalPlayer", 50f, "PerAdditionalPlayer 模式：每多 1 名玩家的怪物血量增幅（默认 50%）。");
            BalancePoisePerExtraPlayer = cfg.Bind("Rules.CoopBalance", "PoiseBonusPerAdditionalPlayer", 25f, "PerAdditionalPlayer 模式：每多 1 名玩家的怪物韧性条增幅（默认 25%）。");
            AllowUnverifiedGameBuild = cfg.Bind("Debug", "AllowUnverifiedGameBuild", false, "仅开发用：允许未登记在支持列表中的游戏构建进入联机（仍只能与完全相同指纹的玩家互联）。");
            ShowOverlay = cfg.Bind("Diagnostics", "ShowOverlay", false, "启动时显示联机诊断覆盖层（F9 切换）。");
            ShowLobbyPanel = cfg.Bind("Diagnostics", "ShowLobbyPanel", false, "（已停用）界面默认隐藏，F8 或左上角按钮打开。");
            ForceRelay = cfg.Bind("Debug", "ForceRelay", false, "仅测试用：关闭 ICE 直连，强制走 Steam Datagram Relay 中继。");
            AutoHostLobby = cfg.Bind("Debug", "AutoHostLobby", false, "仅测试用：Steam 就绪后按配置人数自动创建大厅并启动隧道监听。");
            EnableCloneExperiment = cfg.Bind("Debug", "EnableCloneExperiment", true, "调试：允许在游戏场景中按 F7 生成由脚本输入驱动的客人角色克隆（验证 E1/E2），F6 清除。仅在进入游戏关卡后有效。");
            AutoExperimentClone = cfg.Bind("Debug", "AutoExperimentClone", false, "仅测试用：检测到房主玩家实体后自动生成实验克隆并驱动脚本输入。");

            DeathMode = cfg.Bind("Rules", "DeathMode", CoopRuleDefaults.DefaultDeathMode, "死亡后模式：RespawnAtLastRespawnPoint（模式2，默认：上一重生点复活）/ SpectateUntilNextRespawnPoint（模式1：观战到新重生点激活）。");
            DeathPenaltyEnabled = cfg.Bind("Rules.DeathPenalty", "Enabled", true, "模式2 是否启用死亡惩罚等待（默认开启：死亡后等待一段时间才能复活）。");
            DeathPenaltyBaseSeconds = cfg.Bind("Rules.DeathPenalty", "BaseDelaySeconds", 3f, "第一次死亡的等待时间（秒）。");
            DeathPenaltyIncrementSeconds = cfg.Bind("Rules.DeathPenalty", "IncrementPerDeathSeconds", 2f, "同一重生点周期内每多死一次增加的等待时间（秒）。");
            DeathPenaltyMaxSeconds = cfg.Bind("Rules.DeathPenalty", "MaxDelaySeconds", 30f, "等待时间上限（秒）。");

            CatchUpEnabled = cfg.Bind("Rules.CatchUp", "Enabled", true, "追赶传送：落后玩家与最新重生点相差达到阈值时，可自愿传送到最新重生点（默认开启）。");
            CatchUpGapThreshold = cfg.Bind("Rules.CatchUp", "GapThreshold", 2, "相差多少个重生点起可主动传送（默认 2，即相差两个及以上）。");
            CatchUpLimit = cfg.Bind("Rules.CatchUp", "LimitMode", CatchUpLimitMode.PerHour, "追赶传送次数限制：None / PerHour（每人每小时）/ PerSave（每人每存档/每轮流程）。");
            CatchUpPerHourLimit = cfg.Bind("Rules.CatchUp", "PerHourLimit", 3, "PerHour 模式下每人每 1 小时滚动窗口内的使用次数上限（默认 3）。");
            CatchUpPerSaveLimit = cfg.Bind("Rules.CatchUp", "PerSaveLimit", 3, "PerSave 模式下每人每存档/每轮流程的使用次数上限。");
            ForceTeleportEnabled = cfg.Bind("Rules.CatchUp.ForceTeleport", "Enabled", false, "可选加功能2：落后超过 N 个重生点时强制传送（带倒计时提示）。默认关闭。");
            ForceTeleportGapThreshold = cfg.Bind("Rules.CatchUp.ForceTeleport", "GapThreshold", 3, "相差“超过”多少个重生点时启动强制传送倒计时（严格大于该值）。");
            ForceTeleportCountdownSeconds = cfg.Bind("Rules.CatchUp.ForceTeleport", "CountdownSeconds", 10f, "强制传送倒计时（秒）。");

            VoiceEnabled = cfg.Bind("Voice", "Enabled", false, "本机语音收发总开关（默认关闭）。开启后按键使用系统默认麦克风，并接收队友语音。关闭时停止录音并清空远端语音缓冲。房主仍为其他客人转发。");
            VoiceVolume = cfg.Bind(new ConfigDefinition("Voice", "Volume"), 1f, new ConfigDescription("远端语音播放音量（0–1）。", new AcceptableValueRange<float>(0f, 1f)));
            VoicePushToTalkKey = cfg.Bind("Voice", "PushToTalkKey", "V", "按住说话按键（Unity InputSystem Key 名称，例如 V / B / N / G）。");
            VoiceJitterMs = cfg.Bind(new ConfigDefinition("Voice", "JitterTargetMs"), 80, new ConfigDescription("语音抖动缓冲目标深度（毫秒，40–150）。", new AcceptableValueRange<int>(40, 150)));
            VoiceSelfMuteKey = cfg.Bind("Voice", "SelfMuteKey", "M", "自己静音切换按键（Unity InputSystem Key 名称，默认 M）。");

            GamepadEnabled = cfg.Bind("Input", "Enabled", true, "启用模组手柄操作。");
            GamepadEnabled.SettingChanged += OnGamepadSettingChanged;
            foreach (GamepadAction action in Enum.GetValues(typeof(GamepadAction)))
            {
                var entry = cfg.Bind("Input", action.ToString(), GamepadBinding.Format(DefaultGamepadBindings.GetBinding(action)),
                    "Gamepad binding: Button, Button+Button, Button@HoldMs, or None.");
                entry.SettingChanged += OnGamepadSettingChanged;
                _gamepadBindings.Add(action, entry);
            }
        }

        private void OnGamepadSettingChanged(object sender, EventArgs args) => Interlocked.Increment(ref _gamepadRevision);

        internal GamepadBindings ReadGamepadBindings(Action<string> warn)
        {
            GamepadBinding Read(GamepadAction action)
            {
                string value = _gamepadBindings[action].Value;
                if (GamepadBinding.TryParse(value, out var binding)) return binding;
                var fallback = DefaultGamepadBindings.GetBinding(action);
                warn($"[Input] Invalid {action} binding '{value}'. Using {GamepadBinding.Format(fallback)}.");
                return fallback;
            }

            return new GamepadBindings
            {
                PanelToggle = Read(GamepadAction.PanelToggle),
                Diagnostics = Read(GamepadAction.Diagnostics),
                Confirm = Read(GamepadAction.Confirm),
                Back = Read(GamepadAction.Back),
                TabPrev = Read(GamepadAction.TabPrev),
                TabNext = Read(GamepadAction.TabNext),
                GatherAccept = Read(GamepadAction.GatherAccept),
                JoinRequestApprove = Read(GamepadAction.JoinRequestApprove),
                JoinRequestReject = Read(GamepadAction.JoinRequestReject),
                VoicePushToTalk = Read(GamepadAction.VoicePushToTalk),
                SelfMute = Read(GamepadAction.SelfMute)
            };
        }

        public void Save() { try { _file.Save(); } catch { } }

        public CoopBalanceOptions BuildBalanceOptions() => new CoopBalanceOptions
        {
            Enabled = BalanceEnabled.Value,
            Mode = BalanceMode.Value,
            HealthUnit = BalanceHealthUnit.Value,
            PoiseUnit = BalancePoiseUnit.Value,
            FixedHealthBonus = BalanceFixedHealth.Value,
            FixedPoiseBonus = BalanceFixedPoise.Value,
            HealthBonusPerAdditionalPlayer = BalanceHealthPerExtraPlayer.Value,
            PoiseBonusPerAdditionalPlayer = BalancePoisePerExtraPlayer.Value
        };

        public DeathPenaltyOptions BuildPenaltyOptions() => new DeathPenaltyOptions
        {
            Enabled = DeathPenaltyEnabled.Value,
            BaseDelaySeconds = Math.Max(0f, DeathPenaltyBaseSeconds.Value),
            IncrementPerDeathSeconds = Math.Max(0f, DeathPenaltyIncrementSeconds.Value),
            MaxDelaySeconds = Math.Max(0f, DeathPenaltyMaxSeconds.Value)
        };

        public CatchUpTeleportOptions BuildCatchUpOptions() => new CatchUpTeleportOptions
        {
            Enabled = CatchUpEnabled.Value,
            GapThreshold = Math.Max(1, CatchUpGapThreshold.Value),
            LimitMode = CatchUpLimit.Value,
            PerHourLimit = Math.Max(0, CatchUpPerHourLimit.Value),
            PerSaveLimit = Math.Max(0, CatchUpPerSaveLimit.Value),
            ForceTeleportEnabled = ForceTeleportEnabled.Value,
            ForceGapThreshold = Math.Max(1, ForceTeleportGapThreshold.Value),
            ForceCountdownSeconds = Math.Max(0f, ForceTeleportCountdownSeconds.Value)
        };
    }
}
