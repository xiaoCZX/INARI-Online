using System;

namespace InariOnline.Core.Protocol
{
    /// <summary>主线程写入单声道 PCM，音频回调读出并重采样。锁内只处理有界的内存缓冲。</summary>
    public sealed class VoicePcmBuffer
    {
        private readonly object _gate = new object();
        private readonly float[] _ring;
        private readonly double _step;
        private readonly float _fadeStep;
        private int _read, _write, _count;
        private double _phase;
        private float _current, _next, _last, _fade;
        private bool _primed, _closed;

        public VoicePcmBuffer(int sourceRate, int outputRate)
        {
            if (sourceRate <= 0) throw new ArgumentOutOfRangeException(nameof(sourceRate));
            if (outputRate <= 0) throw new ArgumentOutOfRangeException(nameof(outputRate));
            _ring = new float[Math.Max(2, sourceRate / 2)];
            _step = (double)sourceRate / outputRate;
            _fadeStep = 1f / Math.Max(1, outputRate / 200); // 5 ms
        }

        public void Enqueue(byte[] pcm, int bytes)
        {
            if (pcm == null || bytes < 2) return;
            lock (_gate)
            {
                if (_closed) return;
                int samples = Math.Min(Math.Min(bytes, pcm.Length) / 2, _ring.Length - _count);
                for (int i = 0; i < samples; i++)
                {
                    short value = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                    _ring[_write] = value / 32768f;
                    if (++_write == _ring.Length) _write = 0;
                }
                _count += samples;
            }
        }

        public void Read(float[] data, int channels, float gain)
        {
            Array.Clear(data, 0, data.Length);
            if (channels <= 0) return;
            lock (_gate)
            {
                if (_closed) return;
                int frames = data.Length / channels;
                for (int frame = 0; frame < frames; frame++)
                {
                    if (!_primed && _fade == 0f)
                    {
                        if (_count < 2) break;
                        _current = Dequeue();
                        _next = Dequeue();
                        _phase = 0.0;
                        _primed = true;
                    }

                    if (_primed)
                    {
                        _last = _current + (_next - _current) * (float)_phase;
                        _fade = Math.Min(1f, _fade + _fadeStep);
                        Advance();
                    }
                    else
                    {
                        _fade = Math.Max(0f, _fade - _fadeStep);
                    }

                    float value = _last * _fade * gain;
                    int index = frame * channels;
                    for (int c = 0; c < channels; c++) data[index + c] = value;
                }
            }
        }

        private void Advance()
        {
            _phase += _step;
            while (_phase >= 1.0)
            {
                if (_count == 0)
                {
                    _primed = false;
                    return;
                }
                _phase -= 1.0;
                _current = _next;
                _next = Dequeue();
            }
        }

        private float Dequeue()
        {
            var value = _ring[_read];
            if (++_read == _ring.Length) _read = 0;
            _count--;
            return value;
        }

        public void Clear()
        {
            lock (_gate) Reset();
        }

        public void Close()
        {
            lock (_gate)
            {
                _closed = true;
                Reset();
            }
        }

        private void Reset()
        {
            _read = _write = _count = 0;
            _primed = false;
            _phase = 0.0;
            _current = _next = _last = _fade = 0f;
        }
    }
}
