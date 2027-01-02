using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Rules
{
    // Wire values match AttackType in the gated game build.
    public enum GuestAttackType : byte
    {
        Dash = 1, CommonAttack = 2, JumpAttack = 3, StrongAttack = 4, ShurikenDashAttack = 5,
        ShurikenHit = 6, ShurikenDash = 7, ShurikenBlow = 9, ProjectileShuriken = 10,
        ExplosiveShuriken = 12, GuidedShuriken = 13, ShardShuriken = 14, StaminaDrainAttack = 15, Assassinate = 16
    }

    public enum KunaiAnchorState { Waiting, Attached, Remove }

    /// <summary>Tracks one player hit per player for a projectile launch, including reflected hit instances.</summary>
    public sealed class LaunchHitLedger
    {
        private readonly HashSet<byte> _players = new HashSet<byte>();
        public uint Generation { get; private set; }

        public uint BeginLaunch()
        {
            Generation = Generation == uint.MaxValue ? 1u : Generation + 1u;
            if (Generation == 0) Generation = 1;
            _players.Clear();
            return Generation;
        }

        public bool HasHit(byte playerId) => _players.Contains(playerId);
        public bool TryRecordHit(byte playerId) => _players.Add(playerId);
    }

    public static class CombatPolicy
    {
        public const int AttackLifetimeMs = 450;
        public const int HurtLifetimeMs = 400;
        public const int FxLifetimeMs = 600;
        public const int PoseLifetimeMs = 350;
        private const int KunaiLaunchLifetimeMs = 15000;
        public const float FxMaxSpeed = 160f;
        public const float FxMaxRange = 48f;
        public const float FxMaxAnchorOffset = 32f;
        public const int MaxKunaiVisualsPerPlayer = 8;
        internal const byte AvatarVisible = 1;
        internal const byte AvatarDead = 4;

        public static KunaiAnchorState GetKunaiAnchorState(bool resolved, bool gone, bool attached, bool waitExpired,
            float distanceSquared)
        {
            if (gone || (!attached && waitExpired)) return KunaiAnchorState.Remove;
            if (resolved && ProtocolValidation.IsFinite(distanceSquared) && (attached || distanceSquared <= 64f))
                return KunaiAnchorState.Attached;
            return attached ? KunaiAnchorState.Remove : KunaiAnchorState.Waiting;
        }

        public static bool IsFresh(uint nowMs, uint sentMs, int lifetimeMs)
        {
            int age = Age(nowMs, sentMs);
            return age >= -125 && age <= lifetimeMs;
        }

        internal static int Age(uint nowMs, uint sentMs) => unchecked((int)(nowMs - sentMs));
        internal static bool IsNewer(uint sequence, uint previous) => Age(sequence, previous) > 0;
        internal static uint Next(ref uint sequence)
        {
            if (++sequence == 0) sequence++;
            return sequence;
        }

        public static bool IsGuestAttackType(byte type) =>
            (type >= (byte)GuestAttackType.Dash && type <= (byte)GuestAttackType.ShurikenDash) ||
            type == (byte)GuestAttackType.ShurikenBlow || type == (byte)GuestAttackType.ProjectileShuriken ||
            (type >= (byte)GuestAttackType.ExplosiveShuriken && type <= (byte)GuestAttackType.Assassinate);

        internal static bool IsPresent(AvatarStateMsg pose, uint scene) => pose != null && scene != 0 &&
            pose.SceneHash == scene && (pose.Flags & (AvatarVisible | AvatarDead)) == AvatarVisible && pose.Hp > 0;

        public static bool AuthorizeAttack(CombatAttackMsg attack, AvatarStateMsg pose, uint scene, float hostAttackPower)
        {
            if (!ProtocolValidation.ValidateAndClampCombatAttack(ref attack) || !IsPresent(pose, scene) ||
                !ProtocolValidation.AllFinite(pose.PosX, pose.PosY, pose.VelX, pose.VelY)) return false;

            var type = (GuestAttackType)attack.AttackType;
            bool ranged = type == GuestAttackType.ProjectileShuriken || type == GuestAttackType.ExplosiveShuriken ||
                type == GuestAttackType.GuidedShuriken || type == GuestAttackType.ShardShuriken || type == GuestAttackType.ShurikenHit;
            bool dash = type == GuestAttackType.Dash || type == GuestAttackType.ShurikenDash || type == GuestAttackType.ShurikenDashAttack;
            bool heavy = type == GuestAttackType.StrongAttack || type == GuestAttackType.StaminaDrainAttack ||
                type == GuestAttackType.ShurikenBlow || type == GuestAttackType.ExplosiveShuriken || type == GuestAttackType.ShurikenDashAttack;

            // Allow one pose interval of movement and collider-center offset. The motion allowance is itself bounded.
            float movementAllowance = Math.Min(3f, (Math.Abs(pose.VelX) + Math.Abs(pose.VelY)) * 0.075f);
            float originLimit = (ranged ? 20f : dash ? 7f : 3.5f) + movementAllowance;
            bool kunaiTeleport = attack.Shape == CombatAttackMsg.KunaiTeleportShape;
            if (!Within(attack.X, attack.Y, pose.PosX, pose.PosY, originLimit) &&
                !(kunaiTeleport && Within(attack.P1, attack.P2, pose.PosX, pose.PosY, originLimit))) return false;

            float power = ProtocolValidation.IsFinite(hostAttackPower) && hostAttackPower > 0f ? hostAttackPower : 10f;
            float damageLimit = type == GuestAttackType.Assassinate ? 120f : heavy ? Math.Min(160f, Math.Max(50f, power * 5f)) :
                Math.Min(90f, Math.Max(24f, power * 3f));
            attack.Damage = Math.Min(attack.Damage, damageLimit);
            if (attack.Shape == 0 || kunaiTeleport) return true;

            float offset = ranged || dash ? 5f : 2.5f;
            float size = ranged || dash ? 12f : 7f;
            float travel = ranged ? 24f : dash ? 10f : 5f;
            attack.P1 = ProtocolValidation.Clamp(attack.P1, -offset, offset);
            attack.P2 = ProtocolValidation.Clamp(attack.P2, -offset, offset);
            switch (attack.Shape)
            {
                case 1:
                case 4:
                    attack.P3 = Math.Min(attack.P3, size);
                    attack.P4 = Math.Min(attack.P4, size);
                    attack.P8 = Math.Min(attack.P8, travel);
                    break;
                case 2:
                    attack.P3 = Math.Min(attack.P3, size * 0.5f);
                    break;
                case 3:
                    attack.P5 = Math.Min(attack.P5, travel);
                    break;
            }
            return true;
        }

        internal static bool IsFxNearPose(ShurikenFxMsg fx, AvatarStateMsg pose) =>
            Within(fx.X, fx.Y, pose.PosX, pose.PosY, fx.Kind == ShurikenFxMsg.Stick ? FxMaxRange + 6f : 6f) ||
            (fx.Kind == ShurikenFxMsg.Dash && Within(fx.EndX, fx.EndY, pose.PosX, pose.PosY, 6f));

        internal static bool MatchesKunaiThrow(CombatAttackMsg attack, ShurikenFxMsg launch)
        {
            if (launch == null || launch.Stamp.SceneHash != attack.Stamp.SceneHash || launch.Stamp.Visit != attack.Stamp.Visit ||
                !IsFresh(attack.Stamp.TimeMs, launch.Stamp.TimeMs, KunaiLaunchLifetimeMs)) return false;
            double angle = launch.Angle * (Math.PI / 180d);
            float dirX = (float)Math.Cos(angle), dirY = (float)Math.Sin(angle);
            float dx = attack.P3 - launch.X, dy = attack.P4 - launch.Y;
            float along = dx * dirX + dy * dirY;
            float across = Math.Abs(dx * dirY - dy * dirX);
            return along >= -2f && along <= launch.Range + 3f && across <= 5f;
        }

        internal static bool Within(float x, float y, float otherX, float otherY, float radius)
        {
            float dx = x - otherX, dy = y - otherY;
            return dx * dx + dy * dy <= radius * radius;
        }
    }

    public sealed class GuestAttackDelivery
    {
        public const int MaxAttempts = 30;
        public int Attempts { get; private set; }
        public bool AttackSent { get; private set; }
        public bool CanAttempt => !AttackSent && Attempts < MaxAttempts;

        public bool TrySend(Func<bool> send)
        {
            if (!CanAttempt || send == null) return false;
            Attempts++;
            AttackSent = send();
            return AttackSent;
        }

        public void Reset()
        {
            Attempts = 0;
            AttackSent = false;
        }
    }

    internal sealed class CombatAttackRate
    {
        private uint _sequence, _frame, _time;
        private int _frameCount;
        private float _tokens = 8f;

        public bool TryTake(CombatAttackMsg msg, uint now)
        {
            if (_sequence != 0 && (!CombatPolicy.IsNewer(msg.Stamp.Sequence, _sequence) ||
                (msg.Frame != _frame && !CombatPolicy.IsNewer(msg.Frame, _frame)))) return false;
            _sequence = msg.Stamp.Sequence;
            if (msg.Frame != _frame)
            {
                _frame = msg.Frame;
                _frameCount = 0;
            }
            if (_frameCount >= 4) return false;

            _tokens = Math.Min(8f, _tokens + Math.Max(0, CombatPolicy.Age(now, _time)) * 0.012f);
            _time = now;
            if (_tokens < 1f) return false;
            _tokens--;
            _frameCount++;
            return true;
        }
    }
}
