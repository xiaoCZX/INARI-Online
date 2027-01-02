using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    public static class BossChallengeRuntime
    {
        public static bool Available { get; internal set; }
        public static Func<bool> CanSelect;
        public static Func<string, bool, bool> RequestHostScene;
        public static Func<bool> HoldHostBoss;
        public static Func<bool> HostRoundActive;
        public static Func<bool> HostCombatActive;
        public static Func<uint> HostRoundId;
        public static bool IsGuestSave => CoopGuestSave.IsBossChallengeSave(Singleton<GameManager>.Instance);
        public static bool IsNetworkFight => IsGuestSave || HostRoundActive?.Invoke() == true;
        internal static bool IsHostBattle => HostCombatActive?.Invoke() == true;
        public static bool IsResultActive => _guestResultActive || (IsHostBattle && TryCaptureHostResult());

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
        private static bool _guestResultActive;
        private static float _nextGuestArenaJoinTryAt;
        private static bool _applyingDoors;
        private static int _guestMusicStep;
        private static SceneRoot _guestPreparedRoot;
        private static readonly Dictionary<uint, CustomAnimationClip> _guestClips = new Dictionary<uint, CustomAnimationClip>();
        private static readonly HashSet<uint> _missingGuestClips = new HashSet<uint>();
        private sealed class AnimationCapture
        {
            public uint Sequence;
            public CustomAnimationClip Clip;
            public int StateId;
            public Action<CustomAnimationClip> OnClipChanged;
        }
        private static readonly ConditionalWeakTable<CustomAnimator, AnimationCapture> _hostAnimation =
            new ConditionalWeakTable<CustomAnimator, AnimationCapture>();
        private static readonly List<CustomAnimationClip> _availableClips = new List<CustomAnimationClip>();
        private sealed class GuestKunaiAnchor
        {
            public BoxCollider2D Collider;
            public Vector2 HalfSize;
        }
        private static readonly ConditionalWeakTable<BossBlackboard, GuestKunaiAnchor> _guestKunaiAnchors =
            new ConditionalWeakTable<BossBlackboard, GuestKunaiAnchor>();
        private static readonly ChallengeRequestContext _challengeRequest = new ChallengeRequestContext();

        private static readonly FieldInfo SelectEntries = typeof(BossChallengeSelectUI).GetField("entries", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SelectPage = typeof(BossChallengeSelectUI).GetField("_page", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SelectStarting = typeof(BossChallengeSelectUI).GetField("_starting", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo SelectIsSelectable = typeof(BossChallengeSelectUI).GetMethod("IsSelectable", BindingFlags.Instance | BindingFlags.NonPublic,
            null, new[] { typeof(int) }, null);
        private static readonly FieldInfo TimerRestarting = typeof(BossChallengeTimer).GetField("_restarting", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo TravelScene = typeof(SceneMoveTrigger).GetField("sceneReferenceData", BindingFlags.Instance | BindingFlags.NonPublic);
        public static SceneRoot ChallengeRequestRoot => _challengeRequest.SourceScene as SceneRoot;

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
            internal static readonly Action<CustomAnimator, RaycastCollision2D> InitializeAnimator = BossChallengeBindings.Bind<Action<CustomAnimator, RaycastCollision2D>>(
                typeof(CustomAnimator), "Initialize", false, typeof(RaycastCollision2D));
        }

        internal static bool CheckNativeBindings() => Native.Boss != null && Native.SetClearTime != null && Native.SetRecorded != null &&
            Native.SetElapsed != null && Native.Hidden != null && Native.Model != null && Native.SetHidden != null &&
            Native.ApplyMusic != null && Native.PrepareMusic != null && Native.MusicCursor != null && Native.MusicOrder != null &&
            Native.InitializeAnimator != null && CoopGuestSave.CheckNativeBindings() &&
            SelectEntries?.FieldType == typeof(List<BossChallengeSelectUI.Entry>) &&
            SelectPage?.FieldType == typeof(int) && SelectStarting?.FieldType == typeof(bool) && TimerRestarting?.FieldType == typeof(bool) &&
            SelectIsSelectable?.ReturnType == typeof(bool) &&
            TravelScene?.FieldType == typeof(SceneReferenceData) && BossChallengeHazards.CheckNativeBindings();

        public static void ClearHazards() => BossChallengeHazards.Reset();
        public static void ExpireGuestHazards() => BossChallengeHazards.ExpireGuest();
        public static long InvalidPresentationValues { get; private set; }

        internal static void ClampDefenceUi(ref float maximum, ref float perSegment)
        {
            float requestedMaximum = maximum;
            float requestedSegment = perSegment;
            maximum = Mathf.Clamp(ProtocolValidation.IsFinite(maximum) ? maximum : 0f, 0f, BossChallengeState.MaxDisplayDefence);
            perSegment = Mathf.Max(1f, ProtocolValidation.IsFinite(perSegment) ? perSegment : 1f);
            if (maximum > 0f) perSegment = Mathf.Max(perSegment, maximum / BossChallengeState.MaxDefenceSegments);
            if (!ProtocolValidation.IsFinite(requestedMaximum) || requestedMaximum < 0f || requestedMaximum > maximum ||
                requestedSegment <= 0f || !ProtocolValidation.IsFinite(requestedSegment))
                InvalidPresentationValues++;
        }

        internal static int ClampDefenceSegmentCount(int count) => Math.Max(0, Math.Min(count, BossChallengeState.MaxDefenceSegments));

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

        internal static bool PrepareGuestPresentation(GameManager gm, SceneRoot root)
        {
            if (!IsGuestSave || gm == null || root == null || !TryGetStage(root, out _, out var boss) ||
                boss.CustomAnimator == null || boss.Collision2D == null || boss.Entity == null) return false;
            try
            {
                var entity = boss.Entity;
                if (entity.Blackboard != boss)
                {
                    entity.Initialize(boss);
                    entity.Blackboard = boss;
                }
                var animator = boss.CustomAnimator;
                animator.SoundEventsMuted = true;
                if (!animator.IsInitialized) Native.InitializeAnimator(animator, boss.Collision2D);
                if (!animator.IsInitialized) return false;
                if (!TryGetGuestKunaiAnchor(boss, out _, out _)) return false;
                if (!ReferenceEquals(_guestPreparedRoot, root))
                {
                    _guestPreparedRoot = root;
                    _guestClips.Clear();
                    _missingGuestClips.Clear();
                }
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W("[BossChallenge] Guest visual preparation: " + ex.GetType().Name);
                return false;
            }
        }

        internal static bool TryGetGuestKunaiAnchor(BossBlackboard boss, out BoxCollider2D collider, out Vector2 halfSize)
        {
            collider = null;
            halfSize = default;
            if (boss == null || boss.Collision2D == null || boss.Collision2D.Collider2D == null) return false;
            if (!_guestKunaiAnchors.TryGetValue(boss, out var anchor))
            {
                var source = boss.Collision2D.Collider2D;
                Vector2 size;
                Vector2 offset;
                if (source is BoxCollider2D box) { size = box.size; offset = box.offset; }
                else if (source is CapsuleCollider2D capsule) { size = capsule.size; offset = capsule.offset; }
                else if (source is CircleCollider2D circle) { size = Vector2.one * circle.radius * 2f; offset = circle.offset; }
                else
                {
                    var bounds = source.bounds;
                    Vector3 scale = source.transform.lossyScale;
                    size = new Vector2(bounds.size.x / Mathf.Max(0.001f, Mathf.Abs(scale.x)),
                        bounds.size.y / Mathf.Max(0.001f, Mathf.Abs(scale.y)));
                    Vector3 localCenter = source.transform.InverseTransformPoint(bounds.center);
                    offset = new Vector2(localCenter.x, localCenter.y);
                }
                if (size.x <= 0.01f || size.y <= 0.01f) return false;
                var go = new GameObject("INARI Challenge Kunai Anchor");
                go.layer = source.gameObject.layer;
                go.transform.SetParent(source.transform, worldPositionStays: false);
                go.transform.localPosition = offset;
                go.transform.localRotation = Quaternion.identity;
                go.transform.localScale = Vector3.one;
                var proxy = go.AddComponent<BoxCollider2D>();
                proxy.size = size;
                proxy.isTrigger = true;
                proxy.enabled = false;
                Vector3 lossy = source.transform.lossyScale;
                anchor = new GuestKunaiAnchor
                {
                    Collider = proxy,
                    HalfSize = new Vector2(size.x * Mathf.Abs(lossy.x) * 0.5f, size.y * Mathf.Abs(lossy.y) * 0.5f)
                };
                _guestKunaiAnchors.Add(boss, anchor);
            }
            collider = anchor.Collider;
            halfSize = anchor.HalfSize;
            return collider != null;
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

        public static bool AllowMainMenuReturn()
        {
            var root = Singleton<GameManager>.Instance?.SceneTranslationManager?.CurrentSceneRoot;
            if (!IsGuestSave || root == null || !BossChallengeRound.IsScene(root.SceneName)) return true;
            RestoreChallengeInteraction(root);
            ResetGuestPresentation();
            return true;
        }

        internal static bool HandleSelection(BossChallengeSelectUI ui)
        {
            if (CoopRuntime.Role == CoopNetRole.Offline && !IsGuestSave) return true;
            if (CoopRuntime.Role == CoopNetRole.Guest || IsGuestSave)
            {
                CanSelect?.Invoke();
                return false;
            }
            if (ui == null || RequestHostScene == null || CanSelect?.Invoke() == false ||
                !(SelectEntries?.GetValue(ui) is List<BossChallengeSelectUI.Entry> entries) ||
                !(SelectPage?.GetValue(ui) is int page) || page < 0 || page >= entries.Count || entries[page]?.scene == null) return false;
            try
            {
                if (SelectIsSelectable?.Invoke(ui, new object[] { page }) is not bool selectable || !selectable) return false;
            }
            catch (Exception ex)
            {
                CoopLog.W("[BossChallenge] Selection validation: " + ex.GetType().Name);
                return false;
            }
            string scene = entries[page].scene.SceneReference?.Name;
            if (!BossChallengeRound.IsScene(scene) || !RequestHostScene(scene, false)) return false;
            SelectStarting.SetValue(ui, true);
            return false;
        }

        internal static bool HandleTimerRestart(BossChallengeTimer timer)
        {
            if (!IsGuestSave && HostRoundActive?.Invoke() != true) return true;
            if (IsGuestSave || timer == null || RequestHostScene == null || CanSelect?.Invoke() == false) return false;
            var root = timer.GetComponentInParent<SceneRoot>();
            if (root == null || !BossChallengeRound.IsScene(root.SceneName) || !RequestHostScene(root.SceneName, false)) return false;
            TimerRestarting.SetValue(timer, true);
            return false;
        }

        internal static bool AllowTravelTrigger(SceneMoveTrigger trigger, Collider2D other)
        {
            if (IsGuestSave) return false;
            if (trigger == null || other == null || other.gameObject.layer != DHUtil.LayerMask.GetLayer.Player) return true;
            var root = trigger.GetComponentInParent<SceneRoot>();
            if (root == null || !BossChallengeRound.IsScene(root.SceneName) || HostRoundActive?.Invoke() != true) return true;
            if (!(TravelScene?.GetValue(trigger) is SceneReferenceData destination)) return false;
            string scene = destination.SceneReference?.Name;
            if (!BossChallengeRound.CanAdvance(root.SceneName, scene) || RequestHostScene == null) return false;
            RequestHostScene(scene, true);
            return false;
        }

        public static void RestoreChallengeInteraction(SceneRoot root)
        {
            if (root == null) return;
            try
            {
                var select = UnityEngine.Object.FindFirstObjectByType<BossChallengeSelectUI>();
                if (select != null) SelectStarting?.SetValue(select, false);
                foreach (var timer in root.GetComponentsInChildren<BossChallengeTimer>(true))
                    if (timer != null) TimerRestarting?.SetValue(timer, false);
            }
            catch (Exception ex) { CoopLog.W("[BossChallenge] Interaction restore: " + ex.GetType().Name); }
        }

        public static void SetChallengeRequestContext(SceneRoot root, uint roundId)
        {
            _challengeRequest.TryBegin(root, roundId, requestAccepted: true);
        }

        public static bool IsChallengeRequestContext(SceneRoot root, uint roundId) =>
            _challengeRequest.Matches(root, roundId);

        public static void ClearChallengeRequestContext() => _challengeRequest.Clear();

        public static void EnterHostScene(GameManager gm, string scene)
        {
            if (!BossChallengeRound.IsScene(scene) || !CoopGuestSave.NativeWritesIdle(gm.DataManager))
                throw new InvalidOperationException("challenge entry is not ready");
            _enteringHostScene = true;
            try
            {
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
            float maxDefence = Mathf.Clamp(boss.Entity.DefenceComponent.MaximumDefence, 0f, BossChallengeState.MaxDisplayDefence);
            float health = Mathf.Clamp(boss.Entity.Health, 0f, maxHealth);
            if (boss.PatternHealthActive)
            {
                flags |= BossChallengeFlags.MechanismHealth;
                maxHealth = Mathf.Clamp(boss.PatternHealthMax, 0f, ProtocolValidation.MaxEntityHealth);
                health = Mathf.Clamp(boss.PatternHealth, 0f, maxHealth);
            }
            maxHealth = Mathf.Clamp(maxHealth, 0f, BossChallengeState.MaxDisplayHealth);
            health = Mathf.Min(health, maxHealth);
            var animationCapture = GetAnimationCapture(animator);
            state = new BossChallengeState(roundId, flags, (byte)Mathf.Clamp(boss.Phase, 0, 32),
                (byte)Mathf.Clamp(model.CurrentLife, 0, 32), animator != null ? animator.CurrentStateId : 0,
                animator != null ? Mathf.Clamp(animator.speed, 0f, 16f) : 0f, health, maxHealth,
                Mathf.Clamp(boss.Entity.DefenceComponent.Defence, 0f, maxDefence), maxDefence,
                stage.HasClearTime ? Mathf.Clamp(stage.ClearTime, 0f, 5999.99f) : 0f,
                (byte)Mathf.Clamp(Native.MusicCursor(boss), 0, byte.MaxValue), CaptureOpenDoors(),
                animationCapture?.Sequence ?? 0, AnimationClipKey(animator != null ? animator.CurrentClip : null),
                animator != null ? animator.NormalizedTime : 0f, animator != null && animator.IsAnimationEnd);
            return true;
        }

        private static AnimationCapture GetAnimationCapture(CustomAnimator animator)
        {
            if (animator == null) return null;
            if (_hostAnimation.TryGetValue(animator, out var capture)) return capture;
            capture = new AnimationCapture { Sequence = 1, Clip = animator.CurrentClip, StateId = animator.CurrentStateId };
            capture.OnClipChanged = clip =>
            {
                capture.Sequence = capture.Sequence == uint.MaxValue ? 1u : capture.Sequence + 1u;
                capture.Clip = clip;
                capture.StateId = animator.CurrentStateId;
            };
            animator.OnClipChanged += capture.OnClipChanged;
            _hostAnimation.Add(animator, capture);
            return capture;
        }

        public static void NotifyAnimationReplay(CustomAnimator animator)
        {
            if (!IsHostBattle || animator == null) return;
            var capture = GetAnimationCapture(animator);
            if (capture == null) return;
            capture.Sequence = capture.Sequence == uint.MaxValue ? 1u : capture.Sequence + 1u;
        }

        private static bool TryCaptureHostResult()
        {
            var root = Singleton<GameManager>.Instance?.SceneTranslationManager?.CurrentSceneRoot;
            return TryGetStage(root, out _, out var boss) && boss.Entity.IsDead && !boss.IsDeathDeferred;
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
            if (!IsGuestSave) return;
            var root = Singleton<GameManager>.Instance?.SceneTranslationManager?.CurrentSceneRoot;
            if (TryGetStage(root, out _, out var boss) && state.MaxDefence > ClampGuestDefence(boss, state.MaxDefence))
                InvalidPresentationValues++;
            _guestState = state;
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
            if (defeated && !_presentedState.Has(BossChallengeFlags.Defeated))
            {
                _guestResultActive = true;
                FinishPresentation(gm, boss);
            }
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
            if (!PrepareGuestPresentation(gm, _root)) return;
            var entity = boss.Entity;
            float displayDefence = Mathf.Clamp(entity.DefenceComponent.MaximumDefence, 0f, BossChallengeState.MaxDisplayDefence);
            entity.DefenceComponent.SetMaximumDefence(displayDefence);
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
            if (Time.unscaledTime < _nextGuestArenaJoinTryAt) return;
            if (arena.BoundsAuthored && (!arena.Contains(player.transform.position) || !HasStandingContact(player)))
            {
                bool joined = false;
                foreach (var pose in snapshot.Players)
                {
                    if (pose.PlayerId != 0 || (pose.Flags & AvatarStateUtil.FlagVisible) == 0) continue;
                    var target = new Vector3(pose.PosX, pose.PosY, player.transform.position.z);
                    if (arena.Contains(target)) joined = CoopWorldQuery.TeleportLocalPlayerSafe(player, target, out _, requireGround: true) && arena.Contains(player.transform.position);
                    break;
                }
                var root = gm.SceneTranslationManager?.CurrentSceneRoot;
                if (!joined && root != null && CoopWorldQuery.HasSceneSpawnPoint(root))
                {
                    var spawn = root.GetSpawnPoint();
                    if (arena.Contains(spawn)) joined = CoopWorldQuery.TeleportLocalPlayerSafe(player, spawn, out _, requireGround: true) && arena.Contains(player.transform.position);
                }
                if (!joined)
                {
                    Rect bounds = arena.WorldRect;
                    for (int y = 0; y < 3 && !joined; y++)
                        for (int x = 0; x < 3 && !joined; x++)
                        {
                            var target = new Vector3(bounds.xMin + bounds.width * (x + 0.5f) / 3f,
                                bounds.yMin + bounds.height * (y + 0.5f) / 3f, player.transform.position.z);
                            joined = CoopWorldQuery.TeleportLocalPlayerSafe(player, target, out _, requireGround: true) &&
                                arena.Contains(player.transform.position) && HasStandingContact(player);
                        }
                }
                if (!joined)
                {
                    _nextGuestArenaJoinTryAt = Time.unscaledTime + 1f;
                    return;
                }
            }
            arena.Activate();
            _guestArenaActive = true;
            _nextGuestArenaJoinTryAt = 0f;
        }

        private static bool HasStandingContact(PlayerStateMachine player)
        {
            var collision = player?.Collision2D;
            if (collision == null) return false;
            try
            {
                var info = collision.CollisionInfo;
                return info.below || info.climbingWall || info.climbingCeil || collision.IsClimb();
            }
            catch (Exception) { return false; }
        }

        private static void UpdatePresentation(BossBlackboard boss, BossChallengeState state)
        {
            var animator = boss.CustomAnimator;
            if (animator != null && state.AnimationSequence != 0)
            {
                bool newPlayback = state.AnimationSequence != _presentedState.AnimationSequence ||
                    state.AnimationClipKey != _presentedState.AnimationClipKey;
                CustomAnimationClip clip = state.AnimationClipKey != 0 ? ResolveClip(animator, state.AnimationClipKey) : null;
                if (newPlayback && clip != null) animator.PlayClipDirect(clip);
                else if (newPlayback && state.Animation != 0) animator.Play(state.Animation);
                if (state.AnimationSpeed != _presentedState.AnimationSpeed) animator.speed = state.AnimationSpeed;
                if (clip != null && (newPlayback || state.AnimationProgress != _presentedState.AnimationProgress))
                    animator.SeekFrame(Mathf.RoundToInt(state.AnimationProgress * Math.Max(0, clip.FrameCount - 1)));
                if (state.AnimationStopped) animator.Stop();
            }
            else if (animator != null && state.Animation != 0 && state.Animation != _presentedState.Animation)
            {
                animator.speed = state.AnimationSpeed;
                animator.Play(state.Animation);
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
            if (state.Health != _presentedState.Health || state.MaxHealth != _presentedState.MaxHealth ||
                state.Has(BossChallengeFlags.MechanismHealth) != _presentedState.Has(BossChallengeFlags.MechanismHealth))
            {
                if (state.Has(BossChallengeFlags.MechanismHealth)) _guestHud.SetHpOverride(state.Health, state.MaxHealth);
                else
                {
                    _guestHud.ClearHpOverride();
                    boss.Entity.StatComponent.SetBaseStat(StatType.MaxHealth, state.MaxHealth);
                    boss.Entity.Health = state.Health;
                    _guestHud.NotifyHpChanged();
                }
            }
            ApplyMusicSteps(boss, state.MusicStep);
            float maxDefence = ClampGuestDefence(boss, state.MaxDefence);
            float defence = Mathf.Min(state.Defence, maxDefence);
            if (defence != _presentedState.Defence || maxDefence != _presentedState.MaxDefence)
            {
                boss.Entity.DefenceComponent.SetMaximumDefence(maxDefence);
                boss.Entity.DefenceComponent.Defence = defence;
                _guestHud.NotifyDefenceChanged();
            }
        }

        private static float ClampGuestDefence(BossBlackboard boss, float hostMaximum)
        {
            float localMaximum = Mathf.Max(boss.Profile != null ? boss.Profile.MaxDefence : 0f,
                boss.Entity?.DefenceComponent?.MaximumDefence ?? 0f);
            float allowed = Mathf.Clamp(localMaximum, 0f, BossChallengeState.MaxDisplayDefence);
            return Mathf.Min(hostMaximum, allowed);
        }

        private static CustomAnimationClip ResolveClip(CustomAnimator animator, uint key)
        {
            if (_guestClips.TryGetValue(key, out var cached) && cached != null) return cached;
            if (_missingGuestClips.Contains(key)) return null;
            var states = animator.Controller != null ? animator.Controller.states : null;
            if (states != null)
                for (int i = 0; i < states.Length; i++)
                {
                    var clips = states[i].clips;
                    if (clips == null) continue;
                    for (int j = 0; j < clips.Length; j++)
                    {
                        var clip = clips[j].clip;
                        if (clip != null && AnimationClipKey(clip) == key) return _guestClips[key] = clip;
                    }
                }
            _availableClips.Clear();
            _availableClips.AddRange(UnityEngine.Resources.FindObjectsOfTypeAll<CustomAnimationClip>());
            for (int i = 0; i < _availableClips.Count; i++)
            {
                var clip = _availableClips[i];
                if (clip != null && AnimationClipKey(clip) == key) return _guestClips[key] = clip;
            }
            _missingGuestClips.Add(key);
            return null;
        }

        private static uint AnimationClipKey(CustomAnimationClip clip)
        {
            if (clip == null) return 0;
            uint key = Crc32.ComputeUtf8(clip.name);
            return key == 0 ? 1u : key;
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
            RespawnLocalPlayer();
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
            _guestResultActive = false;
            _nextGuestArenaJoinTryAt = 0f;
            _guestState = _presentedState = default;
            _guestPreparedRoot = null;
            _guestClips.Clear();
            _missingGuestClips.Clear();
            _root = null;
            _stage = null;
            _boss = null;
            _doors = Array.Empty<Door>();
        }

        public static void RespawnLocalPlayer()
        {
            var gm = Singleton<GameManager>.Instance;
            var player = gm?.PlayerStateMachine;
            if (player == null || player.CurrentStateType != PlayerStateType.Dead) return;
            player.PlayerRunTimeData.ResetAllSkillCooldowns();
            if (!player.TryReviveFromBossKill()) return;
            var root = gm.SceneTranslationManager.CurrentSceneRoot;
            if (!TryGetStage(root, out _, out var boss)) return;

            if (_guestResultActive || _guestState.Has(BossChallengeFlags.Defeated) || (boss.Entity.IsDead && !boss.IsDeathDeferred))
            {
                RespawnAtResultPoint(root, player);
                return;
            }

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

        public static bool RecoverGuestEntryPlayer(GameManager gm)
        {
            if (!IsGuestSave || gm == null) return false;
            var player = gm.PlayerStateMachine;
            if (player == null || player.Entity == null || !player.isActiveAndEnabled) return false;
            if (player.CurrentStateType == PlayerStateType.Dead || player.Entity.IsDead)
            {
                if (!player.TryReviveFromBossKill()) return false;
            }
            var root = gm.SceneTranslationManager?.CurrentSceneRoot;
            if (root == null || !BossChallengeRound.IsScene(root.SceneName) || !TryGetStage(root, out _, out _)) return false;
            if (CoopWorldQuery.HasSceneSpawnPoint(root) &&
                CoopWorldQuery.TeleportLocalPlayerSafe(player, root.GetSpawnPoint(), out _, requireGround: true) && HasStandingContact(player)) return true;
            return CoopWorldQuery.TeleportLocalPlayerSafe(player, player.transform.position, out _, requireGround: true) && HasStandingContact(player);
        }

        private static void RespawnAtResultPoint(SceneRoot root, PlayerStateMachine player)
        {
            BossChallengeTimer[] timers = root.GetComponentsInChildren<BossChallengeTimer>(true);
            if (timers.Length > 0)
            {
                var target = timers[0].transform.position;
                if (CoopWorldQuery.TeleportLocalPlayerSafe(player, target, out _, requireGround: true)) return;
            }
            if (CoopWorldQuery.HasSceneSpawnPoint(root) &&
                CoopWorldQuery.TeleportLocalPlayerSafe(player, root.GetSpawnPoint(), out _, requireGround: true)) return;
            CoopWorldQuery.TeleportLocalPlayerSafe(player, player.transform.position, out _, requireGround: true);
        }
    }
}
