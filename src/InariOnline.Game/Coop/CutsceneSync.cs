using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;

namespace InariOnline.Game.Coop
{
    public static class CutsceneSync
    {
        private sealed class PlaybackAttempt
        {
            public TimelineModulePlayer Target;
            public UnityEvent StartEvent;
            public UnityAction Listener;
            public bool Started;
        }

        private static TimelineModulePlayer _bypass;
        private static readonly CutscenePlaybackQueue<TimelineModulePlayer> _queue = new CutscenePlaybackQueue<TimelineModulePlayer>();
        private static readonly Dictionary<string, TimelineModulePlayer> _confirmed = new Dictionary<string, TimelineModulePlayer>();
        private static readonly Dictionary<string, PlaybackAttempt> _attempts = new Dictionary<string, PlaybackAttempt>();
        private static readonly Dictionary<string, TimelineModulePlayer> _released = new Dictionary<string, TimelineModulePlayer>();
        private static readonly Dictionary<string, float> _releaseUntil = new Dictionary<string, float>();
        private static bool _resetting;

        public static bool Available { get; internal set; }
        internal static bool CanIdentifyCutscenes => TimelineFields.PlayMode?.FieldType == typeof(PlayMode);
        private static bool Enabled => Available && CanIdentifyCutscenes &&
            CoopRuntime.Rules?.CoopCutsceneAllPlayers == true && (CanGate?.Invoke() ?? true);

        private static class TimelineFields
        {
            internal static readonly FieldInfo PlayMode = typeof(TimelineModulePlayer).GetField("playMode", BindingFlags.Instance | BindingFlags.NonPublic);
        }

        public static Action<string> LocalCutscenePlayed;
        public static Func<string, bool> ReportLocalTrigger;
        public static Func<bool> CanGate;

        public static void ResetSession() => ResetSession(resumeLocalTriggers: false);

        public static void ResetSession(bool resumeLocalTriggers)
        {
            _resetting = true;
            try
            {
                _queue.Reset(ReleaseLocalTrigger);
                TickReleased(Time.unscaledTime);
                foreach (var attempt in _attempts.Values) attempt.StartEvent?.RemoveListener(attempt.Listener);
                _attempts.Clear();
                _confirmed.Clear();
                if (!resumeLocalTriggers)
                {
                    _released.Clear();
                    _releaseUntil.Clear();
                }
            }
            finally { _resetting = false; }
        }

        public static string KeyOf(TimelineModulePlayer target)
        {
            if (target == null) return string.Empty;
            string scene = target.gameObject.scene.name;
            if (!string.IsNullOrEmpty(target.ID)) return scene + "|id:" + target.ID;
            var path = new StringBuilder();
            for (var tr = target.transform; tr != null; tr = tr.parent)
            {
                if (path.Length > 0) path.Insert(0, '/');
                path.Insert(0, tr.GetSiblingIndex());
            }
            return scene + "|path:" + path;
        }

        public static bool IsCutscene(TimelineModulePlayer target)
        {
            try
            {
                if (target == null || !CanIdentifyCutscenes) return false;
                var mode = (PlayMode)TimelineFields.PlayMode.GetValue(target);
                return mode == PlayMode.CutSceneMode || mode == PlayMode.InGameCutSceneMode || mode == PlayMode.FreeCutSceneMode;
            }
            catch (Exception) { return false; }
        }

        public static bool ShouldBlockLocalPlay(TimelineModulePlayer target)
        {
            try
            {
                if (_resetting || _bypass == target || !CoopRuntime.InSession || !Enabled || !IsCutscene(target) || !IsActiveTarget(target)) return false;
                if (ReportLocalTrigger == null && LocalCutscenePlayed == null) return false;
                string key = KeyOf(target);
                if (Encoding.UTF8.GetByteCount(key) > CutsceneSyncMsg.MaxKeyBytes || HasConfirmed(key)) return false;
                if (_released.TryGetValue(key, out var released) && released == target)
                {
                    _releaseUntil.Remove(key);
                    return false;
                }
                return _queue.Hold(key, target, Time.unscaledTime);
            }
            catch (Exception) { return false; }
        }

        public static bool QueuePlayback(string key) => _queue.Authorize(key, Time.unscaledTime);
        public static void Release(string key) => _queue.Release(key, ReleaseLocalTrigger);

        public static bool HasConfirmed(string key)
        {
            if (!_confirmed.TryGetValue(key, out var target)) return false;
            if (target != null && target.gameObject.scene.isLoaded) return true;
            _confirmed.Remove(key);
            return false;
        }

        public static event Action<string> PlaybackConfirmed;
        public static event Action<string> PlaybackReleased;

        public static void Tick(float now)
        {
            _queue.Tick(now, Enabled, Report, PlayQueued, ReleaseLocalTrigger);
            TickReleased(now);
        }

        private static bool Report(string key)
        {
            try
            {
                if (ReportLocalTrigger != null) return ReportLocalTrigger(key);
                if (LocalCutscenePlayed == null) return false;
                LocalCutscenePlayed(key);
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W("[Cutscene] 上报剧情触发失败 " + ex.Message);
                return false;
            }
        }

        private static bool PlayQueued(string key, TimelineModulePlayer target, bool retry)
        {
            if (!TryPlayRemote(key, target, retry)) return false;
            PlaybackConfirmed?.Invoke(key);
            return true;
        }

        public static bool PlayRemote(string key, bool pendingRetry = false) => TryPlayRemote(key, null, pendingRetry);

