using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Rules
{
    /// <summary>死亡后的两种模式（以重生点/存档点 Hub 为节点）。</summary>
    public enum DeathMode
    {
        /// <summary>模式 1：死后观战，直到新的重生点被激活（队友到达下一个重生点）才复活。</summary>
        SpectateUntilNextRespawnPoint = 1,
        /// <summary>模式 2（默认）：死后在上一（最新激活的）重生点复活；可选死亡惩罚（等待时间随死亡次数递增，激活新重生点后重置）。</summary>
        RespawnAtLastRespawnPoint = 2
    }

    public sealed class DeathPenaltyOptions
    {
        /// <summary>是否启用死亡惩罚等待（仅模式 2 有效）。</summary>
        public bool Enabled { get; set; } = true;
        /// <summary>第一次死亡的等待时间（秒）。</summary>
        public float BaseDelaySeconds { get; set; } = 3f;
        /// <summary>同一重生点周期内每多死一次增加的等待时间（秒）。</summary>
        public float IncrementPerDeathSeconds { get; set; } = 2f;
        /// <summary>等待时间上限（秒）。</summary>
        public float MaxDelaySeconds { get; set; } = 30f;

        public float ComputeDelay(int deathCountSinceRespawnPoint)
        {
            if (!Enabled) return 0f;
            if (deathCountSinceRespawnPoint <= 1) return Math.Min(BaseDelaySeconds, MaxDelaySeconds);
            var raw = BaseDelaySeconds + IncrementPerDeathSeconds * (deathCountSinceRespawnPoint - 1);
            return (float)Math.Min(raw, MaxDelaySeconds);
        }
    }

    public enum CatchUpLimitMode
    {
        /// <summary>不限制次数。</summary>
        None = 0,
        /// <summary>每人每 1 小时（滚动窗口 3600 秒）最多 N 次（默认 3 次）。</summary>
        PerHour = 1,
        /// <summary>每人每存档（一次联机会话/一轮流程）最多 N 次；调用 ResetPerSaveUses 开启新周期。</summary>
        PerSave = 2
    }

    /// <summary>追赶传送规则：落后的存活玩家与最新重生点相差 ≥ GapThreshold 个重生点时，可主动传送到最新重生点。</summary>
    public sealed class CatchUpTeleportOptions
    {
        public bool Enabled { get; set; } = true;
        /// <summary>相差多少个重生点起可主动传送（默认 2，即“相差两个及以上”）。</summary>
        public int GapThreshold { get; set; } = 2;
        public CatchUpLimitMode LimitMode { get; set; } = CatchUpLimitMode.PerHour;
        public int PerHourLimit { get; set; } = 3;
        public int PerSaveLimit { get; set; } = 3;

        /// <summary>可选加功能 2：落后超过 N 个重生点时强制传送（带倒计时提示）。默认关闭。</summary>
        public bool ForceTeleportEnabled { get; set; } = false;
        /// <summary>相差“超过”多少个重生点触发强制倒计时（严格大于，默认 3）。</summary>
        public int ForceGapThreshold { get; set; } = 3;
        /// <summary>强制传送倒计时（秒）。</summary>
        public float ForceCountdownSeconds { get; set; } = 10f;
    }

    /// <summary>项目默认规则：模式 2 + 死亡惩罚；追赶传送默认开启、每小时 3 次、不强制传送。</summary>
    public static class CoopRuleDefaults
    {
        public const int MaxPlayers = ProtocolConstants.MaxPlayers;
        public const DeathMode DefaultDeathMode = DeathMode.RespawnAtLastRespawnPoint;

        public static DeathPenaltyOptions CreatePenalty() => new DeathPenaltyOptions
        {
            Enabled = true, BaseDelaySeconds = 3f, IncrementPerDeathSeconds = 2f, MaxDelaySeconds = 30f
        };

        public static CatchUpTeleportOptions CreateCatchUp() => new CatchUpTeleportOptions
        {
            Enabled = true,
            GapThreshold = 2,
            LimitMode = CatchUpLimitMode.PerHour,
            PerHourLimit = 3,
            PerSaveLimit = 3,
            ForceTeleportEnabled = false,
            ForceGapThreshold = 3,
            ForceCountdownSeconds = 10f
        };
    }

    public sealed class PlayerLifeState
    {
        internal readonly List<float> TeleportUseTimes = new List<float>();

        public PlayerId Player { get; internal set; }
        public bool IsDead { get; internal set; }
        /// <summary>当前是否处于观战状态（死亡且尚未复活）。</summary>
        public bool IsSpectating => IsDead;
        /// <summary>自上一个重生点激活以来（或本次尝试中）的死亡次数。</summary>
        public int DeathCountSinceRespawnPoint { get; internal set; }
        /// <summary>模式 2 下允许复活的时刻（秒，调用方传入的单调时钟）；模式 1 为 +∞。</summary>
        public float RespawnReadyAtSeconds { get; internal set; } = float.PositiveInfinity;
        /// <summary>倒计时已结束、可以执行复活的标记（由 Update/Tick 置位或死亡时无惩罚立即置位）。</summary>
        public bool IsRespawnReady { get; internal set; }
        /// <summary>玩家当前所在/绑定的重生点编号（0 = 起点区域；每次新重生点激活时递增 1..N）。</summary>
        public int RespawnPointIndex { get; internal set; }
        /// <summary>追赶传送已用次数（PerSave 档位；NewSave 时清零）。</summary>
        public int TeleportUsesSinceSave { get; internal set; }
        /// <summary>强制传送倒计时结束时刻；null 表示当前没有倒计时。</summary>
        public float? ForceTeleportAtSeconds { get; internal set; }
        public bool IsForceTeleportCountingDown => ForceTeleportAtSeconds.HasValue;
    }

    public readonly struct DeathOutcome
    {
        public PlayerId Player { get; }
        public DeathMode Mode { get; }
        public float WaitSeconds { get; }
        public int DeathCount { get; }
        public DeathOutcome(PlayerId player, DeathMode mode, float waitSeconds, int deathCount)
        {
            Player = player; Mode = mode; WaitSeconds = waitSeconds; DeathCount = deathCount;
        }
    }

    public sealed class RespawnPointOutcome
    {
        public int RespawnPointIndex { get; internal set; }
        public bool IsNewRespawnPoint { get; internal set; }
        public List<PlayerId> Revived { get; } = new List<PlayerId>();
    }

    public enum CatchUpReason
    {
        Ok = 0,
        FeatureDisabled = 1,
        PlayerNotInSession = 2,
        PlayerDead = 3,
        GapTooSmall = 4,
        NoRemainingUses = 5,
        InProgress = 6
    }

    public sealed class CatchUpTeleportResult
    {
        public bool Success { get; internal set; }
        public CatchUpReason Reason { get; internal set; }
        public int FromRespawnPointIndex { get; internal set; }
        public int ToRespawnPointIndex { get; internal set; }
        public int RemainingUses { get; internal set; }
        public bool Forced { get; internal set; }
        public ulong ReservationId { get; internal set; }
    }

    public sealed class RuleTickResult
    {
        /// <summary>本 tick 倒计时结束、可以执行复活的玩家（模式 2）。</summary>
        public List<PlayerId> RespawnReady { get; } = new List<PlayerId>();
        /// <summary>本 tick 倒计时归零、被强制传送到最新重生点的玩家。</summary>
        public List<PlayerId> ForcedTeleports { get; } = new List<PlayerId>();
    }

    /// <summary>
    /// 以重生点为节点的合作规则引擎（纯逻辑，房主权威执行）：
    ///
    /// 死亡与复活：
    /// - 模式 1：死亡 → 观战，直到新重生点激活；新重生点激活时所有死亡玩家在该点复活。
    /// - 模式 2（默认）：死亡 → 等待惩罚时间后在最新激活的重生点复活；
    ///   等待时间 = Base + Increment × (该重生点周期内第几次死亡 − 1)，上限 Max；可选开关惩罚（关闭则立即复活）。
    ///   新重生点激活时：死亡玩家立即在新点复活，全员死亡计数与等待时间重置。重访旧点不重置。
    ///
    /// 追赶传送（CatchUpTeleportOptions）：
    /// - 领先者所在位置 = 最新激活的重生点 ActiveRespawnPointIndex；落后差距 gap = Active − 玩家所在重生点。
    /// - gap ≥ GapThreshold 的存活玩家可主动请求传送到最新重生点（消耗 1 次额度）。
    /// - 额度：不限 / 每小时滚动窗口 N 次（默认 3）/ 每存档 N 次。
    /// - 可选强制传送：gap 严格大于 ForceGapThreshold 时启动倒计时，归零后强制传送到最新重生点（不消耗主动额度）；
    ///   倒计时期间差距回落到阈值以内（或玩家死亡/被复活/主动传送）则取消。
    /// </summary>
    public sealed class RespawnRuleEngine
    {
        private readonly Dictionary<PlayerId, PlayerLifeState> _states = new Dictionary<PlayerId, PlayerLifeState>();
        private readonly List<PlayerId> _scratchReady = new List<PlayerId>();

        public DeathMode Mode { get; }
        public DeathPenaltyOptions Penalty { get; }
        public CatchUpTeleportOptions CatchUp { get; }
        /// <summary>最新激活的重生点编号；0 表示起点区域（尚未激活任何重生点）。</summary>
        public int ActiveRespawnPointIndex { get; private set; } = 0;
        public const float HourWindowSeconds = 3600f;
        private readonly CheckpointLedger _checkpoints = new CheckpointLedger();
        public CheckpointRecord ActiveCheckpoint => _checkpoints.Latest;
        private ulong _nextCatchUpReservationId;
        private readonly Dictionary<PlayerId, (CatchUpTeleportResult Request, CatchUpLimitMode Limit)> _catchUpReservations =
            new Dictionary<PlayerId, (CatchUpTeleportResult, CatchUpLimitMode)>();

        public RespawnRuleEngine(DeathMode mode, DeathPenaltyOptions penalty, IEnumerable<PlayerId> players, CatchUpTeleportOptions catchUp = null)
        {
            Mode = mode;
            Penalty = penalty ?? new DeathPenaltyOptions();
            CatchUp = catchUp ?? new CatchUpTeleportOptions();
            foreach (var p in players)
            {
                _states[p] = new PlayerLifeState { Player = p, RespawnPointIndex = 0 };
            }
        }

        /// <summary>按默认规则创建：模式 2 + 死亡惩罚 + 追赶传送（开启、每小时 3 次、不强制传送）。</summary>
        public static RespawnRuleEngine CreateDefault(IEnumerable<PlayerId> players)
        {
            return new RespawnRuleEngine(CoopRuleDefaults.DefaultDeathMode, CoopRuleDefaults.CreatePenalty(), players, CoopRuleDefaults.CreateCatchUp());
        }

        public IReadOnlyCollection<PlayerLifeState> States => _states.Values;

        public PlayerLifeState GetState(PlayerId player)
        {
            if (!_states.TryGetValue(player, out var state))
                throw new KeyNotFoundException($"Unknown player {player}");
            return state;
        }

        public bool TryGetState(PlayerId player, out PlayerLifeState state) => _states.TryGetValue(player, out state);

        /// <summary>确保玩家在规则表中（迟到加入/重连的客人）。</summary>
        public void EnsurePlayer(PlayerId player)
        {
            if (!_states.ContainsKey(player)) _states[player] = new PlayerLifeState { Player = player, RespawnPointIndex = 0 };
        }

        /// <summary>同步某玩家本地激活的重生点序号（客人/房主各自本地世界独立推进）；ActiveRespawnPointIndex 取所有玩家最大值。</summary>
        public void SetPlayerRespawnPointIndex(PlayerId player, int index, float nowSeconds)
        {
            EnsurePlayer(player);
            var s = _states[player];
            if (index < 0) index = 0;
            if (index > s.RespawnPointIndex) s.RespawnPointIndex = index; // 追赶传送后本地新点不会让序号倒退
            if (s.RespawnPointIndex > ActiveRespawnPointIndex) ActiveRespawnPointIndex = s.RespawnPointIndex;
            UpdateForceCountdowns(nowSeconds);
        }

        /// <summary>房主只为首次验证的检查点分配全局序号。队友重访时沿用该点的序号。</summary>
        public bool RecordCheckpoint(PlayerId player, CheckpointLocation location, float nowSeconds)
        {
            if (location.Id == null) return false;
            if (_checkpoints.TryGet(location, out var existing))
            {
                SetPlayerRespawnPointIndex(player, existing.Index, nowSeconds);
                return false;
            }
            if (!_checkpoints.TryConfirm(ActiveRespawnPointIndex + 1, location)) return false;
            SetPlayerRespawnPointIndex(player, _checkpoints.Latest.Index, nowSeconds);
            return true;
        }

        public void RefreshForceCountdowns(float nowSeconds) => UpdateForceCountdowns(nowSeconds);

        /// <summary>复制进度（重生点序号/传送次数/倒计时），用于房主修改规则后重建引擎而不丢进度。</summary>
        public void CopyProgressFrom(RespawnRuleEngine other) => CopyProgressFrom(other, copyReservations: false);

        public void CopyProgressFrom(RespawnRuleEngine other, bool copyReservations)
        {
            if (other == null) return;
            if (other.ActiveRespawnPointIndex > ActiveRespawnPointIndex) ActiveRespawnPointIndex = other.ActiveRespawnPointIndex;
            _checkpoints.CopyFrom(other._checkpoints);
            _nextCatchUpReservationId = Math.Max(_nextCatchUpReservationId, other._nextCatchUpReservationId);
            if (copyReservations)
                foreach (var pending in other._catchUpReservations) _catchUpReservations[pending.Key] = pending.Value;
            foreach (var os in other.States)
            {
                if (!_states.TryGetValue(os.Player, out var s)) _states[os.Player] = s = new PlayerLifeState { Player = os.Player };
                if (os.RespawnPointIndex > s.RespawnPointIndex) s.RespawnPointIndex = os.RespawnPointIndex;
                s.TeleportUsesSinceSave = os.TeleportUsesSinceSave;
                s.TeleportUseTimes.Clear();
                for (int i = 0; i < os.TeleportUseTimes.Count; i++) s.TeleportUseTimes.Add(os.TeleportUseTimes[i]);
                s.ForceTeleportAtSeconds = os.ForceTeleportAtSeconds;
                if (os.DeathCountSinceRespawnPoint > s.DeathCountSinceRespawnPoint) s.DeathCountSinceRespawnPoint = os.DeathCountSinceRespawnPoint;
            }
        }

        // ------------------------------------------------------------------ 死亡 / 复活

        public DeathOutcome OnPlayerDied(PlayerId player, float nowSeconds)
        {
            var s = GetState(player);
            if (s.IsDead)
            {
                // 幂等：重复的死亡通知不重复计数
                var existingWait = Mode == DeathMode.SpectateUntilNextRespawnPoint
                    ? float.PositiveInfinity
                    : Math.Max(0f, s.RespawnReadyAtSeconds - nowSeconds);
                return new DeathOutcome(player, Mode, existingWait, s.DeathCountSinceRespawnPoint);
            }

            s.IsDead = true;
            s.IsRespawnReady = false;
            s.DeathCountSinceRespawnPoint++;
            s.ForceTeleportAtSeconds = null; // 死亡期间不进行强制传送倒计时

            float wait;
            if (Mode == DeathMode.SpectateUntilNextRespawnPoint)
            {
                wait = float.PositiveInfinity;
                s.RespawnReadyAtSeconds = float.PositiveInfinity;
            }
            else
            {
                wait = Penalty.ComputeDelay(s.DeathCountSinceRespawnPoint);
                s.RespawnReadyAtSeconds = nowSeconds + wait;
                if (wait <= 0f) s.IsRespawnReady = true;
            }
            return new DeathOutcome(player, Mode, wait, s.DeathCountSinceRespawnPoint);
        }

        /// <summary>
        /// 队友触碰/激活了一个重生点。只有编号更大的新重生点才会触发复活与惩罚重置；回到旧点无效。
        /// activator 为触碰该重生点的玩家（其所在重生点编号更新为新点）。
        /// </summary>
        public RespawnPointOutcome OnRespawnPointActivated(int respawnPointIndex, float nowSeconds, PlayerId? activator = null)
        {
            var outcome = new RespawnPointOutcome { RespawnPointIndex = respawnPointIndex };
            if (respawnPointIndex <= ActiveRespawnPointIndex)
            {
                return outcome; // 旧点/同一点：不处理
            }

            ActiveRespawnPointIndex = respawnPointIndex;
            outcome.IsNewRespawnPoint = true;

            foreach (var s in _states.Values)
            {
                s.DeathCountSinceRespawnPoint = 0;
                s.ForceTeleportAtSeconds = null;
                if (s.IsDead)
                {
                    s.IsDead = false;
                    s.IsRespawnReady = false;
                    s.RespawnReadyAtSeconds = nowSeconds;
                    s.RespawnPointIndex = respawnPointIndex; // 在新重生点复活
                    outcome.Revived.Add(s.Player);
                }
                else
                {
                    s.IsRespawnReady = false;
                    s.RespawnReadyAtSeconds = float.PositiveInfinity;
                    if (activator.HasValue && s.Player == activator.Value)
                    {
                        s.RespawnPointIndex = respawnPointIndex; // 触发者到达了新重生点
                    }
                }
            }

            UpdateForceCountdowns(nowSeconds);
            return outcome;
        }

        /// <summary>推进规则：处理强制传送倒计时，并返回倒计时结束可复活的玩家。</summary>
        public RuleTickResult Update(float nowSeconds) => Update(nowSeconds, deferForcedTeleports: false);

        public RuleTickResult Update(float nowSeconds, bool deferForcedTeleports)
        {
            var result = new RuleTickResult();

            // 1) 强制追赶传送倒计时
            if (CatchUp.Enabled && CatchUp.ForceTeleportEnabled)
            {
                foreach (var s in _states.Values)
                {
                    if (!s.ForceTeleportAtSeconds.HasValue) continue;
                    if (s.IsDead)
                    {
                        s.ForceTeleportAtSeconds = null;
                        continue;
                    }
                    if (GetRespawnPointGap(s.Player) <= CatchUp.ForceGapThreshold)
                    {
                        s.ForceTeleportAtSeconds = null; // 差距已回到阈值以内
                        continue;
                    }
                    if (nowSeconds >= s.ForceTeleportAtSeconds.Value)
                    {
                        if (!deferForcedTeleports) s.RespawnPointIndex = ActiveRespawnPointIndex;
                        s.ForceTeleportAtSeconds = null;
                        result.ForcedTeleports.Add(s.Player);
                    }
                }
            }
            else
            {
                foreach (var s in _states.Values) s.ForceTeleportAtSeconds = null;
            }

            // 2) 复活倒计时
            if (Mode == DeathMode.RespawnAtLastRespawnPoint)
            {
                foreach (var s in _states.Values)
                {
                    if (s.IsDead && !s.IsRespawnReady && nowSeconds >= s.RespawnReadyAtSeconds)
                    {
                        s.IsRespawnReady = true;
                        result.RespawnReady.Add(s.Player);
                    }
                }
            }
            return result;
        }

        /// <summary>兼容入口：只返回本 tick 可以复活的玩家（强制传送仍会生效，但不在此返回值中体现，生产代码请用 Update）。</summary>
        public IReadOnlyList<PlayerId> Tick(float nowSeconds)
        {
            _scratchReady.Clear();
            _scratchReady.AddRange(Update(nowSeconds).RespawnReady);
            return _scratchReady;
        }

        /// <summary>尝试让玩家复活：仅当已死亡、倒计时结束且处于最新重生点时成功（模式 2）。</summary>
        public bool TryRespawn(PlayerId player, float nowSeconds)
        {
            var s = GetState(player);
            if (!s.IsDead) return false;
            if (Mode != DeathMode.RespawnAtLastRespawnPoint) return false; // 模式 1 只能由新重生点触发
            if (nowSeconds < s.RespawnReadyAtSeconds) return false;
            s.IsDead = false;
            s.IsRespawnReady = false;
            s.RespawnPointIndex = ActiveRespawnPointIndex; // 在最新激活的重生点复活
            s.ForceTeleportAtSeconds = null;
            UpdateForceCountdowns(nowSeconds);
            return true;
        }

        /// <summary>全员死亡/重开：所有人在当前最新重生点复活，死亡计数重置。</summary>
        public IReadOnlyList<PlayerId> OnTeamWipeRestart(float nowSeconds)
        {
            var revived = new List<PlayerId>();
            foreach (var s in _states.Values)
            {
                s.DeathCountSinceRespawnPoint = 0;
                s.RespawnReadyAtSeconds = float.PositiveInfinity;
                s.IsRespawnReady = false;
                s.ForceTeleportAtSeconds = null;
                s.RespawnPointIndex = ActiveRespawnPointIndex;
                if (s.IsDead)
                {
                    s.IsDead = false;
                    revived.Add(s.Player);
                }
            }
            return revived;
        }

        public void RemovePlayer(PlayerId player)
        {
            _states.Remove(player);
            _catchUpReservations.Remove(player);
        }

        public void ClearPlayerCheckpointProgress(PlayerId player)
        {
            if (!_states.TryGetValue(player, out var state)) return;
            state.RespawnPointIndex = 0;
            state.ForceTeleportAtSeconds = null;
            _catchUpReservations.Remove(player);
        }

        // ------------------------------------------------------------------ 追赶传送

        /// <summary>玩家与最新重生点相差的重生点数量（0 表示不落后）。</summary>
        public int GetRespawnPointGap(PlayerId player)
        {
            if (!_states.TryGetValue(player, out var s)) return 0;
            return Math.Max(0, ActiveRespawnPointIndex - s.RespawnPointIndex);
        }

        /// <summary>开新存档 / 新一轮流程时重置 PerSave 额度（不影响每小时滚动窗口计数）。</summary>
        public void ResetPerSaveUses()
        {
            foreach (var s in _states.Values) s.TeleportUsesSinceSave = 0;
            _catchUpReservations.Clear();
        }

        /// <summary>当前滚动 1 小时窗口内已使用的主动传送次数。</summary>
        public int GetTeleportUsesInLastHour(PlayerId player, float nowSeconds)
        {
            var s = GetState(player);
            PruneOldUses(s, nowSeconds);
            return s.TeleportUseTimes.Count;
        }

        /// <summary>当前剩余可用主动传送次数（LimitMode=None 返回 int.MaxValue）。</summary>
        public int GetRemainingTeleports(PlayerId player, float nowSeconds)
        {
            var s = GetState(player);
            switch (CatchUp.LimitMode)
            {
                case CatchUpLimitMode.None: return int.MaxValue;
                case CatchUpLimitMode.PerHour:
                    PruneOldUses(s, nowSeconds);
                    return Math.Max(0, CatchUp.PerHourLimit - s.TeleportUseTimes.Count);
                case CatchUpLimitMode.PerSave:
                    return Math.Max(0, CatchUp.PerSaveLimit - s.TeleportUsesSinceSave);
                default: return 0;
            }
        }

        private static void PruneOldUses(PlayerLifeState s, float nowSeconds)
        {
            var cutoff = nowSeconds - HourWindowSeconds;
            int remove = 0;
            while (remove < s.TeleportUseTimes.Count && s.TeleportUseTimes[remove] <= cutoff) remove++;
            if (remove > 0) s.TeleportUseTimes.RemoveRange(0, remove);
        }

        /// <summary>只检查是否可主动传送到最新重生点，不消耗次数。</summary>
        public CatchUpTeleportResult CheckCatchUpTeleport(PlayerId player, float nowSeconds)
        {
            if (!_states.TryGetValue(player, out var s))
                return new CatchUpTeleportResult { Success = false, Reason = CatchUpReason.PlayerNotInSession, FromRespawnPointIndex = 0, ToRespawnPointIndex = ActiveRespawnPointIndex };
            if (!CatchUp.Enabled)
                return new CatchUpTeleportResult { Success = false, Reason = CatchUpReason.FeatureDisabled, FromRespawnPointIndex = s.RespawnPointIndex, ToRespawnPointIndex = ActiveRespawnPointIndex };
            if (s.IsDead)
                return new CatchUpTeleportResult { Success = false, Reason = CatchUpReason.PlayerDead, FromRespawnPointIndex = s.RespawnPointIndex, ToRespawnPointIndex = ActiveRespawnPointIndex };
            if (_catchUpReservations.ContainsKey(player))
                return new CatchUpTeleportResult { Success = false, Reason = CatchUpReason.InProgress, FromRespawnPointIndex = s.RespawnPointIndex, ToRespawnPointIndex = ActiveRespawnPointIndex, RemainingUses = GetRemainingTeleports(player, nowSeconds) };
            if (GetRespawnPointGap(player) < Math.Max(1, CatchUp.GapThreshold))
                return new CatchUpTeleportResult { Success = false, Reason = CatchUpReason.GapTooSmall, FromRespawnPointIndex = s.RespawnPointIndex, ToRespawnPointIndex = ActiveRespawnPointIndex, RemainingUses = GetRemainingTeleports(player, nowSeconds) };
            if (GetRemainingTeleports(player, nowSeconds) <= 0)
                return new CatchUpTeleportResult { Success = false, Reason = CatchUpReason.NoRemainingUses, FromRespawnPointIndex = s.RespawnPointIndex, ToRespawnPointIndex = ActiveRespawnPointIndex, RemainingUses = 0 };

            return new CatchUpTeleportResult
            {
                Success = true,
                Reason = CatchUpReason.Ok,
                FromRespawnPointIndex = s.RespawnPointIndex,
                ToRespawnPointIndex = ActiveRespawnPointIndex,
                RemainingUses = GetRemainingTeleports(player, nowSeconds)
            };
        }

        /// <summary>玩家主动请求传送到最新重生点（由房主校验并执行）。成功消耗 1 次额度。</summary>
        public CatchUpTeleportResult TryCatchUpTeleport(PlayerId player, float nowSeconds)
        {
            var reservation = ReserveCatchUpTeleport(player, nowSeconds);
            if (!reservation.Success) return reservation;
            CommitCatchUpTeleport(player, reservation.ReservationId, true, nowSeconds);
            reservation.RemainingUses = CatchUp.LimitMode == CatchUpLimitMode.None ? int.MaxValue : GetRemainingTeleports(player, nowSeconds);
            return reservation;
        }

        public CatchUpTeleportResult ReserveCatchUpTeleport(PlayerId player, float nowSeconds)
            => ReserveCatchUpTeleport(player, nowSeconds, forced: false);

        public CatchUpTeleportResult ReserveCatchUpTeleport(PlayerId player, float nowSeconds, bool forced)
        {
            var check = forced ? CheckForcedCatchUp(player) : CheckCatchUpTeleport(player, nowSeconds);
            if (!check.Success) return check;
            check.ReservationId = ++_nextCatchUpReservationId;
            _catchUpReservations.Add(player, (check, CatchUp.LimitMode));
            _states[player].ForceTeleportAtSeconds = null;
            return check;
        }

        private CatchUpTeleportResult CheckForcedCatchUp(PlayerId player)
        {
            if (!_states.TryGetValue(player, out var state)) return new CatchUpTeleportResult { Reason = CatchUpReason.PlayerNotInSession };
            if (!CatchUp.Enabled || !CatchUp.ForceTeleportEnabled) return new CatchUpTeleportResult { Reason = CatchUpReason.FeatureDisabled };
            if (state.IsDead) return new CatchUpTeleportResult { Reason = CatchUpReason.PlayerDead };
            if (_catchUpReservations.ContainsKey(player)) return new CatchUpTeleportResult { Reason = CatchUpReason.InProgress };
            if (GetRespawnPointGap(player) <= CatchUp.ForceGapThreshold) return new CatchUpTeleportResult { Reason = CatchUpReason.GapTooSmall };
            return new CatchUpTeleportResult { Success = true, Forced = true, FromRespawnPointIndex = state.RespawnPointIndex, ToRespawnPointIndex = ActiveRespawnPointIndex };
        }

        public bool CommitCatchUpTeleport(PlayerId player, ulong reservationId, bool landed, float nowSeconds)
        {
            if (!_catchUpReservations.TryGetValue(player, out var reservation) || reservation.Request.ReservationId != reservationId) return false;
            _catchUpReservations.Remove(player);
            var state = _states[player];
            if (!landed || state.IsDead) return false;
            state.RespawnPointIndex = Math.Max(state.RespawnPointIndex, reservation.Request.ToRespawnPointIndex);
            state.ForceTeleportAtSeconds = null;
            if (!reservation.Request.Forced)
            {
                switch (reservation.Limit)
                {
                    case CatchUpLimitMode.PerHour:
                        PruneOldUses(state, nowSeconds);
                        state.TeleportUseTimes.Add(nowSeconds);
                        break;
                    case CatchUpLimitMode.PerSave:
                        state.TeleportUsesSinceSave++;
                        break;
                }
            }
            UpdateForceCountdowns(nowSeconds);
            return true;
        }

        public bool ReleaseCatchUpTeleport(PlayerId player, ulong reservationId)
        {
            return _catchUpReservations.TryGetValue(player, out var reservation) && reservation.Request.ReservationId == reservationId &&
                   _catchUpReservations.Remove(player);
        }

        /// <summary>剩余强制传送倒计时秒数；未开启倒计时返回 null。</summary>
        public float? GetForceTeleportRemaining(PlayerId player, float nowSeconds)
        {
            if (!_states.TryGetValue(player, out var s) || !s.ForceTeleportAtSeconds.HasValue) return null;
            return Math.Max(0f, s.ForceTeleportAtSeconds.Value - nowSeconds);
        }

        private void UpdateForceCountdowns(float nowSeconds)
        {
            if (!CatchUp.Enabled || !CatchUp.ForceTeleportEnabled)
            {
                foreach (var s in _states.Values) s.ForceTeleportAtSeconds = null;
                return;
            }
            foreach (var s in _states.Values)
            {
                if (s.IsDead || _catchUpReservations.ContainsKey(s.Player))
                {
                    s.ForceTeleportAtSeconds = null;
                    continue;
                }
                var gap = GetRespawnPointGap(s.Player);
                if (gap > CatchUp.ForceGapThreshold)
                {
                    if (!s.ForceTeleportAtSeconds.HasValue)
                        s.ForceTeleportAtSeconds = nowSeconds + Math.Max(0f, CatchUp.ForceCountdownSeconds);
                }
                else
                {
                    s.ForceTeleportAtSeconds = null;
                }
            }
        }
    }
}
