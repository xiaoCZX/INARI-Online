using System;
using InariOnline.Core.Rules;

namespace InariOnline.Core.Protocol
{
    /// <summary>网络输入有限性校验与钳制：拒绝 NaN/Infinity 与超大坐标，防止恶意/异常包污染游戏世界。</summary>
    public static class ProtocolValidation
    {
        public const float MaxCoord = 100000f;
        public const float MaxVelocity = 10000f;
        public const float MaxDamage = 1000000f;

        public static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        public static bool AllFinite(params float[] values)
        {
            if (values == null) return true;
            for (int i = 0; i < values.Length; i++) if (!IsFinite(values[i])) return false;
            return true;
        }

        public static float Clamp(float v, float min, float max) => v < min ? min : (v > max ? max : v);

        public static bool ValidateAndClampAvatar(ref AvatarStateMsg msg)
        {
            if (msg == null) return false;
            if (!AllFinite(msg.PosX, msg.PosY, msg.VelX, msg.VelY)) return false;
            msg.PosX = Clamp(msg.PosX, -MaxCoord, MaxCoord);
            msg.PosY = Clamp(msg.PosY, -MaxCoord, MaxCoord);
            msg.VelX = Clamp(msg.VelX, -MaxVelocity, MaxVelocity);
            msg.VelY = Clamp(msg.VelY, -MaxVelocity, MaxVelocity);
            if (msg.SceneName == null) msg.SceneName = string.Empty;
            return true;
        }

        public static bool ValidateAndClampCombatAttack(ref CombatAttackMsg msg)
        {
            if (!ValidateCombatAttack(msg)) return false;
            if (msg.Shape == 1 || msg.Shape == 4) msg.P5 %= 360f;
            msg.Damage = Clamp(msg.Damage, 0f, MaxDamage);
            return true;
        }

        public static bool ValidateCombatAttack(CombatAttackMsg msg)
        {
            if (msg == null || msg.Shape > CombatAttackMsg.KunaiTeleportShape || msg.Facing > 1 || !CombatPolicy.IsGuestAttackType(msg.AttackType) ||
                !AllFinite(msg.X, msg.Y, msg.Damage, msg.P1, msg.P2, msg.P3, msg.P4, msg.P5, msg.P6, msg.P7, msg.P8) ||
                !InWorld(msg.X, msg.Y) || msg.Damage <= 0f) return false;
            switch (msg.Shape)
            {
                case 1:
                    if (msg.P3 <= 0f || msg.P4 <= 0f) return false;
                    break;
                case 2:
                    if (msg.P3 <= 0f) return false;
                    break;
                case 3:
                    if (!ValidDirection(msg.P3, msg.P4) || msg.P5 <= 0f) return false;
                    break;
                case 4:
                    if (msg.P3 <= 0f || msg.P4 <= 0f || !ValidDirection(msg.P6, msg.P7) || msg.P8 <= 0f) return false;
                    break;
                case CombatAttackMsg.KunaiTeleportShape:
                    if ((GuestAttackType)msg.AttackType != GuestAttackType.ShurikenDash || !InWorld(msg.P1, msg.P2) || !InWorld(msg.P3, msg.P4) ||
                        !CombatPolicy.Within(msg.P1, msg.P2, msg.X, msg.Y, CombatPolicy.FxMaxRange) ||
                        !CombatPolicy.Within(msg.P3, msg.P4, msg.P1, msg.P2, 4f)) return false;
                    break;
            }
            return true;
        }

        private static bool ValidDirection(float x, float y) => Math.Abs(x) <= 2f && Math.Abs(y) <= 2f && x * x + y * y > 0.0001f;

        private static bool InWorld(float x, float y) => Math.Abs(x) <= MaxCoord && Math.Abs(y) <= MaxCoord;

        public static bool ValidateShurikenFx(ShurikenFxMsg msg)
        {
            if (msg == null || msg.Kind > 1 || !AllFinite(msg.X, msg.Y, msg.Angle, msg.Speed, msg.Range, msg.EndX, msg.EndY) ||
                !InWorld(msg.X, msg.Y)) return false;
            if (msg.Kind == 0)
                return Math.Abs(msg.Angle) <= 360f && msg.Speed >= 1f && msg.Speed <= CombatPolicy.FxMaxSpeed &&
                    msg.Range > 0f && msg.Range <= CombatPolicy.FxMaxRange;
            return InWorld(msg.EndX, msg.EndY) && CombatPolicy.Within(msg.X, msg.Y, msg.EndX, msg.EndY, CombatPolicy.FxMaxRange);
        }

        public static bool ValidateAndClampRespawn(ref RespawnActivatedMsg msg)
        {
            if (msg == null) return false;
            if (!AllFinite(msg.X, msg.Y)) return false;
            msg.X = Clamp(msg.X, -MaxCoord, MaxCoord);
            msg.Y = Clamp(msg.Y, -MaxCoord, MaxCoord);
            if (msg.SceneName == null) msg.SceneName = string.Empty;
            return true;
        }

        public static bool IsCheckpointPosition(float x, float y) =>
            IsFinite(x) && IsFinite(y) && Math.Abs(x) <= MaxCoord && Math.Abs(y) <= MaxCoord;

        public static bool ValidateAndClampPlayerHurt(ref PlayerHurtMsg msg)
        {
            if (msg == null || msg.Target == 0 || msg.Target > 3 || msg.AttackType > 17 || msg.Damage <= 0f ||
                !AllFinite(msg.Damage, msg.KnockbackPower, msg.KnockbackDuration, msg.DirectionX, msg.SourceX, msg.SourceY) ||
                !InWorld(msg.SourceX, msg.SourceY)) return false;
            msg.Damage = Clamp(msg.Damage, 0f, MaxDamage);
            msg.KnockbackPower = Clamp(msg.KnockbackPower, 0f, 1000f);
            msg.KnockbackDuration = Clamp(msg.KnockbackDuration, 0f, 10f);
            msg.DirectionX = Clamp(msg.DirectionX, -1f, 1f);
            return true;
        }
    }
}
