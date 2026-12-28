using System;
using System.Reflection;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Input
{
    /// <summary>
    /// 把网络 InputSample 注入到一个“原生输入已断开”的 PlayerInputController（通常属于房主侧的客人克隆角色）。
    /// 不改写 PlayerInputController 源码：通过反射调用它自己的 Handle* 私有处理器（这些处理器会调用 OnInputAction，
    /// 进而驱动原生的 PlayerStateMachine 状态切换），移动/跳跃等属性通过属性 setter 写入。
    /// 调用前必须已执行 DisconnectFromGlobalInput(controller)（手动调用一次私有 OnDisable，解除对全局 InputManager 的订阅）。
    /// </summary>
    public sealed class RemoteInputApplier
    {
        private static readonly BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private readonly PlayerInputController _c;
        private readonly PropertyInfo _pInputX, _pInputY, _pJumpPressed, _pStealthPressed, _pStaminaDrainPressed, _pIsLeftStickMoving;
        private readonly MethodInfo _mMoveX, _mJumpPerformed, _mJumpCanceled, _mAttack, _mThrow, _mDash, _mDashAttack, _mStealthPerformed, _mStealthCanceled,
            _mStaminaPerformed, _mStaminaCanceled, _mSkill1, _mSkill2, _mShurikenMove, _mShurikenBlow, _mInteractive;

        private ushort _prevButtons;
        private float _prevMoveX = float.NaN;
        private float _prevMoveY = float.NaN;
        public long SamplesApplied { get; private set; }

        public RemoteInputApplier(PlayerInputController controller)
        {
            _c = controller ?? throw new ArgumentNullException(nameof(controller));
            var t = typeof(PlayerInputController);
            _pInputX = t.GetProperty("InputX", Flags);
            _pInputY = t.GetProperty("InputY", Flags);
            _pJumpPressed = t.GetProperty("JumpPressed", Flags);
            _pStealthPressed = t.GetProperty("StealthPressed", Flags);
            _pStaminaDrainPressed = t.GetProperty("StaminaDrainPressed", Flags);
            _pIsLeftStickMoving = t.GetProperty("IsLeftStickMoving", Flags);
            _mMoveX = t.GetMethod("HandleKeyboardMoveX", Flags);
            _mJumpPerformed = t.GetMethod("HandleJumpPerformed", Flags);
            _mJumpCanceled = t.GetMethod("HandleJumpCanceled", Flags);
            _mAttack = t.GetMethod("HandleAttackPerformed", Flags);
            _mThrow = t.GetMethod("HandleThrowPerformed", Flags);
            _mDash = t.GetMethod("HandleDashPerformed", Flags);
            _mDashAttack = t.GetMethod("HandleDashAttackPerformed", Flags);
            _mStealthPerformed = t.GetMethod("HandleStealthPerformed", Flags);
            _mStealthCanceled = t.GetMethod("HandleStealthCanceled", Flags);
            _mStaminaPerformed = t.GetMethod("HandleStaminaDrainAttackPerformed", Flags);
            _mStaminaCanceled = t.GetMethod("HandleStaminaDrainAttackCanceled", Flags);
            _mSkill1 = t.GetMethod("HandleSkillSlot1Performed", Flags);
            _mSkill2 = t.GetMethod("HandleSkillSlot2Performed", Flags);
            _mShurikenMove = t.GetMethod("HandleShurikenMovePerformed", Flags);
            _mShurikenBlow = t.GetMethod("HandleShurikenBlowPerformed", Flags);
            _mInteractive = t.GetMethod("HandleInteractivePerformed", Flags);
            if (_pInputX == null || _pInputY == null || _pJumpPressed == null || _mMoveX == null || _mJumpPerformed == null || _mJumpCanceled == null)
            {
                throw new MissingMemberException("PlayerInputController 结构与预期不符（游戏更新？）");
            }
        }

        /// <summary>解除克隆角色输入控制器对全局 InputManager 的订阅（调用其私有 OnDisable；幂等安全）。</summary>
        public static bool DisconnectFromGlobalInput(PlayerInputController controller)
        {
            if (controller == null) return false;
            try
            {
                var m = typeof(PlayerInputController).GetMethod("OnDisable", Flags);
                if (m == null) return false;
                m.Invoke(controller, null);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Apply(in InputSample sample)
        {
            if (_c == null) return;
            float mx = Mathf.Clamp(sample.MoveX / 32767f, -1f, 1f);
            float my = Mathf.Clamp(sample.MoveY / 32767f, -1f, 1f);

            // 移动：X 变化时走原生的 HandleKeyboardMoveX（它会同步 lastInputX 并触发 KeyType.Move）
            if (float.IsNaN(_prevMoveX) || Mathf.Abs(mx - _prevMoveX) > 0.001f)
            {
                _mMoveX.Invoke(_c, new object[] { mx, Mathf.Abs(mx) > 0.01f });
                _prevMoveX = mx;
            }
            if (float.IsNaN(_prevMoveY) || Mathf.Abs(my - _prevMoveY) > 0.001f)
            {
                _pInputY?.SetValue(_c, my, null);
                _pIsLeftStickMoving?.SetValue(_c, Mathf.Abs(mx) > 0.01f || Mathf.Abs(my) > 0.01f, null);
                _prevMoveY = my;
            }

            ushort prev = _prevButtons;
            ushort cur = sample.Buttons;

            // 跳跃：按住/释放
            bool jumpNow = (cur & InputButtons.Jump) != 0;
            bool jumpPrev = (prev & InputButtons.Jump) != 0;
            if (jumpNow != jumpPrev)
            {
                _pJumpPressed?.SetValue(_c, jumpNow, null);
                (jumpNow ? _mJumpPerformed : _mJumpCanceled).Invoke(_c, null);
            }

            // 潜行 / 蓄力：按住/释放
            ApplyHeld(cur, prev, InputButtons.Stealth, _pStealthPressed, _mStealthPerformed, _mStealthCanceled);
            ApplyHeld(cur, prev, InputButtons.StaminaDrain, _pStaminaDrainPressed, _mStaminaPerformed, _mStaminaCanceled);

            // 按下沿触发的一次性动作
            ApplyEdge(cur, prev, InputButtons.Attack, _mAttack);
            ApplyEdge(cur, prev, InputButtons.Throw, _mThrow);
            ApplyEdge(cur, prev, InputButtons.Dash, _mDash);
            ApplyEdge(cur, prev, InputButtons.DashAttack, _mDashAttack);
            ApplyEdge(cur, prev, InputButtons.Teleport, _mShurikenMove);
            ApplyEdge(cur, prev, InputButtons.Special, _mShurikenBlow);
            ApplyEdge(cur, prev, InputButtons.Interact, _mInteractive);
            ApplyEdge(cur, prev, InputButtons.Skill1, _mSkill1);
            ApplyEdge(cur, prev, InputButtons.Skill2, _mSkill2);

            _prevButtons = cur;
            SamplesApplied++;
        }

        private void ApplyHeld(ushort cur, ushort prev, ushort bit, PropertyInfo prop, MethodInfo performed, MethodInfo canceled)
        {
            bool now = (cur & bit) != 0;
            bool was = (prev & bit) != 0;
            if (now == was) return;
            prop?.SetValue(_c, now, null);
            (now ? performed : canceled)?.Invoke(_c, null);
        }

        private void ApplyEdge(ushort cur, ushort prev, ushort bit, MethodInfo handler)
        {
            if ((cur & bit) == 0 || (prev & bit) != 0) return;
            try { handler?.Invoke(_c, null); }
            catch (Exception ex)
            {
                InariOnline.Game.CoopLog.W($"[Input] 调用 {handler?.Name} 异常：{ex.InnerException?.GetType().Name ?? ex.GetType().Name}: {ex.InnerException?.Message ?? ex.Message}");
            }
        }

        public void ResetHeldState()
        {
            _prevButtons = 0;
            _prevMoveX = float.NaN;
            _prevMoveY = float.NaN;
        }
    }
}
