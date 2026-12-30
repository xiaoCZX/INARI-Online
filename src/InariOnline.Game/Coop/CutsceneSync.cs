using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 全员共同剧情（所有玩家都触发同一段剧情后再共同播放）：
    /// - 开启规则且联机会话中：本地 TimelineModulePlayer.Play 被拦截，记录“本地已触发 key”并上报房主，暂不播放；
    /// - 房主收集所有在房间内玩家（含自己）的触发记录，全部触发后广播 CutsceneSync(Action=0) 并同步播放；
    /// - 收到房主“开始播放”后 PlayRemote(key) 授权并播放本地同一段 Timeline（抑制再次拦截/上报）。
    /// </summary>
    public static class CutsceneSync
    {
        private static bool _suppress;
        private static readonly HashSet<string> _authorized = new HashSet<string>();
        private static readonly HashSet<string> _reportedLocal = new HashSet<string>();
        public static bool Available { get; internal set; }
        internal static bool CanIdentifyCutscenes => TimelineFields.PlayMode?.FieldType == typeof(PlayMode);

        private static class TimelineFields
        {
            internal static readonly FieldInfo PlayMode = typeof(TimelineModulePlayer).GetField("playMode", BindingFlags.Instance | BindingFlags.NonPublic);
        }

        /// <summary>由 Mod 层注入：本地触发剧情后的上报入口（房主本地处理 / 客人发给房主）。</summary>
        public static Action<string> LocalCutscenePlayed;

        public static void ResetSession()
        {
            _suppress = false;
            _authorized.Clear();
            _reportedLocal.Clear();
        }

        public static string KeyOf(TimelineModulePlayer t)
        {
            if (t == null) return string.Empty;
            try
            {
                if (!string.IsNullOrEmpty(t.ID)) return t.ID;
            }
            catch (Exception) { }
            return "path:" + PathOf(t.transform);
        }

        private static string PathOf(Transform tr)
        {
            var sb = new StringBuilder();
            while (tr != null)
            {
                if (sb.Length > 0) sb.Insert(0, '/');
                sb.Insert(0, tr.name);
                tr = tr.parent;
            }
            return sb.ToString();
        }

        public static bool IsCutscene(TimelineModulePlayer t)
        {
            try
            {
                if (t == null || !CanIdentifyCutscenes) return false;
                var mode = (PlayMode)TimelineFields.PlayMode.GetValue(t);
                return mode == PlayMode.CutSceneMode || mode == PlayMode.InGameCutSceneMode || mode == PlayMode.FreeCutSceneMode;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Harmony Prefix 调用：返回 true 表示拦截本地 Play（等待全员触发后由房主统一放行）。
        /// 首次拦截时上报本地触发事件（每 key 仅上报一次）。
        /// </summary>
        public static bool ShouldBlockLocalPlay(TimelineModulePlayer t)
        {
            if (!Available || !CoopRuntime.InSession || _suppress || t == null) return false;
            try
            {
                if (!t.isActiveAndEnabled) return false;
                var rules = CoopRuntime.Rules;
                if (rules == null || !rules.CoopCutsceneAllPlayers) return false;
                if (!IsCutscene(t)) return false;
                string key = KeyOf(t);
                if (string.IsNullOrEmpty(key)) return false;
                if (_authorized.Contains(key)) return false;
                var report = LocalCutscenePlayed;
                if (report == null) return false;
                if (_reportedLocal.Add(key))
                {
                    CoopLog.I($"[Cutscene] 本地已触发剧情 {key}，等待所有玩家触发后共同播放");
                    try { report(key); }
                    catch (Exception ex)
                    {
                        _reportedLocal.Remove(key);
                        CoopLog.W("[Cutscene] 上报剧情触发异常：" + ex.Message);
                        return false;
                    }
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>房主全员触发完毕 / 客人收到房主广播：按 key 找到本地同一段剧情并播放（授权，不再拦截/上报）。</summary>
        public static bool PlayRemote(string key, bool pendingRetry = false)
        {
            if (!Available || !CoopRuntime.InSession || string.IsNullOrEmpty(key)) return false;
            try
            {
                _authorized.Add(key);
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<TimelineModulePlayer>();
                TimelineModulePlayer target = null;
                for (int i = 0; i < all.Length; i++)
                {
                    var t = all[i];
                    if (t != null && string.Equals(KeyOf(t), key, StringComparison.Ordinal) && IsCutscene(t)) { target = t; break; }
                }
                if (target == null)
                {
                    if (!pendingRetry) CoopLog.W($"[Cutscene] 本地找不到对应剧情 {key}（可能双方不在同一场景或仍在加载）");
                    return false;
                }
                if (target.IsPlaybackActive)
                {
                    CoopLog.I($"[Cutscene] 目标剧情 {key} 正在本地播放，跳过重复同步播放");
                    return true;
                }
                bool wasActive = _suppress;
                _suppress = true;
                try
                {
                    target.Play();
                    CoopLog.I($"[Cutscene] 全员共同剧情：本地开始播放 {key}");
                }
                finally
                {
                    _suppress = wasActive;
                }
                return true;
            }
            catch (Exception ex)
            {
                if (!pendingRetry) CoopLog.W("[Cutscene] 同步播放剧情异常：" + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }
    }
}
