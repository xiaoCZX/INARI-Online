using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    public static class BossChallengeRuntime
    {
        public static bool Available { get; internal set; }
        public static Func<bool> CanSelect;
        public static Action<string, bool> RequestHostScene;
        public static Func<bool> HoldHostBoss;
        public static Func<bool> HostRoundActive;
        public static Func<bool> HostCombatActive;
        public static bool IsGuestSave => CoopGuestSave.IsBossChallengeSave(Singleton<GameManager>.Instance);
        public static bool IsNetworkFight => IsGuestSave || HostRoundActive?.Invoke() == true;
        internal static bool IsHostBattle => HostCombatActive?.Invoke() == true;

        private static bool _enteringHostScene;
        private static BossBlackboard _heldBoss;
        private static SceneRoot _root;
        private static BossChallengeStage _stage;
        private static BossBlackboard _boss;
        private static Door[] _doors = Array.Empty<Door>();
        private static BossChallengeState _guestState;
        private static BossChallengeState _presentedState;
        private static BossRunTimeData _guestHud;
        private static BossHpUI _hpUi;
        private static BossDefenceUI _defenceUi;
        private static bool _guestArenaActive;
        private static bool _applyingDoors;
        private static int _guestMusicStep;

        private static class Native
        {
            internal static readonly Func<BossChallengeStage, BossBlackboard> Boss = BossChallengeBindings.Read<BossChallengeStage, BossBlackboard>("boss");
            internal static readonly Action<BossChallengeStage, bool> SetClearTime = BossChallengeBindings.Write<BossChallengeStage, bool>("<HasClearTime>k__BackingField");
            internal static readonly Action<BossChallengeStage, bool> SetRecorded = BossChallengeBindings.Write<BossChallengeStage, bool>("<IsRecorded>k__BackingField");
            internal static readonly Action<BossChallengeStage, float> SetElapsed = BossChallengeBindings.Write<BossChallengeStage, float>("_elapsed");
            internal static readonly Func<BossChallengeStage, bool> Hidden = BossChallengeBindings.Read<BossChallengeStage, bool>("_isBossHidden");
            internal static readonly Func<BossBlackboard, BossRunTimeData> Model = BossChallengeBindings.Read<BossBlackboard, BossRunTimeData>("bossRunTimeData");
            internal static readonly Action<BossChallengeStage, bool> SetHidden = BossChallengeBindings.Bind<Action<BossChallengeStage, bool>>(
                typeof(BossChallengeStage), "SetBossHidden", false, typeof(bool));
            internal static readonly Action<TimelineBgmChange> ApplyMusic = BossChallengeBindings.Bind<Action<TimelineBgmChange>>(
                typeof(BossBlackboard), "ApplyBgmChange", true, typeof(TimelineBgmChange));
            internal static readonly Action<BossBlackboard> PrepareMusic = BossChallengeBindings.Bind<Action<BossBlackboard>>(
                typeof(BossBlackboard), "PrepareHealthBgmSteps", false);
            internal static readonly Func<BossBlackboard, int> MusicCursor = BossChallengeBindings.Read<BossBlackboard, int>("_healthBgmStepCursor");
            internal static readonly Func<BossBlackboard, List<int>> MusicOrder = BossChallengeBindings.Read<BossBlackboard, List<int>>("_healthBgmStepOrder");
        }

        internal static bool CheckNativeBindings() => Native.Boss != null && BossChallengeHazards.CheckNativeBindings();

        public static void ClearHazards() => BossChallengeHazards.Reset();
        public static void ExpireGuestHazards() => BossChallengeHazards.ExpireGuest();

        public static bool TryGetStage(SceneRoot root, out BossChallengeStage stage, out BossBlackboard boss)
        {
            stage = null;
            boss = null;
            if (root == null || !BossChallengeRound.IsScene(root.SceneName)) return false;
            if (_root != root || _stage == null)
            {
                _root = root;
                _stage = root.GetComponentInChildren<BossChallengeStage>(includeInactive: true);
                _boss = _stage != null ? Native.Boss(_stage) : null;
                _doors = root.GetComponentsInChildren<Door>(includeInactive: true);
            }
            stage = _stage;
            boss = _boss;
            return stage != null && boss != null && boss.Entity != null;
        }

        internal static bool AllowNativeEntry(string scene)
        {
            if (_enteringHostScene) return true;
            if (CoopRuntime.Role == CoopNetRole.Guest || IsGuestSave)
            {
                CanSelect?.Invoke();
                return false;
            }
            if (RequestHostScene == null) return true;
            RequestHostScene(scene, false);
            return false;
        }

        internal static bool AllowNativeAdvance(string scene)
        {
            if (IsGuestSave) return false;
            var gm = Singleton<GameManager>.Instance;
            var root = gm?.SceneTranslationManager?.CurrentSceneRoot;
            if (RequestHostScene == null || root == null || !BossChallengeRound.IsScene(root.SceneName)) return true;
            RequestHostScene(scene, true);
            return false;
        }

        public static void EnterHostScene(GameManager gm, string scene)
        {
            if (!BossChallengeRound.IsScene(scene) || !CoopGuestSave.NativeWritesIdle(gm.DataManager))
                throw new InvalidOperationException("challenge entry is not ready");
            _enteringHostScene = true;
            try
            {
                StopEntryMusic();
                gm.BossChallengeScene(scene);
            }
            finally { _enteringHostScene = false; }
        }

        public static bool NativeWritesIdle(GameManager gm) => gm?.DataManager != null && CoopGuestSave.NativeWritesIdle(gm.DataManager);

        public static void StopEntryMusic()
        {
            var music = Singleton<BGMManager>.Instance;
            if (music == null) return;
            music.StopBGM();
            music.ResetAmbience();
        }

        internal static bool AllowBossIntro(BossBlackboard boss)
        {
            if (!BossChallengeRound.IsScene(boss.gameObject.scene.name)) return true;
            if (IsGuestSave) return false;
            if (HoldHostBoss?.Invoke() != true) return true;
            _heldBoss = boss;
            return false;
        }

        public static void ReleaseHostBoss()
        {
            if (_heldBoss == null || HoldHostBoss?.Invoke() == true) return;
            var boss = _heldBoss;
            _heldBoss = null;
            if (boss.isActiveAndEnabled && !boss.IsBossStarted) boss.PlayIntroCutSceneAndBoss();
        }

        public static void ForgetHostBoss() => _heldBoss = null;

        public static bool TryCaptureState(GameManager gm, uint roundId, out BossChallengeState state)
        {
            state = default;
            if (!TryGetStage(gm?.SceneTranslationManager?.CurrentSceneRoot, out var stage, out var boss)) return false;
            var flags = BossChallengeFlags.None;
            if (boss.IsBossStarted) flags |= BossChallengeFlags.Started;
            if (boss.Entity.IsDead && !boss.IsDeathDeferred) flags |= BossChallengeFlags.Defeated;
            if (stage.HasClearTime) flags |= BossChallengeFlags.HasClearTime;
            if (stage.IsRecorded) flags |= BossChallengeFlags.Recorded;
            if (Native.Hidden(stage)) flags |= BossChallengeFlags.Hidden;
            if (boss.GFXObject != null && boss.GFXObject.transform.localScale.x < 0f) flags |= BossChallengeFlags.FacingLeft;
            var model = Native.Model(boss);
            var animator = boss.CustomAnimator;
            float maxHealth = Mathf.Clamp(boss.Entity.GetMaxHealth(), 0f, ProtocolValidation.MaxEntityHealth);
            float maxDefence = Mathf.Clamp(boss.Entity.DefenceComponent.MaximumDefence, 0f, ProtocolValidation.MaxEntityHealth);
            float health = Mathf.Clamp(boss.Entity.Health, 0f, maxHealth);
            if (boss.PatternHealthActive)
            {
                maxHealth = Mathf.Clamp(boss.PatternHealthMax, 0f, ProtocolValidation.MaxEntityHealth);
                health = Mathf.Clamp(boss.PatternHealth, 0f, maxHealth);
            }
            state = new BossChallengeState(roundId, flags, (byte)Mathf.Clamp(boss.Phase, 0, 32),
                (byte)Mathf.Clamp(model.CurrentLife, 0, 32), animator != null ? animator.CurrentStateId : 0,
                animator != null ? Mathf.Clamp(animator.speed, 0f, 16f) : 0f, health, maxHealth,
                Mathf.Clamp(boss.Entity.DefenceComponent.Defence, 0f, maxDefence), maxDefence,
                stage.HasClearTime ? Mathf.Clamp(stage.ClearTime, 0f, 5999.99f) : 0f,
                (byte)Mathf.Clamp(Native.MusicCursor(boss), 0, byte.MaxValue), CaptureOpenDoors());
            return true;
        }

        private static ushort CaptureOpenDoors()
        {
            ushort mask = 0;
            for (int i = 0; i < _doors.Length && i < 16; i++)
                if (_doors[i] != null && _doors[i].IsOpen) mask |= (ushort)(1 << i);
            return mask;
        }

        public static void ReceiveState(BossChallengeState state)
        {
            if (IsGuestSave) _guestState = state;
        }

        internal static void ApplyGuestPresentation(GameManager gm, Snapshot snapshot)
        {
            if (_guestState.RoundId == 0 || _guestState.RoundId != snapshot.RoundId ||
                !AvatarStateUtil.TryGetActiveGameplayScene(gm, out var root) ||
                !TryGetStage(root, out var stage, out var boss)) return;

            // Keep result and music updates available even when the host has no visible avatar (pause or finisher).
            if (snapshot.SceneHash != 0 && snapshot.SceneHash != AvatarStateUtil.HashScene(root.SceneName)) return;
            var state = _guestState;
            bool starting = state.Has(BossChallengeFlags.Started) && !_presentedState.Has(BossChallengeFlags.Started);
            bool defeated = state.Has(BossChallengeFlags.Defeated);
            if (starting && !defeated) StartPresentation(gm, boss);
            if (state.Has(BossChallengeFlags.Started))
            {
                if (!defeated && !_guestArenaActive) TryJoinArena(gm, boss, snapshot);
                UpdatePresentation(boss, state);
            }
            if (defeated && !_presentedState.Has(BossChallengeFlags.Defeated)) FinishPresentation(gm, boss);
            if (state.OpenDoors != _presentedState.OpenDoors || _presentedState.RoundId == 0) ApplyDoorStates(state.OpenDoors);

            Native.SetClearTime(stage, state.Has(BossChallengeFlags.HasClearTime));
            Native.SetElapsed(stage, state.ClearTime);
            Native.SetRecorded(stage, state.Has(BossChallengeFlags.Recorded));
            if (Native.Hidden(stage) != state.Has(BossChallengeFlags.Hidden))
                Native.SetHidden(stage, state.Has(BossChallengeFlags.Hidden));
            _presentedState = state;
        }

        private static void ApplyDoorStates(ushort openDoors)
        {
            _applyingDoors = true;
            try
            {
                for (int i = 0; i < _doors.Length && i < 16; i++)
                {
                    var door = _doors[i];
                    if (door == null) continue;
                    bool open = (openDoors & (1 << i)) != 0;
                    if (open == door.IsOpen) continue;
                    if (open) door.Open();
                    else door.Close();
                }
            }
            finally { _applyingDoors = false; }
        }

        internal static bool AllowDoorToggle(Door door) => _applyingDoors || !IsGuestSave || !BossChallengeRound.IsScene(door.gameObject.scene.name);

        private static void StartPresentation(GameManager gm, BossBlackboard boss)
        {
            var entity = boss.Entity;
            if (entity.Blackboard == null) entity.Initialize(boss);
            _guestHud = new BossRunTimeData();
            _guestHud.Initialize(entity, boss.Profile.MaxLife);
            _hpUi = gm.GetBossUI<BossHpUI>();
            _defenceUi = gm.GetBossUI<BossDefenceUI>();
            _hpUi?.AddModel(_guestHud);
            _defenceUi?.AddModel(_guestHud);
            gm.SetActiveBossUI(true);
            if (_hpUi != null) _hpUi.gameObject.SetActive(true);
            if (_defenceUi != null) _defenceUi.gameObject.SetActive(true);
            _guestHud.OnEvent(ModelEventType.Init);
            Native.ApplyMusic(boss.Profile.Bgm);
            Native.PrepareMusic(boss);
            _guestMusicStep = 0;
        }

        private static void TryJoinArena(GameManager gm, BossBlackboard boss, Snapshot snapshot)
        {
            var player = gm.PlayerStateMachine;
            var arena = boss.Arena;
            if (arena == null || player == null || player.Entity.IsDead) return;
            if (arena.BoundsAuthored && !arena.Contains(player.transform.position))
            {
                foreach (var pose in snapshot.Players)
                {
                    if (pose.PlayerId != 0 || (pose.Flags & AvatarStateUtil.FlagVisible) == 0) continue;
                    var target = new Vector3(pose.PosX, pose.PosY, player.transform.position.z);
                    if (arena.Contains(target)) CoopWorldQuery.TeleportLocalPlayerSafe(player, target, out _, requireGround: true);
                    break;
                }
                if (!arena.Contains(player.transform.position)) return;
            }
            arena.Activate();
            _guestArenaActive = true;
        }

        private static void UpdatePresentation(BossBlackboard boss, BossChallengeState state)
        {
            var animator = boss.CustomAnimator;
            if (animator != null && state.Animation != 0)
            {
                if (state.AnimationSpeed != _presentedState.AnimationSpeed) animator.speed = state.AnimationSpeed;
                if (state.Animation != _presentedState.Animation) animator.Play(state.Animation);
            }
            if (boss.GFXObject != null && state.Has(BossChallengeFlags.FacingLeft) != _presentedState.Has(BossChallengeFlags.FacingLeft))
            {
                var gfx = boss.GFXObject.transform;
                var scale = gfx.localScale;
                scale.x = Mathf.Abs(scale.x) * (state.Has(BossChallengeFlags.FacingLeft) ? -1f : 1f);
                gfx.localScale = scale;
            }
            boss.Phase = state.Phase;
            if (_guestHud == null) return;
            if (state.Lives != _guestHud.CurrentLife)
            {
                _guestHud.AddLife(state.Lives - _guestHud.CurrentLife);
                _guestMusicStep = 0;
            }
            if (state.Health != _presentedState.Health || state.MaxHealth != _presentedState.MaxHealth)
                _guestHud.SetHpOverride(state.Health, state.MaxHealth);
            ApplyMusicSteps(boss, state.MusicStep);
            if (state.Defence != _presentedState.Defence || state.MaxDefence != _presentedState.MaxDefence)
            {
                boss.Entity.DefenceComponent.SetMaximumDefence(state.MaxDefence);
                boss.Entity.DefenceComponent.Defence = state.Defence;
                _guestHud.NotifyDefenceChanged();
            }
        }

        private static void ApplyMusicSteps(BossBlackboard boss, byte step)
        {
            var order = Native.MusicOrder(boss);
            while (_guestMusicStep < step && _guestMusicStep < order.Count)
                Singleton<BGMManager>.Instance.ApplyBGMParameters(boss.Profile.HealthBgmSteps[order[_guestMusicStep++]].parameters, instant: true);
        }

        private static void FinishPresentation(GameManager gm, BossBlackboard boss)
        {
            HideGuestHud(gm);
            boss.Arena?.Deactivate(0f);
            _guestArenaActive = false;
            Native.ApplyMusic(boss.Profile.DeathBgm);
            gm.PlayerStateMachine?.ShurikenModule?.ClearShurikensQuietly(fade: true);
            if (RespawnRuleRuntime.WaitingRespawn) RespawnRuleRuntime.ClearPending();
            gm.PlayerStateMachine?.TryReviveFromBossKill();
        }

        private static void HideGuestHud(GameManager gm)
        {
            if (_guestHud == null) return;
            if (_hpUi != null) _hpUi.RemoveModel(_guestHud);
            if (_defenceUi != null) _defenceUi.RemoveModel(_guestHud);
            _guestHud.Dispose();
            _guestHud = null;
            _hpUi = null;
            _defenceUi = null;
            if (gm != null) gm.SetActiveBossUI(false);
        }

        internal static void ResetGuestPresentation()
        {
            try
            {
                HideGuestHud(Singleton<GameManager>.Instance);
                if (_guestArenaActive && _boss != null) _boss.Arena?.Deactivate(0f);
            }
            catch (Exception ex) { CoopLog.W("[BossChallenge] Presentation cleanup: " + ex.GetType().Name); }
            BossChallengeHazards.Reset();
            _guestArenaActive = false;
            _guestState = _presentedState = default;
            _root = null;
            _stage = null;
            _boss = null;
            _doors = Array.Empty<Door>();
        }

        internal static void RespawnLocalPlayer()
        {
            var gm = Singleton<GameManager>.Instance;
            var player = gm?.PlayerStateMachine;
            if (player == null || player.CurrentStateType != PlayerStateType.Dead) return;
            player.PlayerRunTimeData.ResetAllSkillCooldowns();
            if (!player.TryReviveFromBossKill()) return;
            var root = gm.SceneTranslationManager.CurrentSceneRoot;
            if (!TryGetStage(root, out _, out var boss)) return;

            bool inFight = boss.IsBossStarted || _guestState.Has(BossChallengeFlags.Started);
            if (inFight && boss.Arena?.BoundsAuthored == true)
            {
                Rect bounds = boss.Arena.WorldRect;
                float side = boss.transform.position.x < bounds.center.x ? 1f : -1f;
                var landing = new Vector3(bounds.center.x + side * bounds.width * 0.25f,
                    Mathf.Clamp(player.transform.position.y, bounds.yMin + 0.5f, bounds.yMax - 0.5f));
                CoopWorldQuery.TeleportLocalPlayerSafe(player, landing, out _, requireGround: true);
            }
            else if (CoopWorldQuery.HasSceneSpawnPoint(root))
                CoopWorldQuery.TeleportLocalPlayerSafe(player, root.GetSpawnPoint(), out _, requireGround: true);
        }
    }
}
