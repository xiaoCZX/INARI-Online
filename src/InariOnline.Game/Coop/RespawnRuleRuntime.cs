using System;
using System.Collections.Generic;
using DHUtil;
using DHUtil.Scenario;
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
        public static string LastCheckpointScene { get; private set; } = string.Empty;
        public static float LastCheckpointX { get; private set; }
        public static float LastCheckpointY { get; private set; }
        private static readonly HashSet<string> _visitedCheckpoints = new HashSet<string>();

        public static void ClearPending()
        {
            WaitingRespawn = false;
            Spectating = false;
            RespawnAt = 0f;
        }

        public static void ResetForSession()
        {
            ClearPending();
            DeathCount = 0;
            LocalCheckpointIndex = 0;
            LastCheckpointScene = string.Empty;
            LastCheckpointX = 0f;
            LastCheckpointY = 0f;
            _visitedCheckpoints.Clear();
        }

        /// <summary>本地主角死亡（死亡动画结束后由 PlayerDeadState 覆盖回调触发）。返回 false 表示未接管（按原版立即重开）。</summary>
        public static bool OnLocalPlayerDied()
        {
            var rules = CoopRuntime.Rules;
            if (!CoopRuntime.InSession || rules == null) return false;
            DeathCount++;
            if (rules.DeathMode == DeathMode.SpectateUntilNextRespawnPoint)
            {
                WaitingRespawn = true;
                Spectating = true;
                RespawnAt = 0f;
                CoopLog.I($"[Rules] 死亡模式1：进入观战，等待新重生点被激活（本周期第 {DeathCount} 次死亡）");
                return true;
            }
            Spectating = false;
            var penalty = rules.ToPenalty();
            float delay = penalty.ComputeDelay(DeathCount);
            CoopLog.I($"[Rules] 死亡模式2：本周期第 {DeathCount} 次死亡，惩罚等待 {delay:0.0} 秒后在上一个重生点复活");
            if (delay <= 0f)
            {
                WaitingRespawn = false;
                RespawnAt = 0f;
                PublishRestart();
                return true;
            }
            WaitingRespawn = true;
            RespawnAt = Time.unscaledTime + delay;
            return true;
        }

        public static void Tick(float now)
        {
            if (!WaitingRespawn || Spectating) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm != null && gm.PlayMode == PlayMode.PauseMode) return; // 观战/死亡等待期间打开暂停菜单时不触发复活，关闭菜单后继续
            }
            catch (Exception) { }
            if (now >= RespawnAt)
            {
                CoopLog.I("[Rules] 死亡惩罚倒计时结束，开始复活");
                WaitingRespawn = false;
                Spectating = false;
                RespawnAt = 0f;
                PublishRestart();
            }
        }

        private static void PublishRestart()
        {
            try { EventBus.Publish(new GameRestartScenarioEvent()); }
            catch (Exception ex) { CoopLog.W("[Rules] 发布重开事件异常：" + ex.Message); }
        }

        private static void RestartNow()
        {
            if (!WaitingRespawn) return;
            WaitingRespawn = false;
            Spectating = false;
            RespawnAt = 0f;
            PublishRestart();
        }

        /// <summary>本地玩家首次激活新重生点（存档点/剧情保存点）。重访旧点不重复触发。</summary>
        public static void OnLocalCheckpointActivated(string key, string scene, float x, float y)
        {
            if (!CoopRuntime.InSession) return;
            if (string.IsNullOrEmpty(key)) key = "checkpoint";
            if (!_visitedCheckpoints.Add(key)) return;
            DeathCount = 0;
            LocalCheckpointIndex++;
            LastCheckpointScene = scene ?? string.Empty;
            LastCheckpointX = x;
            LastCheckpointY = y;
            CoopLog.I($"[Rules] 本地激活新重生点：{key}（本地序号 {LocalCheckpointIndex}，场景 {scene}，位置 ({x:0.0},{y:0.0})），死亡惩罚计数重置");
            try { LocalCheckpointActivated?.Invoke(LocalPlayerId()); } catch (Exception ex) { CoopLog.W("[Rules] 通知重生点激活异常：" + ex.Message); }
            if (WaitingRespawn)
            {
                CoopLog.I("[Rules] 本地新重生点已激活，立即复活（跳过剩余等待/观战）");
                RestartNow();
            }
        }

        /// <summary>模式1 全体阵亡：统一在上一重生点（本地最近保存的重生点）复活。</summary>
        public static void OnTeamWipeRespawn()
        {
            if (!CoopRuntime.InSession) return;
            CoopLog.I($"[Rules] 全体阵亡：统一在上一重生点复活（当前{(WaitingRespawn ? (Spectating ? "观战中" : "等待复活") : "存活")}）");
            if (WaitingRespawn) RestartNow();
        }

        /// <summary>远端（队友/房主）激活新重生点：重置惩罚计数并唤醒等待中的本地死亡玩家。</summary>
        public static void OnRemoteCheckpointActivated(byte sourcePid = 255)
        {
            if (!CoopRuntime.InSession) return;
            CoopLog.I($"[Rules] 远端玩家 P{sourcePid} 激活新重生点：重置死亡惩罚计数" + (WaitingRespawn ? "，并立即复活" : string.Empty));
            DeathCount = 0;
            if (WaitingRespawn) RestartNow();
        }

        private static byte LocalPlayerId()
        {
            return CoopRuntime.Role == CoopNetRole.Host ? (byte)0 : (byte)1;
        }
    }
}
