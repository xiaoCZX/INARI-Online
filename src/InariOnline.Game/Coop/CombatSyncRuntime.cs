using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Inari.Hit;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 协作攻击同步：
    /// 1) 客人 → 房主：客人本地主角进入攻击状态时上报攻击（位置/朝向/伤害/攻击类型），房主在权威世界对攻击范围内的敌人/BOSS 结算伤害；
    /// 2) 房主 → 客人：房主世界中的怪物/BOSS 攻击判定（Inari.Hit 命中框）与客人显示代理的受击框重叠时，向该客人下发受击事件，
    ///    客人本地走原生 PlayerInGameEntity.RequestDamage 流程（扣血/无敌帧/受击/击退/死亡与复活规则）。
    /// </summary>
    public static class CombatSyncRuntime
    {
        public static Action<CombatAttackMsg> OnGuestAttack;
        /// <summary>房主端回调：把受击事件发送给指定客人（由 OnlineRuntime 接到 HostSession.SendControl）。</summary>
        public static Action<byte, PlayerHurtMsg> OnHostSendHurt;
        private static int _lastAttackSeq;
        public static int GuestAttacksSent { get; private set; }
        public static int HostAttacksApplied { get; private set; }
        public static int HostHurtsSent { get; private set; }
        public static int GuestHurtsApplied { get; private set; }

        private sealed class HitInstanceState
        {
            public int Generation = -1;
            public int ActiveFrame = -1;
            public readonly HashSet<byte> HitPlayers = new HashSet<byte>();
        }

        private static readonly ConditionalWeakTable<HitInstance, HitInstanceState> _hitStates =
            new ConditionalWeakTable<HitInstance, HitInstanceState>();

        private static HitInstanceState GetState(HitInstance inst)
        {
            return _hitStates.GetValue(inst, _ => new HitInstanceState());
        }

        /// <summary>由 IHitLifetime.TryTick 补丁调用：记录该命中框在本帧处于激活判定窗口。</summary>
        public static void OnLifetimeTicked(HitInstance inst, bool active)
        {
            if (inst == null || !active) return;
            try { GetState(inst).ActiveFrame = Time.frameCount; }
            catch (Exception) { }
        }

        /// <summary>由 HitInstance.Tick 后置补丁调用（房主端）：敌人/BOSS 的攻击命中框判定是否命中客人显示代理。</summary>
        public static void OnHitInstanceTick(HitInstance inst)
        {
            if (inst == null || OnHostSendHurt == null) return;
            try
            {
                var state = GetState(inst);
                if (state.Generation != inst.Generation)
                {
                    state.Generation = inst.Generation;
                    state.ActiveFrame = -1;
                    state.HitPlayers.Clear();
                }
                if (state.ActiveFrame != Time.frameCount) return; // 本帧不在有效攻击判定窗口

                var src = inst.Source;
                if (src == null || src.IsDead) return;
                bool isEnemy = src is EnemyInGameEntity;
                bool isBoss = src is BossInGameEntity;
                if (!isEnemy && !isBoss) return;

                IHitShapeQuery shape = inst.Lifetime?.Detector as IHitShapeQuery;
                if (shape == null) return;

                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                uint hostHash = AvatarStateUtil.GetLocalSceneHash(gm);
                if (hostHash == 0) return;

                Vector3 srcPos = src.transform.position;
                float dirX = 0f;
                float dmg = 0f;
                KnockbackInfo kb = null;
                AttackType at = AttackType.EnemyAttack;
                if (inst.SenderTemplate != null)
                {
                    try { dmg = inst.SenderTemplate.DamageProfile.GetDamage(0); } catch (Exception) { }
                    try { kb = inst.SenderTemplate.DamageProfile.GetKnockback(0); } catch (Exception) { }
                    at = inst.SenderTemplate.AttackType;
                    dirX = inst.SenderTemplate.DirectionX;
                    if (kb != null && Mathf.Abs(kb.DirectionX) > 0.01f) dirX = kb.DirectionX;
                }
                if (dmg <= 0f && isEnemy)
                {
                    try
                    {
                        var esm = ((EnemyInGameEntity)src).EnemyStateMachine;
                        if (esm != null && esm.AttackInfo != null) dmg = esm.AttackInfo.Damage;
                    }
                    catch (Exception) { }
                }
                if (dmg <= 0f) dmg = 10f;

                var clones = PlayerCloneService.Clones;
                for (int i = 0; i < clones.Count; i++)
                {
                    var h = clones[i];
                    if (h == null || !h.IsProxy || !h.Visible || h.Root == null || !h.HasAvatarState) continue;
                    if (h.SceneHash != hostHash) continue;
                    if (h.LastAvatar != null && h.LastAvatar.Hp <= 0f) continue;
                    if (state.HitPlayers.Contains(h.PlayerId)) continue;
                    if (!TryGetHurtBox(h, out var min, out var max)) continue;
                    if (!shape.OverlapsAabb(inst, min, max)) continue;

                    state.HitPlayers.Add(h.PlayerId);
                    float useDir = Mathf.Abs(dirX) > 0.01f ? Mathf.Sign(dirX) : Mathf.Sign(min.x + max.x - srcPos.x * 2f);
                    if (Mathf.Abs(useDir) < 0.01f) useDir = 1f;
                    var msg = new PlayerHurtMsg
                    {
                        Damage = dmg,
                        KnockbackPower = kb != null ? kb.Power : 0f,
                        KnockbackDuration = kb != null ? kb.Duration : 0f,
                        DirectionX = useDir,
                        AttackType = (byte)at,
                        SourceX = srcPos.x,
                        SourceY = srcPos.y
                    };
                    HostHurtsSent++;
                    OnHostSendHurt.Invoke(h.PlayerId, msg);
                    CoopLog.I($"[Combat] 房主怪物 {src.name} 命中客人 P{h.PlayerId}：伤害 {dmg:0.#} 击退 {msg.KnockbackPower:0.#}×{msg.KnockbackDuration:0.##}s 类型={at}");
                }
            }
            catch (Exception ex) { CoopLog.W("[Combat] 房主怪物命中检测异常：" + ex.Message); }
        }

        private static bool TryGetHurtBox(CloneHandle h, out Vector2 min, out Vector2 max)
        {
            min = default(Vector2);
            max = default(Vector2);
            try
            {
                var root = h.Root;
                if (root == null) return false;
                Vector3 pos = root.transform.position;
                var col = root.GetComponentInChildren<Collider2D>(true);
                if (col != null)
                {
                    var b = col.bounds;
                    if (b.size.x > 0.05f && b.size.y > 0.05f)
                    {
                        min = new Vector2(b.min.x, b.min.y);
                        max = new Vector2(b.max.x, b.max.y);
                        return true;
                    }
                }
                min = new Vector2(pos.x - 0.4f, pos.y - 0.2f);
                max = new Vector2(pos.x + 0.4f, pos.y + 1.9f);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>客人端：应用房主下发的怪物命中（原生 RequestDamage 流程：扣血、无敌帧、受击硬直、击退、死亡）。</summary>
        public static void ApplyGuestHurt(PlayerHurtMsg msg)
        {
            if (msg == null) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayMode != PlayMode.GameMode) return;
                var machine = gm.PlayerStateMachine;
                if (machine == null || machine.Entity == null || machine.Entity.IsDead) return;
                float dmg = Mathf.Max(0.5f, msg.Damage);
                DamageSender sender;
                if (msg.KnockbackPower > 0.01f && msg.KnockbackDuration > 0.01f)
                {
                    var kb = new KnockbackInfo
                    {
                        Power = msg.KnockbackPower,
                        Duration = msg.KnockbackDuration,
                        DirectionX = msg.DirectionX,
                        Curve = AnimationCurve.EaseInOut(0f, 0f, 1f, 1f)
                    };
                    sender = new DamageSender(dmg, kb, null);
                }
                else
                {
                    sender = new DamageSender(dmg, null);
                }
                AttackType at = (AttackType)msg.AttackType;
                if (msg.AttackType == 0) at = AttackType.EnemyAttack;
                sender.AttackType = at;
                sender.DirectionX = msg.DirectionX;
                machine.Entity.RequestDamage(sender);
                GuestHurtsApplied++;
                CoopLog.I($"[Combat] 客人本地受到怪物攻击：伤害 {dmg:0.#} 方向 {(msg.DirectionX < 0 ? "左" : "右")} 来源=({msg.SourceX:0.0},{msg.SourceY:0.0}) 当前血量={SafeHp(machine)}");
            }
            catch (Exception ex) { CoopLog.W("[Combat] 客人应用受击异常：" + ex.Message); }
        }

        private static string SafeHp(PlayerStateMachine machine)
        {
            try { return machine.PlayerRunTimeData.Hp.ToString(); } catch (Exception) { return "?"; }
        }

        private static AttackType MapAttackType(PlayerStateType st)
        {
            switch (st)
            {
                case PlayerStateType.DashAttack: return AttackType.Dash;
                case PlayerStateType.JumpAttack: return AttackType.JumpAttack;
                case PlayerStateType.StaminaDrainAttack: return AttackType.StaminaDrainAttack;
                case PlayerStateType.Throw: return AttackType.ProjectileShuriken;
                default: return AttackType.CommonAttack;
            }
        }

        /// <summary>客人端每帧观察本地主角状态，进入攻击状态时生成一次攻击事件。</summary>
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
                Vector3 pos = machine.transform.position;
                float dmg = 10f;
                try { dmg = machine.Entity.StatComponent.GetFinalStat(StatType.AttackDamage); } catch (Exception) { }
                if (dmg <= 0f) dmg = 10f;
                int facing = 1; try { facing = machine.GetFaceDirection(); } catch (Exception) { }
                AttackType at = MapAttackType(st);
                GuestAttacksSent++;
                OnGuestAttack?.Invoke(new CombatAttackMsg
                {
                    X = pos.x, Y = pos.y, Damage = dmg,
                    Facing = (byte)(facing < 0 ? 0 : 1),
                    AttackType = (byte)at
                });
            }
            catch (Exception) { }
        }

        public static void ResetGuestSeq() { _lastAttackSeq = 0; }

        /// <summary>客人端：把客人的攻击形状换算出范围（客人本地状态 → 房主世界判定框）。</summary>
        private static void GetAttackBox(AttackType at, out float range, out float halfHeight)
        {
            switch (at)
            {
                case AttackType.Dash: range = 3.4f; halfHeight = 1.4f; return;
                case AttackType.JumpAttack: range = 2.6f; halfHeight = 1.8f; return;
                case AttackType.StaminaDrainAttack: range = 2.8f; halfHeight = 1.5f; return;
                case AttackType.ProjectileShuriken:
                case AttackType.ShurikenHit:
                case AttackType.ExplosiveShuriken:
                case AttackType.GuidedShuriken:
                case AttackType.ShardShuriken:
                    range = 7.0f; halfHeight = 1.1f; return;
                case AttackType.CommonAttack:
                case AttackType.StrongAttack: range = 2.5f; halfHeight = 1.5f; return;
                default: range = 2.6f; halfHeight = 1.5f; return;
            }
        }

        /// <summary>房主端：对客人攻击范围内（朝向侧 + 水平射程 + 垂直高度）的敌人/BOSS 结算伤害（可多目标，每个目标一次）。</summary>
        public static void ApplyGuestAttack(byte pid, CombatAttackMsg msg)
        {
            if (msg == null) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                // 场景一致性：客人代理若已存在且处于不同场景，本次攻击不应结算到房主当前世界的敌人
                uint hostHash = AvatarStateUtil.GetLocalSceneHash(gm);
                var proxy = PlayerCloneService.Find(pid);
                if (hostHash != 0 && proxy != null && proxy.IsProxy && proxy.HasAvatarState && proxy.SceneHash != 0 && proxy.SceneHash != hostHash)
                {
                    CoopLog.I($"[Combat] 客人 P{pid} 与房主不在同一场景（客人 0x{proxy.SceneHash:x8} / 房主 0x{hostHash:x8}），忽略本次攻击");
                    return;
                }
                AttackType at = (AttackType)msg.AttackType;
                if (msg.AttackType == 0) at = AttackType.CommonAttack;
                GetAttackBox(at, out float range, out float halfH);
                Vector2 p = new Vector2(msg.X, msg.Y);
                float face = msg.Facing == 0 ? -1f : 1f;
                float dmg = Mathf.Max(1f, msg.Damage);
                var source = gm.PlayerStateMachine != null ? gm.PlayerStateMachine.Entity : null;

                int applied = 0;
                var enemies = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemies.Length; i++)
                {
                    var e = enemies[i]; if (e == null || e.IsDead) continue;
                    Vector2 d = new Vector2(e.transform.position.x - p.x, e.transform.position.y - p.y);
                    if (d.x * face < -0.5f || d.x * face > range) continue;
                    if (Mathf.Abs(d.y) > halfH + 0.8f) continue;
                    ApplyToEntity(e, dmg, at, source, pid, out bool ok);
                    if (ok) applied++;
                }
                var bosses = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bosses.Length; i++)
                {
                    var b = bosses[i]; if (b == null || b.IsDead) continue;
                    Vector2 d = new Vector2(b.transform.position.x - p.x, b.transform.position.y - p.y);
                    float r = range + 1.5f; // BOSS 体积大，适当放宽
                    if (d.x * face < -0.8f || d.x * face > r) continue;
                    if (Mathf.Abs(d.y) > halfH + 1.6f) continue;
                    ApplyToEntity(b, dmg, at, source, pid, out bool ok);
                    if (ok) applied++;
                }
                if (applied == 0)
                    CoopLog.I($"[Combat] 客人 P{pid} 攻击（{at}，范围 {range:0.#}）未命中任何存活敌人/BOSS");
            }
            catch (Exception ex) { CoopLog.W("[Combat] 客人攻击结算异常：" + ex.Message); }
        }

        private static void ApplyToEntity(WeaktableCharacterInGameEntity entity, float dmg, AttackType at, InGameEntity source, byte pid, out bool ok)
        {
            ok = false;
            if (entity == null || entity.IsDead) return;
            var sender = new DamageSender(dmg, source) { AttackType = at };
            entity.RequestDamage(sender);
            HostAttacksApplied++;
            ok = true;
            CoopLog.I($"[Combat] 客人 P{pid} 攻击（{at}）结算到 {entity.name}：伤害 {dmg:0.#}（剩余血量 {entity.Health:0.#}）");
        }
    }
}
