using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>协作攻击同步第一版：客人本地主角进入攻击状态时上报攻击；房主在权威世界对附近敌人/BOSS 结算伤害。</summary>
    public static class CombatSyncRuntime
    {
        public static Action<CombatAttackMsg> OnGuestAttack;
        private static int _lastAttackSeq;
        public static int GuestAttacksSent { get; private set; }
        public static int HostAttacksApplied { get; private set; }

        /// <summary>客人端每帧观察本地主角状态，进入近战攻击状态时生成一次攻击事件。</summary>
        public static void ObserveGuestAttack(PlayerStateMachine machine)
        {
            if (machine == null) return;
            try
            {
                int seq = machine.StateChangeSequence;
                if (seq == _lastAttackSeq) return;
                _lastAttackSeq = seq;
                PlayerStateType st = machine.CurrentStateType;
                if (st != PlayerStateType.Attack && st != PlayerStateType.DashAttack && st != PlayerStateType.JumpAttack && st != PlayerStateType.StaminaDrainAttack && st != PlayerStateType.Throw) return;
                var gm = Singleton<GameManager>.Instance;
                Vector3 pos = machine.transform.position;
                float dmg = 10f;
                try { dmg = machine.Entity.StatComponent.GetFinalStat(StatType.AttackDamage); } catch (Exception) { }
                if (dmg <= 0f) dmg = 10f;
                int facing = 1; try { facing = machine.GetFaceDirection(); } catch (Exception) { }
                GuestAttacksSent++;
                OnGuestAttack?.Invoke(new CombatAttackMsg { X = pos.x, Y = pos.y, Damage = dmg, Facing = (byte)(facing < 0 ? 0 : 1) });
            }
            catch (Exception) { }
        }

        public static void ResetGuestSeq() { _lastAttackSeq = 0; }

        /// <summary>房主端：对攻击点附近最近的敌人/BOSS 结算一次伤害（同一攻击事件只选一个最近目标）。</summary>
        public static void ApplyGuestAttack(byte pid, CombatAttackMsg msg)
        {
            if (msg == null) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                Vector2 p = new Vector2(msg.X, msg.Y);
                float face = msg.Facing == 0 ? -1f : 1f;
                WeaktableCharacterInGameEntity best = null; float bestScore = 4.5f * 4.5f;
                var enemies = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemies.Length; i++)
                {
                    var e = enemies[i]; if (e == null || e.IsDead) continue;
                    Vector2 d = new Vector2(e.transform.position.x - p.x, e.transform.position.y - p.y);
                    if (d.x * face < -0.5f) continue; // 仅命中朝向侧
                    float dist = d.sqrMagnitude; if (dist < bestScore) { bestScore = dist; best = e; }
                }
                var bosses = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bosses.Length; i++)
                {
                    var b = bosses[i]; if (b == null || b.IsDead) continue;
                    Vector2 d = new Vector2(b.transform.position.x - p.x, b.transform.position.y - p.y);
                    if (d.x * face < -0.5f) continue;
                    float dist = d.sqrMagnitude * 0.6f; // BOSS 体积大，适当放宽
                    if (dist < bestScore) { bestScore = dist; best = b; }
                }
                if (best == null) return;
                float dmg = Mathf.Max(1f, msg.Damage);
                var source = gm.PlayerStateMachine != null ? gm.PlayerStateMachine.Entity : null;
                if (source != null) best.RequestDamage(dmg, source); else best.RequestDamage(dmg, null);
                HostAttacksApplied++;
                CoopLog.I($"[Combat] 客人 P{pid} 攻击结算到 {best.name}：伤害 {dmg:0.#}（剩余血量 {best.Health:0.#}）");
            }
            catch (Exception ex) { CoopLog.W("[Combat] 客人攻击结算异常：" + ex.Message); }
        }
    }
}
