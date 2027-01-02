using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Inari.Hit;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    public static class CombatSyncRuntime
    {
        public static Func<uint, CombatAttackMsg, bool> OnGuestAttack;
        public static Func<byte, uint, PlayerHurtMsg, bool> OnHostSendHurt;
        public static Func<byte, uint, AvatarStateMsg> GetHostCombatPose;
        public static int GuestAttacksSent { get; private set; }
        public static int HostAttacksApplied { get; private set; }
        public static int HostHurtsSent { get; private set; }
        public static int GuestHurtsApplied { get; private set; }

        public const byte ShapeStateBox = 0;
        public const byte ShapeBox = 1;
        public const byte ShapeCircle = 2;
        public const byte ShapeRaycast = 3;
        public const byte ShapeBoxCast = 4;

        private sealed class GuestDamageSender : DamageSender
        {
            public readonly MarkOwner Owner;

            public GuestDamageSender(float damage, PlayerInGameEntity source, MarkOwner owner) : base(damage, source)
            {
                Owner = owner;
            }
        }

        internal static MarkOwner? RemoteOwner(DamageSender sender) => (sender as GuestDamageSender)?.Owner;
        [ThreadStatic] private static DamageSender _resolvingDamage;
        internal static bool IsResolvingGuestAttack => _resolvingDamage is GuestDamageSender;

        internal static DamageSender BeginDamageResolution(DamageSender sender)
        {
            var previous = _resolvingDamage;
            _resolvingDamage = sender;
            return previous;
        }

        internal static void EndDamageResolution(DamageSender previous) => _resolvingDamage = previous;

        private sealed class HitInstanceState
        {
            public int Generation = -1;
            public readonly GuestAttackDelivery AttackDelivery = new GuestAttackDelivery();
            public bool ImpactSent;
            public readonly HashSet<byte> HitPlayers = new HashSet<byte>();
        }

        private static readonly ConditionalWeakTable<HitInstance, HitInstanceState> _hitStates =
            new ConditionalWeakTable<HitInstance, HitInstanceState>();
        private static readonly List<KanaeBomb> _challengeBombs = new List<KanaeBomb>();

        public static void Reset() => _hitStates.Clear();

        public static uint GetLocalScene()
        {
            var gm = Singleton<GameManager>.Instance;
            try
            {
                var scenes = gm != null ? gm.SceneTranslationManager : null;
                if (!CoopRuntime.InSession || gm == null || gm.PlayerStateMachine == null ||
                    (scenes != null && (scenes.IsLoadingScene || scenes.IsTransitionInProgress || scenes.IsWorldSuspended))) return 0;
                var entity = gm.PlayerStateMachine.Entity;
                if (CoopRuntime.Role == CoopNetRole.Guest && (entity == null || entity.IsDead)) return 0;
                return AvatarStateUtil.GetLocalSceneHash(gm);
            }
            catch (Exception) { return 0; }
        }

        public static void OnHitActive(HitInstance inst)
        {
            if (inst == null || (OnHostSendHurt == null && OnGuestAttack == null)) return;
            try
            {
                var state = _hitStates.GetValue(inst, _ => new HitInstanceState());
                if (state.Generation != inst.Generation)
                {
                    state.Generation = inst.Generation;
                    state.AttackDelivery.Reset();
                    state.ImpactSent = false;
                    state.HitPlayers.Clear();
                }
                if (OnHostSendHurt != null)
                    OnHostHitInstanceTick(inst, state);
                else
                    OnGuestHitInstanceTick(inst, state);
            }
            catch (Exception ex) { CoopLog.W("[Combat] 命中框同步异常：" + ex.Message); }
        }

        // ------------------------------------------------------------------ 房主端：怪物/BOSS → 客人

        private static void OnHostHitInstanceTick(HitInstance inst, HitInstanceState state)
        {
            var src = inst.Source;
            if (src == null || src.IsDead) return;
            bool isEnemy = src is EnemyInGameEntity;
            bool isBoss = src is BossInGameEntity;
            if (!isEnemy && !isBoss) return;

            bool challenge = BossChallengeRuntime.IsHostBattle;
            IHitShapeQuery shape = inst.Lifetime?.Detector as IHitShapeQuery;
            Vector2 sweepStart = default, sweepEnd = default, sweepExtent = default;
            if (shape == null && (!challenge || !BossChallengeHazards.TryGetAxeSweep(inst, out sweepStart, out sweepEnd, out sweepExtent))) return;

            var gm = Singleton<GameManager>.Instance;
            if (!AvatarStateUtil.TryGetActiveGameplayScene(gm, out var root) || !EntitySyncRuntime.IsInScene(src, root.gameObject.scene)) return;
            uint hostHash = AvatarStateUtil.HashScene(root.SceneName);

            if (challenge && !state.ImpactSent)
            {
                state.ImpactSent = true;
                BossChallengeHazards.RecordImpact(inst);
            }
            Vector3 srcPos = challenge && (inst.IsRanged || shape == null) ? (Vector3)inst.GetOriginPosition() : src.transform.position;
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
                if (state.HitPlayers.Contains(h.PlayerId)) continue;
                if (challenge && shape == null && BossChallengeHazards.HasAxeHitPlayer(inst, h.PlayerId)) continue;
                var pose = GetHostCombatPose?.Invoke(h.PlayerId, hostHash);
                if (pose == null) continue;
                GetAvatarBounds(pose, out var min, out var max);
                bool overlaps = shape != null ? shape.OverlapsAabb(inst, min, max) :
                    BossChallengeHazards.SweepOverlaps(sweepStart, sweepEnd, sweepExtent, min, max);
                if (!overlaps) continue;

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
                if (!OnHostSendHurt(h.PlayerId, hostHash, msg)) continue;
                state.HitPlayers.Add(h.PlayerId);
                if (challenge && shape == null) BossChallengeHazards.RecordAxeHitPlayer(inst, h.PlayerId);
                HostHurtsSent++;
                if (!challenge) CoopLog.I($"[Combat] 房主怪物 {src.name} 命中客人 P{h.PlayerId}：伤害 {dmg:0.#} 击退 {msg.KnockbackPower:0.#}×{msg.KnockbackDuration:0.##}s 类型={at}");
            }
        }

        internal static void GetAvatarBounds(AvatarStateMsg pose, out Vector2 min, out Vector2 max)
        {
            min = new Vector2(pose.PosX - 0.4f, pose.PosY - 0.2f);
            max = new Vector2(pose.PosX + 0.4f, pose.PosY + 1.9f);
        }

        internal static bool HasLivingChallengeGuest()
        {
            if (!BossChallengeRuntime.IsHostBattle) return false;
            uint scene = GetLocalScene();
            if (scene == 0) return false;
            var clones = PlayerCloneService.Clones;
            for (int i = 0; i < clones.Count; i++)
                if (GetHostCombatPose?.Invoke(clones[i].PlayerId, scene) != null) return true;
            return false;
        }

        /// <summary>客人端：应用房主下发的怪物命中（原生 RequestDamage 流程：扣血、无敌帧、受击硬直、击退、死亡）。</summary>
        public static void ApplyGuestHurt(PlayerHurtMsg msg)
        {
            if (msg == null || CoopRuntime.Role != CoopNetRole.Guest || msg.Stamp.SceneHash == 0 || msg.Stamp.SceneHash != GetLocalScene()) return;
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
                if (!BossChallengeRuntime.IsGuestSave)
                    CoopLog.I($"[Combat] 客人本地受到怪物攻击：伤害 {dmg:0.#} 方向 {(msg.DirectionX < 0 ? "左" : "右")} 来源=({msg.SourceX:0.0},{msg.SourceY:0.0}) 当前血量={SafeHp(machine)}");
            }
            catch (Exception ex) { CoopLog.W("[Combat] 客人应用受击异常：" + ex.Message); }
        }

        private static string SafeHp(PlayerStateMachine machine)
        {
            try { return machine.PlayerRunTimeData.Hp.ToString(); } catch (Exception) { return "?"; }
        }

        // ------------------------------------------------------------------ 客人端：本地原生攻击框 → 房主

        private static void OnGuestHitInstanceTick(HitInstance inst, HitInstanceState state)
        {
            if (!state.AttackDelivery.CanAttempt) return;

            var gm = Singleton<GameManager>.Instance;
            if (gm == null || gm.PlayMode != PlayMode.GameMode || gm.PlayerStateMachine == null) return;
            var localEntity = gm.PlayerStateMachine.Entity;
            if (localEntity == null || localEntity.IsDead || inst.Source != localEntity) return;
            // TriggerSink and SingleTarget are handled by their native action paths.
            if (!(inst.Lifetime?.Detector is IHitShapeQuery)) return;

            state.AttackDelivery.TrySend(() =>
            {
                if (!TryBuildNativeAttack(inst, gm.PlayerStateMachine, out var msg)) return false;
                return SendGuestAttack(msg);
            });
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

        internal static void SendGuestThrow(PlayerStateMachine machine, Vector2 origin, float angle)
        {
            if (machine?.CombatProfile == null) return;
            float radians = angle * Mathf.Deg2Rad;
            SendGuestAttack(new CombatAttackMsg
            {
                Shape = ShapeRaycast, X = origin.x, Y = origin.y, Facing = 1,
                AttackType = (byte)AttackType.ProjectileShuriken, Damage = Mathf.Max(1f, machine.CombatProfile.ShurikenDamage),
                P3 = Mathf.Cos(radians), P4 = Mathf.Sin(radians), P5 = 7f
            });
        }

        internal static void SendGuestKunaiTeleport(PlayerStateMachine machine, Vector2 origin, Vector2 landing, Vector2 impact)
        {
            if (machine?.CombatProfile == null) return;
            SendGuestAttack(new CombatAttackMsg
            {
                Shape = CombatAttackMsg.KunaiTeleportShape, X = origin.x, Y = origin.y, Facing = (byte)(landing.x >= origin.x ? 1 : 0),
                AttackType = (byte)AttackType.ShurikenDash, Damage = Mathf.Max(1f, machine.CombatProfile.ShurikenDashDamage),
                P1 = landing.x, P2 = landing.y, P3 = impact.x, P4 = impact.y
            });
        }

        private static bool SendGuestAttack(CombatAttackMsg msg)
        {
            if (OnGuestAttack == null || CoopRuntime.Role != CoopNetRole.Guest) return false;
            uint scene = GetLocalScene();
            if (scene == 0) return false;
            msg.Frame = unchecked((uint)Time.frameCount);
            bool sent = OnGuestAttack(scene, msg);
            if (sent) GuestAttacksSent++;
            return sent;
        }

        // ------------------------------------------------------------------ 房主端：客人攻击形状 → 敌人/BOSS 结算

        private static void GetStateAttackBox(AttackType at, out float range, out float halfHeight)
        {
            switch (at)
            {
                case AttackType.Dash: range = 3.4f; halfHeight = 1.4f; return;
                case AttackType.ShurikenDash:
                case AttackType.ShurikenDashAttack: range = 4f; halfHeight = 1.8f; return;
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

        public static void ApplyGuestAttack(byte pid, CombatAttackMsg msg)
        {
            if (msg == null || CoopRuntime.Role != CoopNetRole.Host ||
                !AvatarStateUtil.TryGetActiveGameplayScene(Singleton<GameManager>.Instance, out var root) ||
                !CoopEntityBalancePolicy.SameScene(msg.Stamp.SceneHash, AvatarStateUtil.HashScene(root.SceneName))) return;
            try
            {
                var scene = root.gameObject.scene;
                var proxy = PlayerCloneService.Find(pid);
                var source = proxy != null && proxy.IsProxy && proxy.Machine != null ? proxy.Machine.Entity : null;
                var owner = new MarkOwner(new PlayerId(pid), msg.Stamp.Connection);
                if (!CoopRuntime.Players.IsCurrent(owner)) return;
                if (!CoopRuntime.Players.TryResolveOwner(source, out var sourceOwner) || !sourceOwner.Equals(owner)) source = null;
                bool kunaiTeleport = msg.Shape == CombatAttackMsg.KunaiTeleportShape;
                Vector2 impact = new Vector2(msg.P3, msg.P4);
                var targets = UnityEngine.Object.FindObjectsByType<WeaktableCharacterInGameEntity>(FindObjectsSortMode.None);
                WeaktableCharacterInGameEntity kunaiTarget = null;
                float nearest = 1.25f * 1.25f;
                foreach (var target in targets)
                {
                    if (target == null || target.IsDead ||
                        !(target is EnemyInGameEntity || target is BossInGameEntity) || !EntitySyncRuntime.IsInScene(target, scene) ||
                        !TryGetEntityBounds(target, out var min, out var max)) continue;
                    if (kunaiTeleport)
                    {
                        var closest = new Vector2(Mathf.Clamp(impact.x, min.x, max.x), Mathf.Clamp(impact.y, min.y, max.y));
                        float distance = (impact - closest).sqrMagnitude + ((min + max) * 0.5f - impact).sqrMagnitude * 0.0001f;
                        if (distance > nearest) continue;
                        nearest = distance;
                        kunaiTarget = target;
                        continue;
                    }
                    if (MatchesAttack(msg, min, max))
                    {
                        if ((AttackType)msg.AttackType == AttackType.ProjectileShuriken &&
                            (!(target is EnemyInGameEntity candidateEnemy) || candidateEnemy.BuffComponent.CanShurikenHit()))
                            Patches.MarkHookLogic.ApplyGuestMark(target, owner, msg.Facing == 0 ? 180f : 0f);
                        ApplyToEntity(target, msg, source, owner);
                    }
                }
                if (!kunaiTeleport && BossChallengeRuntime.IsHostBattle)
                {
                    BossChallengeHazards.CollectBombs(root, _challengeBombs);
                    foreach (var bomb in _challengeBombs)
                        if (bomb != null && TryGetEntityBounds(bomb, out var min, out var max) && MatchesAttack(msg, min, max))
                            ApplyToEntity(bomb, msg, source, owner);
                    _challengeBombs.Clear();
                }
                if (kunaiTarget == null) return;
                if (kunaiTarget is EnemyInGameEntity enemy && !enemy.BuffComponent.CanShurikenHit()) return;
                Patches.MarkHookLogic.ApplyGuestMark(kunaiTarget, owner, msg.Facing == 0 ? 180f : 0f);
                ApplyToEntity(kunaiTarget, msg, source, owner);
            }
            catch (Exception ex) { CoopLog.W("[Combat] 客人攻击结算异常：" + ex.Message); }
        }

        private static bool MatchesAttack(CombatAttackMsg msg, Vector2 min, Vector2 max)
        {
            float face = msg.Facing == 0 ? -1f : 1f;
            if (msg.Shape != ShapeStateBox)
                return ShapeOverlaps(msg, face, min, max);
            GetStateAttackBox((AttackType)msg.AttackType, out float range, out float halfHeight);
            return HitShapeMath.BoxOverlapsAabb(new Vector2(msg.X + (range - 0.5f) * 0.5f * face, msg.Y),
                new Vector2(range + 0.5f, halfHeight * 2f), 0f, min, max);
        }

        private static void ApplyToEntity(InGameEntity entity, CombatAttackMsg msg, PlayerInGameEntity source, MarkOwner owner)
        {
            float direction = Mathf.Sign(entity.transform.position.x - msg.X);
            var sender = new GuestDamageSender(msg.Damage, source, owner)
            {
                AttackType = (AttackType)msg.AttackType, DirectionX = direction, Angle = direction < 0f ? 180f : 0f,
                HitOrigin = new Vector2(msg.X, msg.Y)
            };
            entity.RequestDamage(sender);
            HostAttacksApplied++;
            if (!BossChallengeRuntime.IsHostBattle)
                CoopLog.I($"[Combat] {owner.Player} 攻击（{sender.AttackType}）命中 {entity.name}，剩余血量 {entity.Health:0.#}");
        }
    }
}
