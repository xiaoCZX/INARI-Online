using System;
using InariOnline.Core.Protocol;
using DHUtil.Player.Animation;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 客人端显示房主角色的“影子视图”：克隆本地主角对象后关闭所有逻辑/物理/输入/相机组件，只保留渲染；
    /// 位置/朝向由房主快照（PlayerId=0）驱动。这样客人也能看到房主操控的角色（名牌/信号/气泡也挂在这个角色上）。
    /// </summary>
    public static class CoopRemotePlayerView
    {
        public static Transform HostTransform { get; private set; }
        public static bool Exists => HostTransform != null;
        public static bool Visible => _visible && HostTransform != null;
        private static GameObject _root;
        private static SpriteRenderer _sprite;
        private static CustomAnimator _customAnimator;
        private static int _lastState = -1;
        private static int _lastClimbMode = -1;
        private static bool _visible = true;

        public static void SetVisible(bool visible)
        {
            _visible = visible;
            try
            {
                if (_root != null && _root.activeSelf != visible) _root.SetActive(visible);
            }
            catch (Exception) { }
        }

        public static void UpdateFromSnapshot(GameManager gm, in PlayerSnapshot host)
        {
            if (gm == null) return;
            if (_root == null) Create(gm, host);
            if (_root == null) return;
            try
            {
                if (_root.activeSelf != true) _root.SetActive(true);
                _visible = true;
                Vector3 target = new Vector3(host.PosX, host.PosY, _root.transform.position.z);
                // 稍微更快地跟随（20Hz 快照），爬墙等停留在窄墙面上的状态才不会明显滞后
                _root.transform.position = Vector3.Lerp(_root.transform.position, target, 0.72f);
                if (_sprite != null) _sprite.flipX = host.Facing == 0;
                ApplyStateAnimation(host);
            }
            catch (Exception) { }
        }

        /// <summary>按房主快照里的 PlayerStateType 触发镜像角色对应的动作/姿态（爬墙、跳跃、冲刺、攻击、投掷、受击等），让客人端能看到特殊状态。</summary>
        private static void ApplyStateAnimation(in PlayerSnapshot host)
        {
            int state = host.State;
            if (_customAnimator == null) { _lastState = state; return; }
            if ((PlayerStateType)state == PlayerStateType.Climb)
            {
                // 爬墙/倒挂：游戏原生 PlayerClimbState 每帧按碰撞与速度切换 ClimbUp/ClimbDown/ClimbCorner/ClimbIdle/
                // ClimbCeiling/CeilingMove 以及墙面⇄天花板过渡动画。镜像用房主快照里的 ClimbMode（子状态）驱动，
                // 只有子状态变化时才触发，静止挂墙=ClimbIdle，倒挂移动=CeilingMove，不再一直循环上爬动画。
                int mode = host.ClimbMode;
                if (mode <= 0)
                {
                    // 兼容未携带 ClimbMode 的快照：至少按速度区分静止/上下爬
                    mode = host.VelY > 0.15f ? 1 : host.VelY < -0.15f ? 2 : 4;
                }
                if (state == _lastState && mode == _lastClimbMode) return;
                _lastState = state;
                _lastClimbMode = mode;
                try
                {
                    switch (mode)
                    {
                        case 1: _customAnimator.SetTrigger(AnimationParameter.ClimbUp); break;
                        case 2: _customAnimator.SetTrigger(AnimationParameter.ClimbDown); break;
                        case 3: _customAnimator.SetTrigger(AnimationParameter.ClimbCorner); break;
                        case 5: _customAnimator.SetTrigger(AnimationParameter.ClimbCeiling); break;
                        case 6: _customAnimator.SetTrigger(AnimationParameter.CeilingMove); break;
                        case 7: _customAnimator.Play(AnimationParameter.WallToCeilChange); break;
                        case 8: _customAnimator.Play(AnimationParameter.CeilToWallChange); break;
                        case 4:
                        default: _customAnimator.SetTrigger(AnimationParameter.ClimbIdle); break;
                    }
                }
                catch (Exception) { }
                return;
            }
            _lastClimbMode = -1;
            if (state == _lastState) return;
            _lastState = state;
            try
            {
                switch ((PlayerStateType)state)
                {
                    case PlayerStateType.Idle: _customAnimator.SetTrigger(AnimationParameter.Idle); break;
                    case PlayerStateType.RunReady: _customAnimator.SetTrigger(AnimationParameter.RunReady); break;
                    case PlayerStateType.Run: _customAnimator.SetTrigger(AnimationParameter.Run); break;
                    case PlayerStateType.RunBraking: _customAnimator.SetTrigger(AnimationParameter.RunBreak); break;
                    case PlayerStateType.Jump: _customAnimator.SetTrigger(AnimationParameter.Jump); break;
                    case PlayerStateType.AirJump: _customAnimator.SetTrigger(AnimationParameter.AirJump); break;
                    case PlayerStateType.Falling: _customAnimator.SetTrigger(AnimationParameter.FallLoop); break;
                    case PlayerStateType.Landing: _customAnimator.SetTrigger(AnimationParameter.Land); break;
                    case PlayerStateType.Dash: _customAnimator.SetTrigger(AnimationParameter.Dash); break;
                    case PlayerStateType.DashAttack: _customAnimator.SetTrigger(AnimationParameter.Dash); break;
                    case PlayerStateType.Attack: _customAnimator.SetTrigger(AnimationParameter.NormalAttack); break;
                    case PlayerStateType.JumpAttack: _customAnimator.SetTrigger(AnimationParameter.JumpAttack); break;
                    case PlayerStateType.Throw: _customAnimator.SetTrigger(AnimationParameter.ThrowStand); break;
                    case PlayerStateType.ShurikenDash: _customAnimator.SetTrigger(AnimationParameter.ShurikenDash); break;
                    case PlayerStateType.LedgeClimb: _customAnimator.SetTrigger(AnimationParameter.LedgeClimb); break;
                    case PlayerStateType.Sit: _customAnimator.SetTrigger(AnimationParameter.Sit); break;
                    case PlayerStateType.Dead: _customAnimator.SetTrigger(AnimationParameter.Dead); break;
                    case PlayerStateType.StaminaDrainAttack: _customAnimator.SetTrigger(AnimationParameter.StaminaDrainAttack); break;
                    case PlayerStateType.Assassinate: _customAnimator.SetTrigger(AnimationParameter.Assassination); break;
                    case PlayerStateType.Stealth: _customAnimator.SetTrigger(AnimationParameter.Idle); break;
                    case PlayerStateType.Spawn: _customAnimator.SetTrigger(AnimationParameter.Idle); break;
                }
            }
            catch (Exception) { }
        }

        private static void Create(GameManager gm, in PlayerSnapshot host)
        {
            try
            {
                var src = gm.PlayerStateMachine;
                if (src == null || src.gameObject == null) return;
                var pos = new Vector3(host.PosX, host.PosY, src.transform.position.z);
                var root = UnityEngine.Object.Instantiate(src.gameObject, pos, src.transform.rotation);
                root.name = "InariOnline_HostView";

                // 关闭全部玩法逻辑/输入/碰撞/物理/相机组件，只保留外观（Animator/SpriteRenderer 等）
                foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    if (mb is PlayerStateMachine || mb is PlayerInputController || mb is PlayerCollision2D)
                    {
                        mb.enabled = false;
                        continue;
                    }
                    string n = mb.GetType().Name;
                    if (n.IndexOf("Cinemachine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0)
                        mb.enabled = false;
                }
                foreach (var rb in root.GetComponentsInChildren<Rigidbody2D>(true))
                {
                    try { rb.simulated = false; rb.bodyType = RigidbodyType2D.Static; } catch (Exception) { }
                }
                foreach (var col in root.GetComponentsInChildren<Collider2D>(true)) col.enabled = false;
                foreach (var cam in root.GetComponentsInChildren<Camera>(true)) cam.enabled = false;
                foreach (var al in root.GetComponentsInChildren<AudioListener>(true)) al.enabled = false;

                _sprite = root.GetComponentInChildren<SpriteRenderer>();
                var machine = root.GetComponent<PlayerStateMachine>();
                _customAnimator = machine != null ? machine.CustomAnimator : null;
                _lastState = -1;
                _lastClimbMode = -1;
                _visible = true;
                _root = root;
                HostTransform = root.transform;
                CoopLog.I("[HostView] 客人端已创建房主角色的显示镜像（只跟随快照移动，不参与本地逻辑）");
            }
            catch (Exception ex)
            {
                CoopLog.W("[HostView] 创建房主角色镜像失败：" + ex.GetType().Name + ": " + ex.Message);
                _root = null;
                HostTransform = null;
            }
        }

        public static void Destroy()
        {
            try { if (_root != null) UnityEngine.Object.Destroy(_root); } catch (Exception) { }
            _root = null;
            HostTransform = null;
            _sprite = null;
            _customAnimator = null;
            _lastState = -1;
            _lastClimbMode = -1;
            _visible = true;
        }
    }
}
