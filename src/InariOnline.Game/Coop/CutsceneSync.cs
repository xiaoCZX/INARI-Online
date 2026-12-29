using System;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 全员共同剧情：任意玩家本地触发一段过场时间线时，通知房主广播给所有玩家，其他玩家在本地找到同一段剧情并同时播放。
    /// 通过 Harmony 在 TimelineModulePlayer.Play 之后调用 NotifyLocalPlayed；远程播放时用抑制标记避免再次广播形成回环。
    /// </summary>
    public static class CutsceneSync
    {
        private static bool _suppress;
        private static FieldInfo _playModeField;
        private static bool _playModeFieldInit;

        /// <summary>由 Mod 层注入：本地触发剧情后的上报入口（房主直接广播 / 客人发给房主）。</summary>
        public static Action<string> LocalCutscenePlayed;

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

        private static bool IsCutscene(TimelineModulePlayer t)
        {
            try
            {
                if (!_playModeFieldInit)
                {
                    _playModeFieldInit = true;
                    _playModeField = typeof(TimelineModulePlayer).GetField("playMode", BindingFlags.Instance | BindingFlags.NonPublic);
                }
                if (_playModeField == null) return true;
                var mode = (PlayMode)_playModeField.GetValue(t);
                return mode == PlayMode.CutSceneMode || mode == PlayMode.InGameCutSceneMode || mode == PlayMode.FreeCutSceneMode;
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>TimelineModulePlayer.Play 的后置调用：仅当“全员共同剧情”开启且不是远程同步播放时上报。</summary>
        public static void NotifyLocalPlayed(TimelineModulePlayer t)
        {
            if (_suppress || t == null) return;
            if (!CoopRuntime.InSession) return;
            var rules = CoopRuntime.Rules;
            if (rules == null || !rules.CoopCutsceneAllPlayers) return;
            if (!IsCutscene(t)) return;
            string key = KeyOf(t);
            if (string.IsNullOrEmpty(key)) return;
            try
            {
                CoopLog.I($"[Cutscene] 本地上报剧情触发：{key}");
                LocalCutscenePlayed?.Invoke(key);
            }
            catch (Exception ex)
            {
                CoopLog.W("[Cutscene] 上报剧情触发异常：" + ex.Message);
            }
        }

        /// <summary>按 key 在本地场景中找到同一段剧情并播放（不触发再次上报）。</summary>
        public static bool PlayRemote(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            try
            {
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<TimelineModulePlayer>();
                TimelineModulePlayer target = null;
                for (int i = 0; i < all.Length; i++)
                {
                    var t = all[i];
                    if (t == null) continue;
                    if (string.Equals(KeyOf(t), key, StringComparison.Ordinal)) { target = t; break; }
                }
                if (target == null)
                {
                    CoopLog.W($"[Cutscene] 本地找不到对应剧情 {key}，无法同步播放（可能双方不在同一场景）");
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
                    CoopLog.I($"[Cutscene] 全员共同剧情：本地同步播放 {key}");
                }
                finally
                {
                    _suppress = wasActive;
                }
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W("[Cutscene] 同步播放剧情异常：" + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }
    }
}
