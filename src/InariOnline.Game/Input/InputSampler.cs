using System;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Input
{
    /// <summary>
    /// 把本地玩家的原生输入（PlayerInputController）采样为协议层的 InputSample。
    /// 移动/跳跃/潜行/蓄力是“按住”状态；攻击/投掷/冲刺/技能等是“按下沿”事件（来自 OnInputAction），
    /// 采样后清除，保证一次按下只对应一帧样本。
    /// </summary>
    public sealed class InputSampler : IDisposable
    {
        private readonly PlayerInputController _controller;
        private ushort _pendingEdges;
        private bool _disposed;

        public InputSampler(PlayerInputController controller)
        {
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            _controller.OnInputAction += OnInputAction;
        }

        private void OnInputAction(KeyType key)
        {
            switch (key)
            {
                case KeyType.Attack: _pendingEdges |= InputButtons.Attack; break;
                case KeyType.Throw: _pendingEdges |= InputButtons.Throw; break;
                case KeyType.Dash: _pendingEdges |= InputButtons.Dash; break;
                case KeyType.DashAttack: _pendingEdges |= InputButtons.DashAttack; break;
                case KeyType.ShurikenMove: _pendingEdges |= InputButtons.Teleport; break;
                case KeyType.ShurikenBlow: _pendingEdges |= InputButtons.Special; break;
                case KeyType.Interactive: _pendingEdges |= InputButtons.Interact; break;
                case KeyType.Skill1: _pendingEdges |= InputButtons.Skill1; break;
                case KeyType.Skill2: _pendingEdges |= InputButtons.Skill2; break;
            }
        }

        /// <summary>生成当前帧样本（seq 由调用方赋值）。移动/跳跃等状态为当前值，按键沿只出现一次。</summary>
        public InputSample Sample(ushort seq, ushort clientTick = 0)
        {
            ushort buttons = _pendingEdges;
            _pendingEdges = 0;
            if (_controller.JumpPressed) buttons |= InputButtons.Jump;
            if (_controller.StealthPressed) buttons |= InputButtons.Stealth;
            if (_controller.StaminaDrainPressed) buttons |= InputButtons.StaminaDrain;
            return new InputSample
            {
                Seq = seq,
                MoveX = Quantize(_controller.InputX),
                MoveY = Quantize(_controller.InputY),
                Buttons = buttons
            };
        }

        public static short Quantize(float axis)
        {
            if (float.IsNaN(axis)) return 0;
            return (short)Mathf.RoundToInt(Mathf.Clamp(axis, -1f, 1f) * 32767f);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_controller != null) _controller.OnInputAction -= OnInputAction;
        }
    }
}
