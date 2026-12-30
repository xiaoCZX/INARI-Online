using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace InariOnline.Core.Protocol
{
    /// <summary>Host-to-guest room notice on the reliable ordered Control channel.</summary>
    public sealed class SystemChatMsg
    {
        public const int MaxKeyBytes = 128;
        public const int MaxArgs = 4;
        public const int MaxArgBytes = 128;
        public const string FallbackKey = "chat.system.unknown";

        // Only these templates and argument counts may be rendered from the wire.
        public static IReadOnlyDictionary<string, int> Templates { get; } =
            new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["chat.local.host_round_ended"] = 0,
                ["chat.system.coop_started"] = 0,
                ["chat.system.handoff_paused"] = 0,
                ["chat.system.host_changed"] = 1,
                ["chat.system.host_started"] = 0,
                ["chat.system.password_cleared"] = 0,
                ["chat.system.password_set"] = 0,
                ["chat.system.player_joined"] = 1,
                ["chat.system.player_left"] = 1,
                ["chat.system.visibility_private"] = 0,
                ["chat.system.visibility_public"] = 0,
                ["lobby.approval_denied"] = 1,
                ["lobby.approval_granted"] = 1,
                ["lobby.handoff_cancelled"] = 0,
                ["lobby.host_closed"] = 0,
                ["lobby.host_game_closed"] = 0,
                ["lobby.kick_member"] = 1,
                ["lobby.restrict_member"] = 1,
                ["ui.lobby.round_load_failed"] = 0,
                ["ui.lobby.round_load_timeout"] = 0,
            });

        public string Key;
        public string[] Args = Array.Empty<string>();

        internal bool HasKnownTemplate => Key != null && Templates.TryGetValue(Key, out int count) && Args?.Length == count;

        public byte[] Encode()
        {
            if (!ProtocolValidation.IsSystemChatKey(Key)) throw new ArgumentException("Invalid system chat key.", nameof(Key));
            if (Args == null || Args.Length > MaxArgs) throw new ArgumentException("Invalid system chat argument count.", nameof(Args));

            var writer = new PacketWriter();
            writer.WriteByte((byte)MsgId.SystemChat);
            writer.WriteString(Key, MaxKeyBytes);
            writer.WriteByte((byte)Args.Length);
            foreach (string arg in Args) writer.WriteString(arg, MaxArgBytes);
            return writer.ToArray();
        }

        public static bool TryDecode(PacketReader reader, out SystemChatMsg message)
        {
            message = null;
            if (!reader.TryReadString(MaxKeyBytes, out var key) || !ProtocolValidation.IsSystemChatKey(key) ||
                !reader.TryReadByte(out var count) || count > MaxArgs) return false;

            var args = count == 0 ? Array.Empty<string>() : new string[count];
            for (int i = 0; i < args.Length; i++)
                if (!reader.TryReadString(MaxArgBytes, out args[i])) return false;
            if (!reader.IsAtEnd) return false;

            message = new SystemChatMsg { Key = key, Args = args };
            return true;
        }

        public string Render(Func<string, string[], string> localize)
        {
            if (HasKnownTemplate)
            {
                string text = localize(Key, Args);
                if (!string.IsNullOrEmpty(text) && text != Key) return text;
            }

            string fallback = localize(FallbackKey, Array.Empty<string>());
            return string.IsNullOrEmpty(fallback) || fallback == FallbackKey ? "A room system message could not be displayed." : fallback;
        }
    }
}
