using System.Collections.Generic;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Net
{
    /// <summary>
    /// 房主侧对单个客人的输入消费器。
    /// - 每个模拟 tick 消费一帧：优先取“尚未消费过的最新样本”，跳过冗余的旧样本（输入自带 4 帧冗余）。
    /// - 没有新样本时重复上一帧；超过 StaleAfterSeconds 没有收到新样本则回退为中性输入。
    /// - LastConsumedSeq 写入快照的 lastProcessedInputSeq，供客人做预测纠偏。
    /// </summary>
    public sealed class InputBuffer
    {
        private readonly Dictionary<ushort, InputSample> _pending = new Dictionary<ushort, InputSample>();
        private InputSample _lastSample;
        private ushort _lastConsumedSeq;
        private bool _hasConsumed;
        private float _lastNewSampleTime = float.NegativeInfinity;
        public float StaleAfterSeconds { get; set; } = 0.25f;
        public ushort LastConsumedSeq => _lastConsumedSeq;
        public int PendingCount => _pending.Count;
        public long SamplesConsumed { get; private set; }
        public long StaleTicks { get; private set; }

        public static InputSample Neutral(ushort seq) => new InputSample { Seq = seq, MoveX = 0, MoveY = 0, Buttons = 0 };

        public void Reset()
        {
            _pending.Clear();
            _lastSample = default;
            _lastConsumedSeq = 0;
            _hasConsumed = false;
            _lastNewSampleTime = float.NegativeInfinity;
        }

        /// <summary>加入一个输入帧（Samples 最新在前，含冗余）。重复/过旧样本被忽略。</summary>
        public bool AddFrame(InputFrame frame, float nowSeconds)
        {
            if (frame == null || frame.Samples == null) return false;
            bool anyNew = false;
            for (int i = 0; i < frame.Samples.Length; i++)
            {
                var s = frame.Samples[i];
                if (_hasConsumed && !Sequence.IsNewer(s.Seq, _lastConsumedSeq)) continue;
                if (_pending.ContainsKey(s.Seq)) continue;
                if (!_hasConsumed) _lastConsumedSeq = 0;
                _pending[s.Seq] = s;
                anyNew = true;
            }
            if (anyNew) _lastNewSampleTime = nowSeconds;
            return anyNew;
        }

        public InputSample Consume(float nowSeconds)
        {
            // 取尚未消费的最新样本
            InputSample? best = null;
            foreach (var kv in _pending)
            {
                if (!best.HasValue || Sequence.IsNewer(kv.Key, best.Value.Seq))
                {
                    best = kv.Value;
                }
            }
            if (best.HasValue)
            {
                _lastSample = best.Value;
                _lastConsumedSeq = best.Value.Seq;
                _hasConsumed = true;
                _pending.Clear();
                SamplesConsumed++;
                return _lastSample;
            }

            if (_hasConsumed && nowSeconds - _lastNewSampleTime <= StaleAfterSeconds)
            {
                // 输入略晚到：重复上一帧（保持序号不变）
                return _lastSample;
            }

            StaleTicks++;
            return Neutral(_lastConsumedSeq);
        }
    }
}