        private static bool TryPlayRemote(string key, TimelineModulePlayer original, bool pendingRetry)
        {
            if (!Enabled || !CoopRuntime.InSession || string.IsNullOrEmpty(key)) return false;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayMode == PlayMode.PauseMode || gm.SceneTranslationManager?.IsLoadingScene != false) return false;
                if (HasConfirmed(key)) return true;
                var target = IsActiveTarget(original) ? original : FindTarget(key);
                if (target == null)
                {
                    if (!pendingRetry) CoopLog.W("[Cutscene] 等待本地剧情 " + key);
                    return false;
                }
                return TryPlay(key, target);
            }
            catch (Exception ex)
            {
                if (!pendingRetry) CoopLog.W("[Cutscene] 无法播放剧情 " + ex.Message);
                return false;
            }
        }

        private static TimelineModulePlayer FindTarget(string key)
        {
            foreach (var candidate in UnityEngine.Resources.FindObjectsOfTypeAll<TimelineModulePlayer>())
                if (IsActiveTarget(candidate) && IsCutscene(candidate) && KeyOf(candidate) == key) return candidate;
            return null;
        }

        private static bool TryPlay(string key, TimelineModulePlayer target)
        {
            if (_attempts.TryGetValue(key, out var attempt))
            {
                if (attempt.Target == target)
                {
                    if (attempt.Started) return Confirm(key, target);
                    if (target.IsPlaybackActive) return false;
                }
                RemoveAttempt(key);
            }
            if (target.IsPlaybackActive) return Confirm(key, target);
            if (TimelineModulePlayer.PlayingCount != 0) return false;

            attempt = new PlaybackAttempt { Target = target, StartEvent = target.OnTimelineStartEvent };
            attempt.Listener = () => attempt.Started = true;
            attempt.StartEvent?.AddListener(attempt.Listener);
            _attempts[key] = attempt;
            var previous = _bypass;
            _bypass = target;
            try { target.Play(); }
            finally { _bypass = previous; }

            if (attempt.Started || (attempt.StartEvent == null && target.IsPlaybackActive)) return Confirm(key, target);
            if (!target.IsPlaybackActive) RemoveAttempt(key);
            return false;
        }

        private static bool Confirm(string key, TimelineModulePlayer target)
        {
            RemoveAttempt(key);
            _confirmed[key] = target;
            CoopLog.I("[Cutscene] 已确认本地剧情开始 " + key);
            return true;
        }

        private static void RemoveAttempt(string key)
        {
            if (!_attempts.TryGetValue(key, out var attempt)) return;
            attempt.StartEvent?.RemoveListener(attempt.Listener);
            _attempts.Remove(key);
        }

        private static void ReleaseLocalTrigger(string key, TimelineModulePlayer target)
        {
            PlaybackReleased?.Invoke(key);
            if (target == null) { RemoveAttempt(key); return; }
            _released[key] = target;
            _releaseUntil[key] = Time.unscaledTime + 5f;
            CoopLog.I("[Cutscene] 放行本地剧情 " + key);
        }

        private static void TickReleased(float now)
        {
            if (_releaseUntil.Count == 0) return;
            foreach (var key in new List<string>(_releaseUntil.Keys))
            {
                if (!_releaseUntil.TryGetValue(key, out var deadline) || !_released.TryGetValue(key, out var target)) continue;
                if (IsActiveTarget(target))
                {
                    if (Singleton<GameManager>.Instance?.PlayMode == PlayMode.PauseMode ||
                        (TimelineModulePlayer.PlayingCount != 0 && !target.IsPlaybackActive)) continue;
                    try
                    {
                        if (TryPlay(key, target))
                        {
                            _releaseUntil.Remove(key);
                            continue;
                        }
                    }
                    catch (Exception ex)
                    {
                        RemoveAttempt(key);
                        _releaseUntil.Remove(key);
                        CoopLog.W("[Cutscene] 本地剧情放行失败 " + ex.Message);
                        continue;
                    }
                }
                if (target == null || now >= deadline)
                {
                    RemoveAttempt(key);
                    _releaseUntil.Remove(key);
                    if (target == null) _released.Remove(key);
                }
            }
        }

        public static void SceneUnloaded(Scene scene)
        {
            _queue.ForgetLocalTriggers(target => target == null || target.gameObject.scene == scene);
            foreach (var key in new List<string>(_confirmed.Keys))
                if (_confirmed[key] == null || _confirmed[key].gameObject.scene == scene) _confirmed.Remove(key);
            foreach (var key in new List<string>(_released.Keys))
                if (_released[key] == null || _released[key].gameObject.scene == scene)
                {
                    _released.Remove(key);
                    _releaseUntil.Remove(key);
                }
            foreach (var key in new List<string>(_attempts.Keys))
                if (_attempts[key].Target == null || _attempts[key].Target.gameObject.scene == scene) RemoveAttempt(key);
        }

        private static bool IsActiveTarget(TimelineModulePlayer target)
        {
            if (target == null || !target.isActiveAndEnabled || !target.gameObject.activeInHierarchy) return false;
            var scene = target.gameObject.scene;
            if (!scene.IsValid() || !scene.isLoaded) return false;
            var gm = Singleton<GameManager>.Instance;
            if (gm == null || gm.PlayMode == PlayMode.MenuMode) return false;
            // INARI activates its current SceneRoot in an additive scene.
            var root = gm.CurrentGameSequenceManager?.CurrentSceneRoot;
            return root != null ? root.IsActivate && root.gameObject.scene == scene : SceneManager.GetActiveScene() == scene;
        }
    }
}
