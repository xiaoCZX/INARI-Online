using System;
using System.Collections.Generic;
using DHUtil;
using DHUtil.Scenario;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 死亡模式与死亡惩罚的游戏内执行（联机会话中生效，单机不改变原版行为）：
    /// - 模式2（默认）：死亡后在上一重生点复活；可选死亡惩罚倒计时（越死越久，上限），激活新重生点时重置；
    /// - 模式1：死亡后观战，直到新的重生点被激活（本地或队友）才复活；
    /// - 新重生点由任一玩家首次激活时重置全员/本地死亡计数，并立即结束等待/观战。
    /// </summary>
    public static class RespawnRuleRuntime
    {
        public static bool WaitingRespawn { get; private set; }
        public static bool Spectating { get; private set; }
        public static int DeathCount { get; private set; }
        public static float RespawnAt { get; private set; }
        public static float Remaining => WaitingRespawn && !Spectating ? Math.Max(0f, RespawnAt - Time.unscaledTime) : 0f;
        /// <summary>本地玩家首次激活新重生点时触发（OnlineRuntime 用来广播给其他玩家）。</summary>
        public static Action<byte> LocalCheckpointActivated;
        public static int LocalCheckpointIndex { get; private set; }
        public static string LastCheckpointId { get; private set; } = string.Empty;
        public static string LastCheckpointScene { get; private set; } = string.Empty;
        public static float LastCheckpointX { get; private set; }
        public static float LastCheckpointY { get; private set; }
        private static readonly HashSet<(string, string)> _visitedCheckpoints = new HashSet<(string, string)>();
        private static readonly TeamRespawnDelivery _teamRespawnDelivery = new TeamRespawnDelivery();
        private static readonly ChallengeEntryProtection _challengeEntry = new ChallengeEntryProtection();
        private static uint _challengeEntryRound;
        internal static Action ReleaseDeathOverride { set => _teamRespawnDelivery.ReleaseOverride = value; }
        public static bool ChallengeEntryWaiting => _challengeEntry.IsActive(_challengeEntryRound);
        public static bool CanCompleteChallengeLoad(uint roundId, bool alive) =>
            !_challengeEntry.IsActive(roundId) || _challengeEntry.CanCompleteLoad(roundId, alive);

        public static void BeginChallengeEntry(uint roundId)
        {
            _challengeEntryRound = roundId;
            _challengeEntry.Begin(roundId);
        }

        public static void CompleteChallengeEntryIfAlive(uint roundId, bool alive)
        {
            if (alive && _challengeEntry.MarkAlive(roundId))
            {
                _challengeEntryRound = 0;
                if (WaitingRespawn) ClearPending();
            }
        }

        public static uint DeathId => _teamRespawnDelivery.LastDeathId;
        public static Func<bool> IsActiveSession;
        public static bool Enabled => CoopRuntime.InSession && CoopRuntime.Rules != null && (IsActiveSession?.Invoke() ?? true);
        public static int BeginDeath()
        {
            _teamRespawnDelivery.BeginDeath();
            ClearWait();
            return _teamRespawnDelivery.Epoch;
        }

        public static bool IsCurrentDeath(int epoch) => epoch == _teamRespawnDelivery.Epoch;

        public static TeamPlayerObservation ObserveLife(PlayerStateMachine machine)
        {
            if (WaitingRespawn) return Spectating ? TeamPlayerObservation.WaitingRespawn : TeamPlayerObservation.PenaltyWaiting;
            if (machine == null) return TeamPlayerObservation.Unknown;
            if (machine.CurrentStateType == PlayerStateType.Dead || machine.Entity?.IsDead == true) return TeamPlayerObservation.DeathAnimation;
            if (_teamRespawnDelivery.DeathId != 0) ClearPending();
            return TeamPlayerObservation.Alive;
        }

        public static void ClearPending()
        {
            _teamRespawnDelivery.EndDeath();
            ClearWait();
        }

        private static void ClearWait()
        {
            WaitingRespawn = false;
            Spectating = false;
            RespawnAt = 0f;
        }

        public static void ResetForSession() => ResetForRound(0);

        public static void InterruptHostRound()
        {
            // 房主仍在同一存档。保留接管直到原版回调就绪且能够重开。
            if (CoopRuntime.Rules != null) _teamRespawnDelivery.InterruptHostRound(CoopRuntime.Rules.DeathMode);
        }

        public static void ResetForRound(uint round)
        {
            _challengeEntry.Reset();
            _challengeEntryRound = 0;
            _teamRespawnDelivery.Reset(round);
            ClearWait();
            ClearLocalProgress();
        }

        public static void ResetLocalProgress()
        {
            ClearPending();
            ClearLocalProgress();
        }

        private static void ClearLocalProgress()
        {
            DeathCount = 0;
            LocalCheckpointIndex = 0;
            LastCheckpointId = string.Empty;
            LastCheckpointScene = string.Empty;
            LastCheckpointX = 0f;
            LastCheckpointY = 0f;
            _visitedCheckpoints.Clear();
        }

        /// <summary>本地主角死亡（死亡动画结束后由 PlayerDeadState 覆盖回调触发）。返回 false 表示未接管（按原版立即重开）。</summary>
        public static bool OnLocalPlayerDied()
        {
            var rules = CoopRuntime.Rules;
            if (!Enabled) return false;
            DeathCount++;
            var action = BossChallengeDeathPolicy.Resolve(BossChallengeRuntime.IsNetworkFight, ChallengeEntryWaiting,
                BossChallengeRuntime.IsResultActive, rules.DeathMode);
            if (action == ChallengeDeathAction.RecoverDuringEntry)
            {
                WaitingRespawn = true;
                Spectating = false;
                RespawnAt = Time.unscaledTime;
                Tick(Time.unscaledTime);
                return true;
            }
            if (action == ChallengeDeathAction.RecoverAfterResult)
            {
                ClearPending();
                BossChallengeRuntime.RespawnLocalPlayer();
                return true;
            }
            if (action == ChallengeDeathAction.WaitForTeam)
            {
                WaitingRespawn = true;
                Spectating = true;
                RespawnAt = 0f;
                CoopLog.I($"[Rules] 死亡模式1：进入观战，等待新重生点被激活（本周期第 {DeathCount} 次死亡）");
                Tick(Time.unscaledTime);
                return true;
            }
            Spectating = false;
            var penalty = rules.ToPenalty();
            float delay = penalty.ComputeDelay(DeathCount);
            CoopLog.I($"[Rules] 死亡模式2：本周期第 {DeathCount} 次死亡，惩罚等待 {delay:0.0} 秒后在上一个重生点复活");
            if (delay <= 0f)
            {
                ClearPending();
                PublishRestart();
                return true;
            }
            WaitingRespawn = true;
            RespawnAt = Time.unscaledTime + delay;
            Tick(Time.unscaledTime);
            return true;
        }

        public static void Tick(float now)
        {
            if (!WaitingRespawn) return;
            var gm = Singleton<GameManager>.Instance;
            if (!RespawnCheckpointObjects.TryGetActiveScene(gm, out _) ||
                gm.SceneTranslationManager.IsTransitionInProgress || gm.PlayMode == PlayMode.ReStartMode) return;
            bool paused = gm.PlayMode == PlayMode.PauseMode;
            if (_challengeEntry.NeedsRecovery(_challengeEntryRound, alive: false))
            {
                bool alive = gm.PlayerStateMachine?.CurrentStateType != PlayerStateType.Dead && gm.PlayerStateMachine?.Entity?.IsDead != true;
                if (alive)
                {
                    CompleteChallengeEntryIfAlive(_challengeEntryRound, alive: true);
                    return;
                }
                if (paused || now < RespawnAt) return;
                if (BossChallengeRuntime.RecoverGuestEntryPlayer(gm))
                {
                    CompleteChallengeEntryIfAlive(_challengeEntryRound, alive: true);
                    return;
                }
                RespawnAt = now + 0.25f;
                return;
            }
            if (_teamRespawnDelivery.TryConsume(WaitingRespawn,
                allowTeamNotice: Spectating && CoopRuntime.Rules?.DeathMode == DeathMode.SpectateUntilNextRespawnPoint,
                paused: paused))
            {
                ClearWait();
                PublishRestart();
                return;
            }
            if (paused) return;
            if (Spectating && CoopRuntime.Rules?.DeathMode == DeathMode.RespawnAtLastRespawnPoint)
            {
                Spectating = false;
                RespawnAt = now + CoopRuntime.Rules.ToPenalty().ComputeDelay(DeathCount);
            }
            if (!Spectating && now >= RespawnAt) RestartNow();
        }

        private static void PublishRestart()
        {
            try
            {
                if (BossChallengeRuntime.IsNetworkFight) BossChallengeRuntime.RespawnLocalPlayer();
                else EventBus.Publish(new GameRestartScenarioEvent());
            }
            catch (Exception ex) { CoopLog.W("[Rules] 发布重开事件异常：" + ex.Message); }
        }

        public static void RestartNow()
        {
            if (!WaitingRespawn) return;
            ClearPending();
            PublishRestart();
        }

        /// <summary>本地玩家首次激活新重生点（存档点/剧情保存点）。重访旧点不重复触发。</summary>
        public static void OnLocalCheckpointActivated(string key, string scene, float x, float y)
        {
            if (BossChallengeRuntime.IsNetworkFight) return;
            if (!Enabled) return;
            if (string.IsNullOrEmpty(key)) return;
            bool firstVisit = _visitedCheckpoints.Add((scene, key));
            LastCheckpointId = key;
            LastCheckpointScene = scene ?? string.Empty;
            LastCheckpointX = x;
            LastCheckpointY = y;
            if (firstVisit)
            {
                DeathCount = 0;
                LocalCheckpointIndex++;
                CoopLog.I($"[Rules] 本地激活新重生点 {scene}/{key}，死亡惩罚计数重置");
            }
            try { LocalCheckpointActivated?.Invoke(LocalPlayerId()); } catch (Exception ex) { CoopLog.W("[Rules] 通知重生点激活异常：" + ex.Message); }
            if (firstVisit)
            {
                _teamRespawnDelivery.RequestLocalRestart();
                Tick(Time.unscaledTime);
            }
        }

        /// <summary>模式1 全体阵亡：统一在上一重生点（本地最近保存的重生点）复活。</summary>
        public static void OnTeamWipeRespawn()
        {
            if (CoopRuntime.InSession && Spectating) RestartNow();
        }

        public static void OnTeamWipeRespawn(TeamRespawnMsg notice)
        {
            if (!Enabled || CoopRuntime.Rules.DeathMode != DeathMode.SpectateUntilNextRespawnPoint) return;
            _teamRespawnDelivery.Receive(notice.RoundId, notice.Generation, notice.DeathId);
            Tick(Time.unscaledTime);
        }

        /// <summary>远端（队友/房主）激活新重生点：重置惩罚计数并唤醒等待中的本地死亡玩家。</summary>
        public static void OnRemoteCheckpointActivated(byte sourcePid = 255)
        {
            if (!CoopRuntime.InSession) return;
            CoopLog.I($"[Rules] 远端玩家 P{sourcePid} 激活新重生点：重置死亡惩罚计数" + (WaitingRespawn ? "，并立即复活" : string.Empty));
            DeathCount = 0;
            _teamRespawnDelivery.RequestLocalRestart();
            Tick(Time.unscaledTime);
        }

        private static byte LocalPlayerId()
        {
            return CoopRuntime.Role == CoopNetRole.Host ? (byte)0 : (byte)1;
        }
    }
}
