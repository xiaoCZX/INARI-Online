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
