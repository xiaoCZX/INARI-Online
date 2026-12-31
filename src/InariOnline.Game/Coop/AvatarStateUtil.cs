using System;
using System.Text;
using DHUtil.Player.Animation;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Game.Coop
{
    /// <summary>角色姿态/场景哈希采集工具：房主快照、客人 AvatarState 上报、双端镜像/代理共用同一套编码。</summary>
    public static class AvatarStateUtil
    {
        public const byte FlagVisible = 1;
        public const byte FlagInBossFight = 2; // 客人本机正在 BOSS 战场地中（本地世界自行判定，随姿态上报给房主用于召集/前往BOSS战）
        public const byte FlagDead = 4;        // 死亡动画或联机复活等待

        public const string PersistableSceneName = "PersistableGameScene";

        public static bool IsValidGameplaySceneName(string name) => ProtocolValidation.IsSceneName(name);

        public static bool CanLoadGameplayScene(string name)
        {
            if (!IsValidGameplaySceneName(name)) return false;
            var gm = Singleton<GameManager>.Instance;
            var menu = gm?.GameSettingManager?.MainMenuScene;
            return (menu == null || !string.Equals(name, menu.SceneReference.Name, StringComparison.OrdinalIgnoreCase)) &&
                Application.CanStreamedLevelBeLoaded(name);
        }

        /// <summary>
        /// 当前实际关卡场景名：依次取 CurrentGameSequenceManager 的 SceneRoot（最可靠，新存档开局/剧情 CG 期间
        /// OutGameData.CurrentSceneName 可能为空而 ActiveScene 仍是 PersistableGameScene）、SceneTranslationManager 的
        /// CurrentSceneRoot、OutGameData.CurrentSceneName、ActiveScene；忽略持久化引导场景 PersistableGameScene。
        /// </summary>
        public static string GetCurrentSceneName(GameManager gm)
        {
            if (gm == null) return string.Empty;
            try
            {
                var seq = gm.CurrentGameSequenceManager;
                if (seq != null && seq.CurrentSceneRoot != null)
                {
                    string n = seq.CurrentSceneRoot.SceneName;
                    if (IsValidGameplaySceneName(n)) return n;
                }
            }
            catch (Exception) { }
            try
            {
                var stm = gm.SceneTranslationManager;
                if (stm != null && stm.CurrentSceneRoot != null)
                {
                    string n = stm.CurrentSceneRoot.SceneName;
                    if (IsValidGameplaySceneName(n)) return n;
                }
            }
            catch (Exception) { }
            try
            {
                if (gm.DataManager != null && gm.DataManager.OutGameData != null)
                {
                    string s = gm.DataManager.OutGameData.CurrentSceneName;
                    if (IsValidGameplaySceneName(s)) return s;
                }
            }
            catch (Exception) { }
            try
            {
                var active = SceneManager.GetActiveScene();
                if (active.IsValid() && IsValidGameplaySceneName(active.name)) return active.name ?? string.Empty;
            }
            catch (Exception) { }
            return string.Empty;
        }

        public static uint HashScene(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0u;
            var bytes = Encoding.UTF8.GetBytes(name);
            return Crc32.Compute(bytes, 0, bytes.Length);
        }

        internal static bool TryGetActiveGameplayScene(GameManager gm, out SceneRoot root)
        {
            root = null;
            try
            {
                var scenes = gm?.SceneTranslationManager;
                return gm != null && gm.PlayMode == PlayMode.GameMode && scenes != null &&
                       !scenes.IsTransitionInProgress && !scenes.IsWorldSuspended &&
                       RespawnCheckpointObjects.TryGetActiveScene(gm, out root);
            }
            catch (Exception) { return false; }
        }

        /// <summary>本地活动关卡的场景哈希，关卡不可用时返回 0。</summary>
        public static uint GetLocalSceneHash(GameManager gm) =>
            TryGetActiveGameplayScene(gm, out var root) ? HashScene(root.SceneName) : 0u;

        internal static uint GetVisibleSceneHash(GameManager gm)
        {
            if (!TryGetActiveGameplayScene(gm, out var root) ||
                gm.PlayerStateMachine == null || !gm.PlayerStateMachine.gameObject.activeInHierarchy) return 0u;
            var menu = gm.GameSettingManager?.MainMenuScene;
            if ((menu != null && SceneManager.GetSceneByName(menu.SceneReference.Name).isLoaded) ||
                CoopWorldQuery.IsLocalCutsceneActive()) return 0u;
            return HashScene(root.SceneName);
        }

        /// <summary>复刻 PlayerClimbState 的动画子状态判定（与 PlayerSnapshot.ClimbMode 编码一致）。</summary>
        public static byte ComputeClimbMode(PlayerStateMachine machine)
        {
            try
            {
                var col = machine != null ? machine.Collision2D : null;
                if (col == null) return 4;
                if (col.IsClimbTransitionPending)
                    return col.PendingClimbTransition == PlayerCollision2D.ClimbTransitionKind.CeilToWall ? (byte)8 : (byte)7;
                var ci = col.CollisionInfo;
                Vector3 v = machine.Velocity;
                if (ci.climbingCeil)
                {
                    if ((!ci.right && v.x > 0.05f) || (!ci.left && v.x < -0.05f)) return 6; // CeilingMove
                    return 5; // ClimbCeiling
                }
                if (!ci.above && v.y > 0.05f) return 1;  // ClimbUp
                if (!ci.above && v.y < -0.05f) return 2; // ClimbDown
                if ((ci.right && !ci.bottomRight) || (ci.left && !ci.bottomLeft)) return 3; // ClimbCorner
                return 4; // ClimbIdle
            }
            catch (Exception) { return 4; }
        }

        /// <summary>采集角色姿态（位置/速度/朝向/状态/爬墙子状态）。</summary>
        public static void CapturePose(PlayerStateMachine machine, out float posX, out float posY, out float velX, out float velY,
            out byte facing, out byte state, out byte climbMode)
        {
            posX = 0f; posY = 0f; velX = 0f; velY = 0f; facing = 1; state = 0; climbMode = 0;
            if (machine == null) return;
            Vector3 pos = machine.transform.position;
            posX = pos.x; posY = pos.y;
            try { Vector3 v = machine.Velocity; velX = v.x; velY = v.y; } catch (Exception) { }
            try { facing = (byte)(machine.GetFaceDirection() < 0 ? 0 : 1); } catch (Exception) { }
            try { state = (byte)(int)machine.CurrentStateType; } catch (Exception) { }
            try { if ((PlayerStateType)state == PlayerStateType.Climb) climbMode = ComputeClimbMode(machine); } catch (Exception) { }
        }
    }

    /// <summary>按状态+爬墙子状态驱动只做显示的角色 CustomAnimator（客人端房主镜像、房主端客人代理共用）。</summary>
    public static class AvatarActionUtil
    {
        /// <summary>当前普通攻击连段索引（0..2），用于其他端复现普通攻击挥刀动画。</summary>
        public static ushort CaptureAttackIndex(PlayerStateMachine machine)
        {
            try
            {
                if (machine == null) return 0;
                var st = machine.GetState<PlayerAttackState>(PlayerStateType.Attack);
                if (st != null && st.Pattern is PlayerAttackPattern p) return (ushort)Mathf.Clamp(p.AttackIndex, 0, 15);
            }
            catch (Exception) { }
            return 0;
        }
    }

    public static class PlayerAvatarAnimator
    {
        public static void Apply(CustomAnimator animator, int state, int climbMode, float velY, int actionSeq, ref int lastState, ref int lastClimbMode, ref int lastActionSeq)
        {
            if (animator == null) { lastState = state; return; }
            try
            {
                if ((PlayerStateType)state == PlayerStateType.Climb)
                {
                    int mode = climbMode;
                    if (mode <= 0) mode = velY > 0.15f ? 1 : velY < -0.15f ? 2 : 4;
                    if (state == lastState && mode == lastClimbMode) return;
                    lastState = state;
                    lastClimbMode = mode;
                    switch (mode)
                    {
                        case 1: animator.SetTrigger(AnimationParameter.ClimbUp); break;
                        case 2: animator.SetTrigger(AnimationParameter.ClimbDown); break;
                        case 3: animator.SetTrigger(AnimationParameter.ClimbCorner); break;
                        case 5: animator.SetTrigger(AnimationParameter.ClimbCeiling); break;
                        case 6: animator.SetTrigger(AnimationParameter.CeilingMove); break;
                        case 7: animator.Play(AnimationParameter.WallToCeilChange); break;
                        case 8: animator.Play(AnimationParameter.CeilToWallChange); break;
                        case 4:
                        default: animator.SetTrigger(AnimationParameter.ClimbIdle); break;
                    }
                    return;
                }
                lastClimbMode = -1;
                if (state == lastState && actionSeq == lastActionSeq) return;
                bool sameState = state == lastState;
                lastState = state;
                lastActionSeq = actionSeq;
                if ((PlayerStateType)state == PlayerStateType.Attack)
                {
                    // 普通攻击使用 SetInt(NormalAttack, 连段序号) 驱动动画（不能只 SetTrigger，否则代理/镜像看不到挥刀动作）
                    animator.SetInt(AnimationParameter.NormalAttack, Mathf.Clamp(actionSeq, 0, 2));
                    return;
                }
                if (sameState) return;
                switch ((PlayerStateType)state)
                {
                    case PlayerStateType.Idle: animator.SetTrigger(AnimationParameter.Idle); break;
                    case PlayerStateType.RunReady: animator.SetTrigger(AnimationParameter.RunReady); break;
                    case PlayerStateType.Run: animator.SetTrigger(AnimationParameter.Run); break;
                    case PlayerStateType.RunBraking: animator.SetTrigger(AnimationParameter.RunBreak); break;
                    case PlayerStateType.Jump: animator.SetTrigger(AnimationParameter.Jump); break;
                    case PlayerStateType.AirJump: animator.SetTrigger(AnimationParameter.AirJump); break;
                    case PlayerStateType.Falling: animator.SetTrigger(AnimationParameter.FallLoop); break;
                    case PlayerStateType.Landing: animator.SetTrigger(AnimationParameter.Land); break;
                    case PlayerStateType.Dash: animator.SetTrigger(AnimationParameter.Dash); break;
                    case PlayerStateType.DashAttack: animator.SetTrigger(AnimationParameter.Dash); break;
                    case PlayerStateType.JumpAttack: animator.SetTrigger(AnimationParameter.JumpAttack); break;
                    case PlayerStateType.Throw: animator.SetTrigger(AnimationParameter.ThrowStand); break;
                    case PlayerStateType.ShurikenDash: animator.SetTrigger(AnimationParameter.ShurikenDash); break;
                    case PlayerStateType.LedgeClimb: animator.SetTrigger(AnimationParameter.LedgeClimb); break;
                    case PlayerStateType.Sit: animator.SetTrigger(AnimationParameter.Sit); break;
                    case PlayerStateType.Dead: animator.SetTrigger(AnimationParameter.Dead); break;
                    case PlayerStateType.StaminaDrainAttack: animator.SetTrigger(AnimationParameter.StaminaDrainAttack); break;
                    case PlayerStateType.Assassinate: animator.SetTrigger(AnimationParameter.Assassination); break;
                    case PlayerStateType.Stealth: animator.SetTrigger(AnimationParameter.Idle); break;
                    case PlayerStateType.Spawn: animator.SetTrigger(AnimationParameter.Idle); break;
                }
            }
            catch (Exception) { }
        }

        public static void Reset(ref int lastState, ref int lastClimbMode, ref int lastActionSeq)
        {
            lastState = -1;
            lastClimbMode = -1;
            lastActionSeq = -1;
        }
    }
}
