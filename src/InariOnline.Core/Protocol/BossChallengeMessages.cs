using System;

namespace InariOnline.Core.Protocol
{
    public static class BossChallengeRound
    {
        public const byte StoryMode = 0;
        public const byte ChallengeMode = 1;
        public const string AdmissionClosed = "boss challenge already in progress";

        public static bool IsScene(string scene) => scene is
            "Scene_BossChallenge_0" or "Scene_BossChallenge_1" or "Scene_BossChallenge_2";

        public static bool MatchesScene(byte mode, string scene) =>
            mode == (IsScene(scene) ? ChallengeMode : StoryMode);

        public static bool CanAdvance(string from, string to) => (from, to) is
            ("Scene_BossChallenge_0", "Scene_BossChallenge_1") or ("Scene_BossChallenge_1", "Scene_BossChallenge_2");

        // Keep the optional capability separate from JoinRequest so existing v27 story peers can still join.
        internal static byte[] EncodeSupport() => new[] { (byte)MsgId.BossChallengeSupport };
    }

    [Flags]
    public enum BossChallengeFlags : byte
    {
        None = 0,
        Started = 1,
        Defeated = 2,
        Recorded = 4,
        HasClearTime = 8,
        Hidden = 16,
        FacingLeft = 32
    }

    public readonly struct BossChallengeState
    {
        public BossChallengeState(uint roundId, BossChallengeFlags flags, byte phase, byte lives, int animation,
            float animationSpeed, float health, float maxHealth, float defence, float maxDefence, float clearTime,
            byte musicStep = 0, ushort openDoors = 0)
        {
            RoundId = roundId;
            Flags = flags;
            Phase = phase;
            Lives = lives;
            Animation = animation;
            AnimationSpeed = animationSpeed;
            Health = health;
            MaxHealth = maxHealth;
            Defence = defence;
            MaxDefence = maxDefence;
            ClearTime = clearTime;
            MusicStep = musicStep;
            OpenDoors = openDoors;
        }

        public uint RoundId { get; }
        public BossChallengeFlags Flags { get; }
        public byte Phase { get; }
        public byte Lives { get; }
        public int Animation { get; }
        public float AnimationSpeed { get; }
        public float Health { get; }
        public float MaxHealth { get; }
        public float Defence { get; }
        public float MaxDefence { get; }
        public float ClearTime { get; }
        public byte MusicStep { get; }
        public ushort OpenDoors { get; }

        public bool Has(BossChallengeFlags flag) => (Flags & flag) != 0;

        public bool SamePresentation(in BossChallengeState other) => RoundId == other.RoundId && Flags == other.Flags &&
            Phase == other.Phase && Lives == other.Lives && Animation == other.Animation && AnimationSpeed == other.AnimationSpeed &&
            Health == other.Health && MaxHealth == other.MaxHealth && Defence == other.Defence && MaxDefence == other.MaxDefence &&
            ClearTime == other.ClearTime && MusicStep == other.MusicStep && OpenDoors == other.OpenDoors;

        public byte[] Encode()
        {
            var writer = new PacketWriter(39);
            writer.WriteByte((byte)MsgId.BossChallengeState);
            writer.WriteUInt(RoundId);
            writer.WriteByte((byte)Flags);
            writer.WriteByte(Phase);
            writer.WriteByte(Lives);
            writer.WriteInt(Animation);
            writer.WriteFloat(AnimationSpeed);
            writer.WriteFloat(Health);
            writer.WriteFloat(MaxHealth);
            writer.WriteFloat(Defence);
            writer.WriteFloat(MaxDefence);
            writer.WriteFloat(ClearTime);
            writer.WriteByte(MusicStep);
            writer.WriteUShort(OpenDoors);
            return writer.ToArray();
        }

        public static bool TryDecode(PacketReader reader, out BossChallengeState state)
        {
            state = default;
            if (!reader.TryReadUInt(out uint round) || round == 0 || !reader.TryReadByte(out byte flags) || (flags & ~63) != 0 ||
                !reader.TryReadByte(out byte phase) || phase > 32 || !reader.TryReadByte(out byte lives) || lives > 32 ||
                !reader.TryReadInt(out int animation) || !reader.TryReadFloat(out float speed) || !InRange(speed, 16f) ||
                !reader.TryReadFloat(out float health) || !reader.TryReadFloat(out float maxHealth) ||
                !InRange(health, maxHealth) || !InRange(maxHealth, ProtocolValidation.MaxEntityHealth) ||
                !reader.TryReadFloat(out float defence) || !reader.TryReadFloat(out float maxDefence) ||
                !InRange(defence, maxDefence) || !InRange(maxDefence, ProtocolValidation.MaxEntityHealth) ||
                !reader.TryReadFloat(out float time) || !InRange(time, 5999.99f) ||
                !reader.TryReadByte(out byte musicStep) || !reader.TryReadUShort(out ushort doors) || !reader.IsAtEnd) return false;
            var status = (BossChallengeFlags)flags;
            if ((status & BossChallengeFlags.HasClearTime) == 0 && time != 0f) return false;
            state = new BossChallengeState(round, status, phase, lives, animation, speed, health, maxHealth, defence, maxDefence, time, musicStep, doors);
            return true;
        }

        private static bool InRange(float value, float max) => value >= 0f && value <= max;
    }
}
