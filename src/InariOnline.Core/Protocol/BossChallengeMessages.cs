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
        FacingLeft = 32,
        MechanismHealth = 64
    }

    public readonly struct BossChallengeState
    {
        public const float MaxDisplayHealth = 100000f;
        public const float MaxDisplayDefence = 12800f;
        public const int MaxDefenceSegments = 128;
        public const float DefencePerSegment = 100f;

        public BossChallengeState(uint roundId, BossChallengeFlags flags, byte phase, byte lives, int animation,
            float animationSpeed, float health, float maxHealth, float defence, float maxDefence, float clearTime,
            byte musicStep = 0, ushort openDoors = 0, uint animationSequence = 0, uint animationClipKey = 0,
            float animationProgress = 0f, bool animationStopped = false)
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
            AnimationSequence = animationSequence;
            AnimationClipKey = animationClipKey;
            AnimationProgress = animationProgress;
            AnimationStopped = animationStopped;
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
        public uint AnimationSequence { get; }
        public uint AnimationClipKey { get; }
        public float AnimationProgress { get; }
        public bool AnimationStopped { get; }

        public bool Has(BossChallengeFlags flag) => (Flags & flag) != 0;

        public bool SamePresentation(in BossChallengeState other) => RoundId == other.RoundId && Flags == other.Flags &&
            Phase == other.Phase && Lives == other.Lives && Animation == other.Animation && AnimationSpeed == other.AnimationSpeed &&
            Health == other.Health && MaxHealth == other.MaxHealth && Defence == other.Defence && MaxDefence == other.MaxDefence &&
            ClearTime == other.ClearTime && MusicStep == other.MusicStep && OpenDoors == other.OpenDoors &&
            AnimationSequence == other.AnimationSequence && AnimationClipKey == other.AnimationClipKey &&
            AnimationProgress == other.AnimationProgress && AnimationStopped == other.AnimationStopped;

        public byte[] Encode()
        {
            var writer = new PacketWriter(52);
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
            writer.WriteUInt(AnimationSequence);
            writer.WriteUInt(AnimationClipKey);
            writer.WriteFloat(AnimationProgress);
            writer.WriteByte(AnimationStopped ? (byte)1 : (byte)0);
            return writer.ToArray();
        }

        public static bool TryDecode(PacketReader reader, out BossChallengeState state)
        {
            state = default;
            if (!reader.TryReadUInt(out uint round) || round == 0 || !reader.TryReadByte(out byte flags) || (flags & ~127) != 0 ||
                !reader.TryReadByte(out byte phase) || phase > 32 || !reader.TryReadByte(out byte lives) || lives > 32 ||
                !reader.TryReadInt(out int animation) || !reader.TryReadFloat(out float speed) || !InRange(speed, 16f) ||
                !reader.TryReadFloat(out float health) || !reader.TryReadFloat(out float maxHealth) ||
                !InRange(health, maxHealth) || !InRange(maxHealth, MaxDisplayHealth) ||
                !reader.TryReadFloat(out float defence) || !reader.TryReadFloat(out float maxDefence) ||
                !InRange(defence, maxDefence) || !InRange(maxDefence, MaxDisplayDefence) ||
                !reader.TryReadFloat(out float time) || !InRange(time, 5999.99f) ||
                !reader.TryReadByte(out byte musicStep) || !reader.TryReadUShort(out ushort doors)) return false;
            var status = (BossChallengeFlags)flags;
            if ((status & BossChallengeFlags.HasClearTime) == 0 && time != 0f) return false;
            if (reader.IsAtEnd)
            {
                state = new BossChallengeState(round, status, phase, lives, animation, speed, health, maxHealth, defence, maxDefence, time, musicStep, doors);
                return true;
            }
            if (!reader.TryReadUInt(out uint animationSequence) || !reader.TryReadUInt(out uint animationClipKey) ||
                !reader.TryReadFloat(out float animationProgress) || !InRange(animationProgress, 1f) ||
                !reader.TryReadByte(out byte animationStopped) || animationStopped > 1 || !reader.IsAtEnd ||
                (animationSequence == 0 && (animationClipKey != 0 || animationProgress != 0f || animationStopped != 0))) return false;
            state = new BossChallengeState(round, status, phase, lives, animation, speed, health, maxHealth, defence, maxDefence, time,
                musicStep, doors, animationSequence, animationClipKey, animationProgress, animationStopped != 0);
            return true;
        }

        private static bool InRange(float value, float max) => value >= 0f && value <= max;
    }
}
