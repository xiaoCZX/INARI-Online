using System;
using System.Collections.Generic;
using System.Reflection;
using InariOnline.Core.Rules;
using UnityEngine;
using UnityEngine.SceneManagement;
using TimelineSave = Resources.Scripts.Timeline.Player.TimelineSaveMoudle;

namespace InariOnline.Game.Coop
{
    public sealed class RespawnCheckpointObjects
    {
        private static readonly FieldInfo TriggerSpawn = typeof(SaveTriggerAction).GetField("spawnPoint", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TimelineSpawn = typeof(TimelineSave).GetField("spawnPoint", BindingFlags.Instance | BindingFlags.NonPublic);
        private readonly Dictionary<(string, string), CheckpointLocation> _known = new Dictionary<(string, string), CheckpointLocation>();
        private readonly HashSet<int> _scanned = new HashSet<int>();

        public void Reset()
        {
            _known.Clear();
            _scanned.Clear();
        }

        public void SceneUnloaded(Scene scene) => _scanned.Remove(scene.handle);

        public void ObserveLoadedScenes()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded || !_scanned.Add(scene.handle)) continue;
                foreach (var root in scene.GetRootGameObjects())
                {
                    foreach (var trigger in root.GetComponentsInChildren<SaveTriggerAction>(true)) Remember(trigger);
                    foreach (var timeline in root.GetComponentsInChildren<TimelineSave>(true)) Remember(timeline);
                }
            }
        }

        private void Remember(Component component)
        {
            if (TryDescribe(component, out _, out var point)) _known.TryAdd((point.Scene, point.Id), point);
        }

        public bool TryResolve(CheckpointLocation report, out CheckpointLocation canonical) =>
            _known.TryGetValue((report.Scene, report.Id), out canonical);

        public static bool TryGetActiveScene(GameManager gm, out SceneRoot root)
        {
            root = gm?.CurrentGameSequenceManager?.CurrentSceneRoot;
            return gm != null && gm.PlayMode != PlayMode.MenuMode && gm.SceneTranslationManager?.IsLoadingScene == false &&
                   root != null && root.SceneReferenceData != null && root.IsActivate && root.gameObject.scene.isLoaded &&
                   root.AuthoredPlayMode != PlayMode.MenuMode && AvatarStateUtil.IsValidGameplaySceneName(root.SceneName);
        }

        private static bool TryDescribe(Component source, out SceneRoot root, out CheckpointLocation point)
        {
            point = default;
            root = source != null ? source.GetComponentInParent<SceneRoot>(true) : null;
            if (root == null || root.SceneReferenceData == null || root.AuthoredPlayMode == PlayMode.MenuMode || !root.gameObject.scene.isLoaded ||
                !AvatarStateUtil.IsValidGameplaySceneName(root.SceneName)) return false;
            var field = source is SaveTriggerAction ? TriggerSpawn : TimelineSpawn;
            if (!(field?.GetValue(source) is Transform spawn) || spawn == null) return false;
            var position = spawn.position;
            return CheckpointLocation.TryCreate(root.SceneName, position.x, position.y, out point);
        }

        public static void NotifyLocalSave(Component source, Transform instigator = null)
        {
            if (!CoopRuntime.InSession) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var machine = gm?.PlayerStateMachine;
                if (machine == null || (source is SaveTriggerAction && (instigator == null ||
                    (instigator != machine.transform && !instigator.IsChildOf(machine.transform))))) return;
                if (!TryDescribe(source, out var root, out var point) || !root.IsActivate ||
                    gm.CurrentGameSequenceManager?.CurrentSceneRoot != root) return;
                var save = gm.DataManager?.OutGameData;
                if (save == null || !point.IsNear(save.CurrentSceneName, save.SpawnPoint.x, save.SpawnPoint.y, 0.02f)) return;
                RespawnRuleRuntime.OnLocalCheckpointActivated(point.Id, point.Scene, point.X, point.Y);
            }
            catch (Exception ex) { CoopLog.W("[Rules] 读取原生存档点失败 " + ex.Message); }
        }
    }
}
