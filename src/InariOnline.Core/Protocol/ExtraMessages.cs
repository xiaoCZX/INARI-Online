namespace InariOnline.Core.Protocol
{
    /// <summary>召集（Gather）相关的控制消息，沿用 Control 通道可靠有序。</summary>
    public sealed class GatherInviteMsg
    {
        public byte InviteId;
        public byte Summoner;
        public ushort RemainingMs;
        public byte[] Encode()
        {
            var w = new PacketWriter(8);
            w.WriteByte((byte)MsgId.GatherInvite); w.WriteByte(InviteId); w.WriteByte(Summoner); w.WriteUShort(RemainingMs);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherInviteMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var id) || !r.TryReadByte(out var s) || !r.TryReadUShort(out var ms) || !r.IsAtEnd) return false;
            msg = new GatherInviteMsg { InviteId = id, Summoner = s, RemainingMs = ms };
            return true;
        }
    }

    public sealed class GatherResponseMsg
    {
        public byte InviteId;
        public bool Accept;
        public byte[] Encode()
        {
            var w = new PacketWriter(4); w.WriteByte((byte)MsgId.GatherResponse); w.WriteByte(InviteId); w.WriteBool(Accept); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherResponseMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var id) || !r.TryReadBool(out var acc) || !r.IsAtEnd) return false;
            msg = new GatherResponseMsg { InviteId = id, Accept = acc };
            return true;
        }
    }

    public static class GatherResolveReason
    {
        public const byte Accepted = 0;
        public const byte Declined = 1;
        public const byte Expired = 2;
        public const byte GoToBoss = 3;
    }

    public sealed class GatherResolvedMsg
    {
        public byte InviteId;
        public byte Responder;
        public bool Accepted;
        public bool Teleported;
        public float X;
        public float Y;
        public byte Reason;
        public byte[] Encode()
        {
            var w = new PacketWriter(20);
            w.WriteByte((byte)MsgId.GatherResolved); w.WriteByte(InviteId); w.WriteByte(Responder); w.WriteBool(Accepted);
            w.WriteBool(Teleported); w.WriteFloat(X); w.WriteFloat(Y); w.WriteByte(Reason);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherResolvedMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var id) || !r.TryReadByte(out var resp) || !r.TryReadBool(out var acc) || !r.TryReadBool(out var tp) ||
                !r.TryReadFloat(out var x) || !r.TryReadFloat(out var y) || !r.TryReadByte(out var reason) || !r.IsAtEnd) return false;
            msg = new GatherResolvedMsg { InviteId = id, Responder = resp, Accepted = acc, Teleported = tp, X = x, Y = y, Reason = reason };
            return true;
        }
    }

    /// <summary>房主→单个客人：该客人当前是否处于 BOSS 战、是否有进行中的 BOSS 战、可前往的目标（255=无）。</summary>
    public sealed class GatherStateMsg
    {
        public bool SelfInBossFight;
        public bool BossActive;
        public byte GoTarget; // 0..3 或 255
        public byte[] Encode()
        {
            var w = new PacketWriter(8);
            w.WriteByte((byte)MsgId.GatherState); w.WriteBool(SelfInBossFight); w.WriteBool(BossActive); w.WriteByte(GoTarget);
            return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out GatherStateMsg msg)
        {
            msg = null;
            if (!r.TryReadBool(out var self) || !r.TryReadBool(out var active) || !r.TryReadByte(out var target) || !r.IsAtEnd) return false;
            msg = new GatherStateMsg { SelfInBossFight = self, BossActive = active, GoTarget = target };
            return true;
        }
    }

    public static class SimpleExtraMessages
    {
        public static byte[] GatherRequest() => new[] { (byte)MsgId.GatherRequest };
        public static byte[] BossGoRequest() => new[] { (byte)MsgId.BossGoRequest };
    }

    /// <summary>剧情同步事件（供“剧情与房主同步 / 全员共同剧情”使用）：action 0=开始 1=结束 2=手动跳过。</summary>
    public sealed class CutsceneSyncMsg
    {
        public byte Action;
        public string Key = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(64); w.WriteByte((byte)MsgId.CutsceneSync); w.WriteByte(Action); w.WriteString(Key, ProtocolConstants.MaxStringBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out CutsceneSyncMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var act) || !r.TryReadString(ProtocolConstants.MaxStringBytes, out var key) || !r.IsAtEnd) return false;
            msg = new CutsceneSyncMsg { Action = act, Key = key };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    public static class ChatLimits
    {
        public const int MaxTextBytes = 180;
        public const byte SystemSender = 255;
    }

    /// <summary>客人→房主：发送一条留言。</summary>
    public sealed class ChatSendMsg
    {
        public string Text = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(200); w.WriteByte((byte)MsgId.ChatSend); w.WriteString(Text, ChatLimits.MaxTextBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out ChatSendMsg msg)
        {
            msg = null;
            if (!r.TryReadString(ChatLimits.MaxTextBytes, out var text) || !r.IsAtEnd) return false;
            msg = new ChatSendMsg { Text = text };
            return true;
        }
    }

    /// <summary>房主→所有客人：广播留言（sender=255 为系统消息）。</summary>
    public sealed class ChatBroadcastMsg
    {
        public byte Sender = ChatLimits.SystemSender;
        public string Text = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(200); w.WriteByte((byte)MsgId.ChatBroadcast); w.WriteByte(Sender); w.WriteString(Text, ChatLimits.MaxTextBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out ChatBroadcastMsg msg)
        {
            msg = null;
            if (!r.TryReadByte(out var sender) || !r.TryReadString(ChatLimits.MaxTextBytes, out var text) || !r.IsAtEnd) return false;
            msg = new ChatBroadcastMsg { Sender = sender, Text = text };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>
    /// 房主→客人（仅在客人加入房间/开局时发送一次）：剧情同步数据。
    /// 包含房主当前场景、重生点坐标（非零时游戏原生会跳过已进入过场景的入场自动剧情），
    /// 以及房主存档 InGameData 中所有已播放时间线（*_IsPlayed=true）的记录键。
    /// 客人“剧情与房主同步”开启时把这些记录写入本地存档并传送到房主位置，从而跳过房主已经过的剧情。
    /// </summary>
    public sealed class StorySyncMsg
    {
        public const int MaxPlayedKeys = 4096;
        public const int MaxKeyBytes = 160;
        public float SpawnX, SpawnY, SpawnZ;
        public string Scene = string.Empty;
        public string[] PlayedKeys = new string[0];

        public byte[] Encode()
        {
            var keys = PlayedKeys ?? new string[0];
            var w = new PacketWriter(64 + keys.Length * 24);
            w.WriteByte((byte)MsgId.StorySyncData);
            w.WriteFloat(SpawnX); w.WriteFloat(SpawnY); w.WriteFloat(SpawnZ);
            w.WriteString(Scene ?? string.Empty, ProtocolConstants.MaxStringBytes);
            w.WriteUShort((ushort)MathfMin(keys.Length, MaxPlayedKeys));
            for (int i = 0; i < keys.Length && i < MaxPlayedKeys; i++) w.WriteString(keys[i] ?? string.Empty, MaxKeyBytes);
            return w.ToArray();
        }

        private static int MathfMin(int a, int b) => a < b ? a : b;

        public static bool TryDecode(PacketReader r, out StorySyncMsg msg)
        {
            msg = null;
            if (!r.TryReadFloat(out var sx) || !r.TryReadFloat(out var sy) || !r.TryReadFloat(out var sz) ||
                !r.TryReadString(ProtocolConstants.MaxStringBytes, out var scene) || !r.TryReadUShort(out var count) || count > MaxPlayedKeys) return false;
            var keys = new string[count];
            for (int i = 0; i < count; i++)
            {
                if (!r.TryReadString(MaxKeyBytes, out var key)) return false;
                keys[i] = key;
            }
            if (!r.IsAtEnd) return false;
            msg = new StorySyncMsg { SpawnX = sx, SpawnY = sy, SpawnZ = sz, Scene = scene, PlayedKeys = keys };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>客人→房主：本地触发了一段剧情（全员共同剧情开启时，由房主裁决并广播给所有人同时播放）。</summary>
    public sealed class CutsceneTriggerMsg
    {
        public string Key = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(80); w.WriteByte((byte)MsgId.CutsceneTrigger); w.WriteString(Key, ProtocolConstants.MaxStringBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out CutsceneTriggerMsg msg)
        {
            msg = null;
            if (!r.TryReadString(ProtocolConstants.MaxStringBytes, out var key) || !r.IsAtEnd) return false;
            msg = new CutsceneTriggerMsg { Key = key };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>房主→客人：本轮游戏结束（房主退出存档回到标题），请客人退出存档回到标题但保持在房间里，等房主再次开始。</summary>
    public sealed class ReturnToLobbyMsg
    {
        public string Reason = string.Empty;
        public byte[] Encode()
        {
            var w = new PacketWriter(64); w.WriteByte((byte)MsgId.ReturnToLobby); w.WriteString(Reason ?? string.Empty, ProtocolConstants.MaxStringBytes); return w.ToArray();
        }
        public static bool TryDecode(PacketReader r, out ReturnToLobbyMsg msg)
        {
            msg = null;
            if (!r.TryReadString(ProtocolConstants.MaxStringBytes, out var reason) || !r.IsAtEnd) return false;
            msg = new ReturnToLobbyMsg { Reason = reason };
            return true;
        }
    }
}

namespace InariOnline.Core.Protocol
{
    /// <summary>客人→房主：客人在房主世界里是否“在场”（进入关卡 / 退出存档回到标题）。房主据此显示或移除客人克隆角色，但保留房间成员身份。</summary>
    public sealed class PlayerPresenceMsg
    {
        public bool InGame;
        public byte[] Encode() { var w = new PacketWriter(4); w.WriteByte((byte)MsgId.PlayerPresence); w.WriteBool(InGame); return w.ToArray(); }
        public static bool TryDecode(PacketReader r, out PlayerPresenceMsg msg)
        {
            msg = null;
            if (!r.TryReadBool(out var inGame) || !r.IsAtEnd) return false;
            msg = new PlayerPresenceMsg { InGame = inGame };
            return true;
        }
    }
}
