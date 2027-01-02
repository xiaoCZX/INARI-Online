using System;
using System.Collections.Generic;

namespace InariOnline.Core.Rules
{
    public sealed class ChatEntry
    {
        private string _text = string.Empty;

        public long Id { get; internal set; }
        public bool IsSystem { get; internal set; }
        public PlayerId Sender { get; internal set; }
        public string SenderName { get; internal set; } = string.Empty;
        public string Text
        {
            get => RenderText?.Invoke() ?? _text;
            internal set => _text = value;
        }
        internal Func<string> RenderText { get; set; }
        public float TimestampSeconds { get; internal set; }
    }

    /// <summary>留言板记录：每条消息留存 60 秒，最多保留最新 20 条（按时间从旧到新）。</summary>
    public sealed class ChatLog
    {
        public const float LifetimeSeconds = 60f;
        public const int MaxEntries = 20;
        private readonly List<ChatEntry> _entries = new List<ChatEntry>(MaxEntries + 1);
        private long _nextId = 1;

        public static string EscapeRichText(string text) => (text ?? string.Empty).Replace("<", "<\u200B");

        public ChatEntry AddPlayer(PlayerId sender, string senderName, string text, float nowSeconds)
        {
            var e = new ChatEntry { Id = _nextId++, IsSystem = false, Sender = sender, SenderName = senderName ?? string.Empty, Text = text ?? string.Empty, TimestampSeconds = nowSeconds };
            _entries.Add(e);
            Trim(nowSeconds);
            return e;
        }

        public ChatEntry AddSystem(string text, float nowSeconds) => AddSystem(text, null, nowSeconds);

        public ChatEntry AddLocalizedSystem(Func<string> renderText, float nowSeconds) =>
            AddSystem(string.Empty, renderText, nowSeconds);

        private ChatEntry AddSystem(string text, Func<string> renderText, float nowSeconds)
        {
            var e = new ChatEntry
            {
                Id = _nextId++, IsSystem = true, Sender = new PlayerId(255), SenderName = "系统",
                Text = text ?? string.Empty, RenderText = renderText, TimestampSeconds = nowSeconds
            };
            _entries.Add(e);
            Trim(nowSeconds);
            return e;
        }

        /// <summary>清理超过 60 秒的消息，并只保留最新 20 条。</summary>
        public void Trim(float nowSeconds)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (nowSeconds - _entries[i].TimestampSeconds > LifetimeSeconds) _entries.RemoveAt(i);
            }
            while (_entries.Count > MaxEntries) _entries.RemoveAt(0);
        }

        public List<ChatEntry> GetVisible(float nowSeconds)
        {
            Trim(nowSeconds);
            return new List<ChatEntry>(_entries);
        }

        public int Count => _entries.Count;
        public void Clear() => _entries.Clear();
    }
}
