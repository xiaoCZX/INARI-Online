using System;
using System.IO;
using System.Reflection;
using System.Threading;
using DHUtil;
using DHUtil.Scenario;
using InariOnline.Core.Saves;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    internal static class CoopGuestSave
    {
        private static readonly GuestSaveOwnership Ownership = new GuestSaveOwnership();
        private static readonly FieldInfo SaveFileLock = typeof(DataManager).GetField("_saveFileLock", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SavingOutGame = typeof(DataManager).GetField("_isSavingOutGame", BindingFlags.Instance | BindingFlags.NonPublic);
        private static DataManager _ownerManager;
        private static OutGameData _ownedSave;
        private static bool _bossChallenge;
        private static float _retryAt;
        private static int _entryFrame;
        private static bool _warnedAboutNativeWrites;

        public static bool HasActiveSave => IsActive(Singleton<GameManager>.Instance, Ownership.Generation);
        internal static bool IsBossChallengeSave(GameManager gm) => _bossChallenge && _ownedSave != null &&
            ReferenceEquals(gm?.DataManager, _ownerManager) && ReferenceEquals(_ownerManager.OutGameData, _ownedSave);

        public static bool IsActive(GameManager gm, long generation)
            => GetWritableSave(gm, generation) != null && gm.PlayMode != PlayMode.MenuMode;

        public static OutGameData GetWritableSave(GameManager gm, long generation)
        {
            var dm = gm != null ? gm.DataManager : null;
            var save = dm?.OutGameData;
            return ReferenceEquals(dm, _ownerManager) && ReferenceEquals(save, _ownedSave) &&
                Ownership.CanWrite(generation, save?.SaveDataIndex) ? save : null;
        }

        public static bool IsAtTitle(GameManager gm)
            => gm != null && gm.PlayMode == PlayMode.MenuMode && !IsSceneTransitioning(gm);

        private static bool IsSceneTransitioning(GameManager gm)
        {
            var scene = gm.SceneTranslationManager;
            return scene != null && (scene.IsLoadingScene || scene.IsTransitionInProgress);
        }

        public static bool NativeWritesIdle(DataManager dm)
        {
            // WriteToFileAsync holds the semaphore until its disk task completes. SaveOutGameData
            // can also queue a coalesced write from its continuation after that semaphore is released.
            if (SaveFileLock?.GetValue(dm) is SemaphoreSlim gate && SavingOutGame?.GetValue(dm) is bool saving)
                return gate.CurrentCount == 1 && !saving;

            if (!_warnedAboutNativeWrites)
            {
                _warnedAboutNativeWrites = true;
                CoopLog.W("[GuestSave] 无法确认原生写盘状态，等待安全进档/清理");
            }
            return false;
        }

        internal static bool CheckNativeBindings() => SaveFileLock?.FieldType == typeof(SemaphoreSlim) &&
            SavingOutGame?.FieldType == typeof(bool);

        public static bool TryOpen(GameManager gm, bool copyLocalSave, bool bossChallenge, out long generation)
        {
            generation = 0;
            var dm = gm != null ? gm.DataManager : null;
            if (!IsAtTitle(gm) || dm?.OutGameData == null || !NativeWritesIdle(dm) || !Ownership.TryAcquire(out generation)) return false;

            _ownerManager = dm;
            _bossChallenge = bossChallenge;
            _entryFrame = Time.frameCount;
            try
            {
                dm.DeleteSaveDataFile(GuestSaveOwnership.Slot);
                if (copyLocalSave && !bossChallenge) CopyLocalSave(dm);
                gm.LoadSlot(GuestSaveOwnership.Slot, bossChallenge ? ConfigureBossChallengeSave : null);
                _ownedSave = dm.OutGameData;
                if (GetWritableSave(gm, generation) == null)
                    throw new InvalidOperationException($"临时存档加载后的槽位为 {_ownedSave?.SaveDataIndex}，预期为 #{GuestSaveOwnership.Slot}");

                CoopLog.I($"[GuestSave] 已加载临时存档 #{GuestSaveOwnership.Slot}（第 {generation} 代）");
                return true;
            }
            catch
            {
                Retire(generation);
                throw;
            }
        }

        private static void ConfigureBossChallengeSave(OutGameData data)
        {
            data.Difficulty = DifficultyLevel.Hard;
            data.DataFileTime = DateTime.Now.ToString("yyyy-MM-dd");
        }

        private static void CopyLocalSave(DataManager dm)
        {
            try
            {
                string folder = SavePaths.AbsoluteSaveFolder;
                int? slot = GuestSaveFiles.FindLatestSlot(folder, dm.HasSaveDataFile);
                if (slot.HasValue)
                {
                    GuestSaveFiles.CopyToTempSlot(folder, slot.Value, SetCopiedSlotIndex);
                    CoopLog.I($"[GuestSave] 已复制最新本地存档 #{slot.Value} 和 Zone 快照到 #{GuestSaveOwnership.Slot}");
                    return;
                }
            }
            catch (Exception ex)
            {
                CoopLog.W($"[GuestSave] 复制本地存档失败，清理副本后使用全新临时档：{ex.GetType().Name}: {ex.Message}");
                dm.DeleteSaveDataFile(GuestSaveOwnership.Slot);
            }
            CoopLog.I($"[GuestSave] 使用全新临时存档 #{GuestSaveOwnership.Slot}");
        }

        private static void SetCopiedSlotIndex(string path, bool isZone)
        {
            var file = new ES3File(path, syncWithFile: true);
            if (isZone && !file.KeyExists("InGameData")) throw new InvalidDataException($"Zone 快照缺少 InGameData：{Path.GetFileName(path)}");
            var data = file.Load<OutGameData>("OutGameData");
            data.SaveDataIndex = GuestSaveOwnership.Slot;
            file.Save("OutGameData", data);
            file.Sync();
        }

        public static void MarkSceneEntry() => _entryFrame = Time.frameCount;

        public static bool EntryStartedThisFrame => _entryFrame == Time.frameCount;

        public static void Retire(long generation)
        {
            if (!Ownership.RequestCleanup(generation)) return;
            _retryAt = 0f;
            CoopLog.I($"[GuestSave] 等待退出和原生写盘后清理 #{GuestSaveOwnership.Slot}（第 {generation} 代）");
        }

        public static void PollCleanup()
        {
            if (!Ownership.CleanupRequested || EntryStartedThisFrame || Time.unscaledTime < _retryAt) return;
            long generation = Ownership.Generation;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var dm = gm != null ? gm.DataManager : null;
                if (dm?.OutGameData == null) return;
                bool inUse = dm.OutGameData.SaveDataIndex == GuestSaveOwnership.Slot && !IsAtTitle(gm);
                if (inUse)
                {
                    if (ReferenceEquals(dm, _ownerManager) && ReferenceEquals(dm.OutGameData, _ownedSave) &&
                        gm.PlayMode != PlayMode.LoadingMode && gm.PlayMode != PlayMode.ReStartMode && !IsSceneTransitioning(gm))
                    {
                        _retryAt = Time.unscaledTime + 2f;
                        CoopLog.I($"[GuestSave] 临时存档 #{GuestSaveOwnership.Slot} 返回标题（第 {generation} 代）");
                        EventBus.Publish(new GameInGame2MainMenuScenarioEvent());
                    }
                    return;
                }

                bool writesIdle = NativeWritesIdle(_ownerManager) && (ReferenceEquals(dm, _ownerManager) || NativeWritesIdle(dm));
                if (!Ownership.CanClean(generation, inUse, writesIdle)) return;
                _ownerManager.DeleteSaveDataFile(GuestSaveOwnership.Slot);
                Ownership.CompleteCleanup(generation);
                _ownerManager = null;
                _ownedSave = null;
                _bossChallenge = false;
                CoopLog.I($"[GuestSave] 已删除临时存档 #{GuestSaveOwnership.Slot}（第 {generation} 代）");
            }
            catch (Exception ex)
            {
                _retryAt = Time.unscaledTime + 2f;
                CoopLog.W($"[GuestSave] 清理临时存档失败（第 {generation} 代）：{ex.Message}");
            }
        }
    }
}
