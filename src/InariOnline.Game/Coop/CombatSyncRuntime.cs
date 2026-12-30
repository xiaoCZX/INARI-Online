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
    /// 1) 客人 → 房主：客人本地主角的原生攻击命中框（Inari.Hit）进入有效判定窗口时，把命中框形状/伤害/攻击类型上报房主，
    ///    房主在权威世界用同一形状判定敌人/BOSS 受击框并结算伤害（支持原生判定盒/多段连击/冲刺/苦无冲刺/爆炸等）；
    ///    普通投掷苦无暂用状态近似范围兜底。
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

        public const byte ShapeStateBox = 0;
        public const byte ShapeBox = 1;
        public const byte ShapeCircle = 2;
        public const byte ShapeRaycast = 3;
        public const byte ShapeBoxCast = 4;

        private sealed class HitInstanceState
        {
            public int Generation = -1;
            public int ActiveFrame = -1;
            public bool AttackSent;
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

        /// <summary>由 HitInstance.Tick 后置补丁调用：房主端检测怪物命中客人；客人端抓取本地主角原生攻击框并上报。</summary>
        public static void OnHitInstanceTick(HitInstance inst)
        {
            if (inst == null) return;
            try
            {
                if (OnHostSendHurt != null)
                {
                    OnHostHitInstanceTick(inst);
                    return;
                }
                if (OnGuestAttack != null)
                {
                    OnGuestHitInstanceTick(inst);
                }
            }
            catch (Exception ex) { CoopLog.W("[Combat] 命中框同步异常：" + ex.Message); }
        }

        // ------------------------------------------------------------------ 房主端：怪物/BOSS → 客人

        private static void OnHostHitInstanceTick(HitInstance inst)
        {
            var state = GetState(inst);
            if (state.Generation != inst.Generation)
            {
                state.Generation = inst.Generation;
                state.ActiveFrame = -1;
                state.AttackSent = false;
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

        // ------------------------------------------------------------------ 客人端：本地原生攻击框 → 房主

        private static void OnGuestHitInstanceTick(HitInstance inst)
        {
            var state = GetState(inst);
            if (state.Generation != inst.Generation)
            {
                state.Generation = inst.Generation;
                state.ActiveFrame = -1;
                state.AttackSent = false;
                state.HitPlayers.Clear();
            }
            if (state.AttackSent) return;
            if (state.ActiveFrame != Time.frameCount) return;

            var gm = Singleton<GameManager>.Instance;
            if (gm == null || gm.PlayMode != PlayMode.GameMode || gm.PlayerStateMachine == null) return;
            var localEntity = gm.PlayerStateMachine.Entity;
            if (localEntity == null || inst.Source == null || inst.Source != localEntity) return;
            // 只转发真正的攻击判定框（Box/Circle/Ray/BoxCast/MultiBox）；忽略投射物 TriggerSink/SingleTarget 判定器，
            // 否则远处同步的纯视觉苦无（Source 也挂在本地主角上）会被误当成玩家攻击转发给房主。
            if (!(inst.Lifetime?.Detector is IHitShapeQuery)) return;

            state.AttackSent = true;
            if (!TryBuildNativeAttack(inst, gm.PlayerStateMachine, out var msg)) return;
            GuestAttacksSent++;
            OnGuestAttack.Invoke(msg);
        }

        private static bool TryBuildNativeAttack(HitInstance inst, PlayerStateMachine machine, out CombatAttackMsg msg)
        {
            msg = null;
            try
            {
                float dmg = 0f;
                AttackType at = AttackType.CommonAttack;
                if (inst.SenderTemplate != null)
                {
                    try { dmg = inst.SenderTemplate.DamageProfile.GetDamage(0); } catch (Exception) { }
                    if (inst.SenderTemplate.AttackType != AttackType.None) at = inst.SenderTemplate.AttackType;
                }
                if (dmg <= 0f)
                {
                    try { dmg = machine.Entity.StatComponent.GetFinalStat(StatType.AttackDamage); } catch (Exception) { }
                }
                if (dmg <= 0f) dmg = 10f;

                Vector2 origin = inst.GetOriginPosition();
                byte facing = inst.FaceDirection < 0f ? (byte)0 : (byte)1;
                msg = new CombatAttackMsg
                {
                    Shape = ShapeStateBox,
                    X = origin.x, Y = origin.y, Damage = dmg,
                    Facing = facing, AttackType = (byte)at
                };

                var det = inst.Lifetime?.Detector;
                if (det is BoxOverlapDetector box)
                {
                    msg.Shape = ShapeBox;
                    msg.P1 = box.LocalOffset.x; msg.P2 = box.LocalOffset.y;
                    msg.P3 = box.Size.x; msg.P4 = box.Size.y; msg.P5 = box.Angle;
                }
                else if (det is CircleOverlapDetector circle)
                {
                    msg.Shape = ShapeCircle;
                    msg.P1 = circle.LocalOffset.x; msg.P2 = circle.LocalOffset.y; msg.P3 = circle.Radius;
                }
                else if (det is RaycastDetector ray)
                {
                    msg.Shape = ShapeRaycast;
                    msg.P1 = ray.LocalOffset.x; msg.P2 = ray.LocalOffset.y;
                    msg.P3 = ray.LocalDirection.x; msg.P4 = ray.LocalDirection.y; msg.P5 = ray.Distance;
                }
                else if (det is BoxCastDetector bc)
                {
                    msg.Shape = ShapeBoxCast;
                    msg.P1 = bc.LocalOffset.x; msg.P2 = bc.LocalOffset.y;
                    msg.P3 = bc.Size.x; msg.P4 = bc.Size.y; msg.P5 = bc.Angle;
                    msg.P6 = bc.LocalDirection.x; msg.P7 = bc.LocalDirection.y; msg.P8 = bc.Distance;
                }
                // 其它判定器（MultiBox 等）退化为按主角当前状态估算范围
                return true;
            }
            catch (Exception) { msg = null; return false; }
        }

        private static AttackType MapAttackType(PlayerStateType st)
        {
            switch (st)
            {
                case PlayerStateType.Throw: return AttackType.ProjectileShuriken;
                default: return AttackType.CommonAttack;
            }
        }

        /// <summary>
        /// 客人端每帧观察本地主角状态：目前仅用于“投掷苦无”兜底（飞行投射物无本地傀儡碰撞，
        /// 用朝向侧近似范围上报房主；近战/冲刺/苦无冲刺等由原生 HitInstance 命中框精确上报）。
        /// </summary>
        public static void ObserveGuestAttack(PlayerStateMachine machine)
        {
            if (machine == null) return;
            try
            {
                int seq = machine.StateChangeSequence;
                if (seq == _lastAttackSeq) return;
                _lastAttackSeq = seq;
                PlayerStateType st = machine.CurrentStateType;
                if (st != PlayerStateType.Throw) return;
                Vector3 pos = machine.transform.position;
                float dmg = 10f;
                try { dmg = machine.Entity.StatComponent.GetFinalStat(StatType.AttackDamage); } catch (Exception) { }
                if (dmg <= 0f) dmg = 10f;
                int facing = 1; try { facing = machine.GetFaceDirection(); } catch (Exception) { }
                GuestAttacksSent++;
                OnGuestAttack?.Invoke(new CombatAttackMsg
                {
                    Shape = ShapeStateBox,
                    X = pos.x, Y = pos.y, Damage = dmg,
                    Facing = (byte)(facing < 0 ? 0 : 1),
                    AttackType = (byte)MapAttackType(st)
                });
            }
            catch (Exception) { }
        }

        public static void ResetGuestSeq() { _lastAttackSeq = 0; }

        // ------------------------------------------------------------------ 房主端：客人攻击形状 → 敌人/BOSS 结算

        private static void GetStateAttackBox(AttackType at, out float range, out float halfHeight)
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

        private static bool ShapeOverlaps(CombatAttackMsg msg, float face, Vector2 min, Vector2 max)
        {
            switch (msg.Shape)
            {
                case ShapeBox:
                {
                    Vector2 c = new Vector2(msg.X + msg.P1 * face, msg.Y + msg.P2);
                    return HitShapeMath.BoxOverlapsAabb(c, new Vector2(msg.P3, msg.P4), msg.P5, min, max);
                }
                case ShapeCircle:
                {
                    Vector2 c = new Vector2(msg.X + msg.P1 * face, msg.Y + msg.P2);
                    return HitShapeMath.CircleOverlapsAabb(c, msg.P3, min, max);
                }
                case ShapeRaycast:
                {
                    Vector2 o = new Vector2(msg.X + msg.P1 * face, msg.Y + msg.P2);
                    Vector2 d = new Vector2(msg.P3 * face, msg.P4);
                    if (d.sqrMagnitude < 1e-8f) return false;
                    return HitShapeMath.SegmentIntersectsAabb(o, d.normalized, msg.P5, min, max, out _);
                }
                case ShapeBoxCast:
                {
                    Vector2 o = new Vector2(msg.X + msg.P1 * face, msg.Y + msg.P2);
                    Vector2 d = new Vector2(msg.P6 * face, msg.P7);
                    if (d.sqrMagnitude < 1e-8f) return false;
                    float rad = msg.P5 * (Mathf.PI / 180f);
                    float cs = Mathf.Abs(Mathf.Cos(rad)), sn = Mathf.Abs(Mathf.Sin(rad));
                    Vector2 half = new Vector2(Mathf.Abs(msg.P3), Mathf.Abs(msg.P4)) * 0.5f;
                    Vector2 ext = new Vector2(half.x * cs + half.y * sn, half.x * sn + half.y * cs);
                    return HitShapeMath.SegmentIntersectsAabb(o, d.normalized, msg.P8, min - ext, max + ext, out _);
                }
                default:
                    return false;
            }
        }

        private static bool TryGetEntityBounds(InGameEntity e, out Vector2 min, out Vector2 max)
        {
            min = default(Vector2);
            max = default(Vector2);
            bool has = false;
            try
            {
                var cols = e.GetComponentsInChildren<Collider2D>();
                for (int i = 0; i < cols.Length; i++)
                {
                    var c = cols[i];
                    if (c == null || !c.enabled) continue;
                    var b = c.bounds;
                    if (b.size.x <= 0.01f || b.size.y <= 0.01f) continue;
                    if (!has)
                    {
                        min = new Vector2(b.min.x, b.min.y);
                        max = new Vector2(b.max.x, b.max.y);
                        has = true;
                    }
                    else
                    {
                        min = Vector2.Min(min, new Vector2(b.min.x, b.min.y));
                        max = Vector2.Max(max, new Vector2(b.max.x, b.max.y));
                    }
                }
            }
            catch (Exception) { has = false; }
            if (has) return true;
            Vector3 p = e != null ? e.transform.position : Vector3.zero;
            min = new Vector2(p.x - 0.5f, p.y - 0.2f);
            max = new Vector2(p.x + 0.5f, p.y + 1.8f);
            return e != null;
        }

        /// <summary>房主端：按客人上报的原生攻击形状（或投掷近似范围）对房主世界敌人/BOSS 结算伤害（每个目标一次）。</summary>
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
                Vector2 p = new Vector2(msg.X, msg.Y);
                float face = msg.Facing == 0 ? -1f : 1f;
                float dmg = Mathf.Max(1f, msg.Damage);
                var source = gm.PlayerStateMachine != null ? gm.PlayerStateMachine.Entity : null;

                float stateRange = 0f, stateHalfH = 0f;
                if (msg.Shape == ShapeStateBox) GetStateAttackBox(at, out stateRange, out stateHalfH);

                int applied = 0;
                var enemies = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemies.Length; i++)
                {
                    var e = enemies[i]; if (e == null || e.IsDead) continue;
                    if (!TryGetEntityBounds(e, out var min, out var max)) continue;
                    if (!MatchesAttack(msg, face, at, stateRange, stateHalfH, p, min, max, 0.8f, 1.6f)) continue;
                    ApplyToEntity(e, dmg, at, source, pid, out bool ok);
                    if (ok) applied++;
                }
                var bosses = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bosses.Length; i++)
                {
                    var b = bosses[i]; if (b == null || b.IsDead) continue;
                    if (!TryGetEntityBounds(b, out var min, out var max)) continue;
                    if (!MatchesAttack(msg, face, at, stateRange, stateHalfH, p, min, max, 1.5f, 2.5f)) continue;
                    ApplyToEntity(b, dmg, at, source, pid, out bool ok);
                    if (ok) applied++;
                }
                if (applied == 0)
                    CoopLog.I($"[Combat] 客人 P{pid} 攻击（{at}，形状 {msg.Shape}）未命中任何存活敌人/BOSS");
            }
            catch (Exception ex) { CoopLog.W("[Combat] 客人攻击结算异常：" + ex.Message); }
        }

        private static bool MatchesAttack(CombatAttackMsg msg, float face, AttackType at, float stateRange, float stateHalfH,
            Vector2 p, Vector2 min, Vector2 max, float bossRangeBonus, float bossHalfBonus)
        {
            if (msg.Shape != ShapeStateBox)
                return ShapeOverlaps(msg, face, min, max);
            // 近似状态框：以敌人中心（优先受击框中心）做朝向侧矩形判定
            Vector2 c = (min + max) * 0.5f;
            Vector2 d = c - p;
            if (d.x * face < -0.5f || d.x * face > stateRange + bossRangeBonus) return false;
            if (Mathf.Abs(d.y) > stateHalfH + bossHalfBonus) return false;
            return true;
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
