using System;
using UnityEngine;

namespace InariOnline.Mod
{
    /// <summary>
    /// 单个远端说话者的语音播放器：主线程把 Steam Voice 解码出的 s16 单声道 PCM 写入环形缓冲，
    /// 音频线程在 OnAudioFilterRead 中按输出采样率线性重采样后输出。AudioSource 持续播放静音循环，避免爆音。
    /// </summary>
    public sealed class VoicePlayback : MonoBehaviour
    {
        private readonly object _gate = new object();
        private float[] _ring = new float[48000];
        private int _readPos, _writePos, _count;
        private int _srcRate = 48000;
        private int _outRate = 48000;
        private double _phase;
        private float _cur, _next;
        private bool _primed;
        private AudioSource _source;
        private AudioClip _clip;
        private volatile float _gain = 1f;

        public long SamplesEnqueued { get; private set; }
        public long SamplesDropped { get; private set; }
        public byte PlayerId { get; private set; }

        public static VoicePlayback Create(byte playerId, int sourceRate, float gain)
        {
            var go = new GameObject($"InariOnline_Voice_P{playerId}");
            go.hideFlags = HideFlags.HideAndDontSave;
            try { UnityEngine.Object.DontDestroyOnLoad(go); } catch (Exception) { }
            var vp = go.AddComponent<VoicePlayback>();
            vp.PlayerId = playerId;
            vp.Init(sourceRate, gain);
            return vp;
        }

        private void Init(int sourceRate, float gain)
        {
            _srcRate = sourceRate > 0 ? sourceRate : 48000;
            try { _outRate = AudioSettings.outputSampleRate; } catch (Exception) { _outRate = 48000; }
            if (_outRate <= 0) _outRate = 48000;
            int ringLen = Mathf.Max(_srcRate * 2, 48000);
            _ring = new float[ringLen];
            _gain = Mathf.Clamp01(gain);
            try
            {
                bool createdListener = false;
                try
                {
                    // 游戏音频主要走 FMOD，场景里可能没有任何启用的 Unity AudioListener，导致 Unity AudioSource（OnAudioFilterRead）完全无声。
                    var listeners = UnityEngine.Object.FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
                    bool hasActive = false;
                    for (int i = 0; i < listeners.Length; i++)
                        if (listeners[i] != null && listeners[i].enabled && listeners[i].gameObject.activeInHierarchy) { hasActive = true; break; }
                    if (!hasActive)
                    {
                        var l = gameObject.AddComponent<AudioListener>();
                        l.enabled = true;
                        createdListener = true;
                    }
                }
                catch (Exception) { }
                _clip = AudioClip.Create("inari_voice_silence", Mathf.Max(1, _srcRate), 1, _srcRate, false);
                _source = gameObject.AddComponent<AudioSource>();
                _source.playOnAwake = false;
                _source.loop = true;
                _source.spatialBlend = 0f;
                _source.volume = 1f;
                _source.priority = 64;
                _source.ignoreListenerPause = true;
                _source.bypassEffects = true;
                _source.bypassListenerEffects = true;
                _source.bypassReverbZones = true;
                _source.clip = _clip;
                _source.Play();
                InariOnlinePlugin.Log?.LogInfo($"[Voice] 语音播放器已创建 P{PlayerId}：srcRate={_srcRate} outRate={_outRate} listener={(createdListener ? "新建AudioListener" : "复用现有")}");
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log?.LogWarning("[Voice] 创建语音播放器失败：" + ex.Message);
            }
        }

        public void SetGain(float gain) { _gain = Mathf.Clamp01(gain); }

        public void Clear()
        {
            lock (_gate)
            {
                _readPos = _writePos = _count = 0;
                _primed = false;
                _cur = _next = 0f;
                _phase = 0.0;
            }
        }

        /// <summary>主线程调用：写入解码后的 s16 单声道 PCM（环形缓冲满时丢弃新样本并计数，避免累积延迟）。</summary>
        public void EnqueuePcm16(byte[] pcm, int bytes)
        {
            if (pcm == null || bytes <= 1) return;
            int samples = bytes / 2;
            lock (_gate)
            {
                for (int i = 0; i < samples; i++)
                {
                    short s = (short)(pcm[i * 2] | (pcm[i * 2 + 1] << 8));
                    float f = s / 32768f;
                    if (_count < _ring.Length)
                    {
                        _ring[_writePos] = f;
                        _writePos = (_writePos + 1) % _ring.Length;
                        _count++;
                        SamplesEnqueued++;
                    }
                    else
                    {
                        SamplesDropped++;
                    }
                }
            }
        }

        private bool TryDequeueLocked(out float sample)
        {
            if (_count <= 0) { sample = 0f; return false; }
            sample = _ring[_readPos];
            _readPos = (_readPos + 1) % _ring.Length;
            _count--;
            return true;
        }

        private void OnAudioFilterRead(float[] data, int channels)
        {
            if (data == null || channels <= 0) return;
            int frames = data.Length / channels;
            if (frames <= 0) return;
            float gain = _gain;
            double step = (double)_srcRate / Math.Max(1, _outRate);
            lock (_gate)
            {
                if (!_primed)
                {
                    if (_count < 2)
                    {
                        for (int i = 0; i < data.Length; i++) data[i] = 0f;
                        return;
                    }
                    TryDequeueLocked(out _cur);
                    TryDequeueLocked(out _next);
                    _phase = 0.0;
                    _primed = true;
                }
                for (int f = 0; f < frames; f++)
                {
                    float v = (_cur + (_next - _cur) * (float)_phase) * gain;
                    int baseIdx = f * channels;
                    for (int c = 0; c < channels; c++) data[baseIdx + c] = v;
                    _phase += step;
                    int guard = 0;
                    while (_phase >= 1.0 && guard++ < 8)
                    {
                        _phase -= 1.0;
                        _cur = _next;
                        if (!TryDequeueLocked(out _next))
                        {
                            if (_count <= 0)
                            {
                                // 欠载：淡出到 0 并等待下一块数据重新预充
                                _next = 0f;
                                _cur *= 0.5f;
                                _primed = false;
                                break;
                            }
                        }
                    }
                }
            }
        }

        private void OnDestroy()
        {
            try { if (_source != null) _source.Stop(); } catch (Exception) { }
            try { if (_clip != null) UnityEngine.Object.Destroy(_clip); } catch (Exception) { }
        }
    }
}
