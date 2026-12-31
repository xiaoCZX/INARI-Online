using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 远端角色位置插值器：按接收时间缓存最近两个权威姿态采样，渲染时回看固定延迟（约 60~90ms）做线性插值，
    /// 吸收 20~30Hz 网络快照的抖动；位移突变（苦无瞬移/传送/复活）超过 snapDistance 时立即吸附，不做“拖回”。
    /// </summary>
    public sealed class RemoteAvatarSmoother
    {
        private struct Frame
        {
            public float Time;
            public Vector2 Pos;
        }

        private Frame _a;
        private Frame _b;
        private bool _hasA;
        private bool _hasB;
        public Vector2 Current { get; private set; }
        public Vector2 Latest => _b.Pos;

        public void Reset(float time, Vector2 pos)
        {
            _a = new Frame { Time = time, Pos = pos };
            _b = _a;
            _hasA = true;
            _hasB = true;
            Current = pos;
        }

        public void Reset(Vector2 pos) => Reset(Time.unscaledTime, pos);

        public void Clear()
        {
            _hasA = false;
            _hasB = false;
            Current = Vector2.zero;
        }

        public void Push(float time, Vector2 pos, float snapDistance = 4f)
        {
            if (!_hasA) { Reset(time, pos); return; }
            float dx = pos.x - _b.Pos.x;
            float dy = pos.y - _b.Pos.y;
            if (dx * dx + dy * dy > snapDistance * snapDistance)
            {
                // 瞬移（苦无瞬移、召集传送、复活等）：直接吸附到新位置
                Reset(time, pos);
                return;
            }
            if (time <= _b.Time)
            {
                // 同一帧多次收到：只保留最新
                _b = new Frame { Time = _b.Time, Pos = pos };
                Current = pos;
                return;
            }
            _a = _b;
            _b = new Frame { Time = time, Pos = pos };
            _hasB = true;
        }

        /// <summary>取当前应显示的位置：回看 delay 秒做插值；略微超过最新采样时按速度外推最多 60ms。</summary>
        public Vector2 Sample(float now, float delay)
        {
            if (!_hasA) return Current;
            if (!_hasB || _b.Time <= _a.Time + 1e-5f) { Current = _b.Pos; return Current; }
            float t = now - delay;
            if (t <= _a.Time) { Current = _a.Pos; return Current; }
            if (t >= _b.Time)
            {
                float extra = Mathf.Min(t - _b.Time, 0.06f);
                float dt = _b.Time - _a.Time;
                Vector2 v = dt > 0.001f ? (_b.Pos - _a.Pos) / dt : Vector2.zero;
                Current = _b.Pos + v * extra;
                return Current;
            }
            float k = (t - _a.Time) / (_b.Time - _a.Time);
            Current = Vector2.LerpUnclamped(_a.Pos, _b.Pos, k);
            return Current;
        }
    }
}
