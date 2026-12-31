using System;
using System.Threading;
using InariOnline.Core.Protocol;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Mod
{
    /// <summary>单个远端语音流的 Unity 播放对象。音频回调只访问 PCM 缓冲。</summary>
    public sealed class VoicePlayback : MonoBehaviour, IDisposable
    {
        private static AudioListener _fallbackListener;
        private static int _activePlaybacks;

        private VoicePcmBuffer _pcm;
        private AudioSource _source;
        private AudioClip _clip;
        private int _sourceRate;
        private byte _playerId;
        private int _configurationChanged;
        private float _retryOutputAt;
        private volatile float _gain = 1f;
        private bool _registered, _released;

        public static VoicePlayback Create(byte playerId, int sourceRate, float gain)
        {
            var go = new GameObject($"InariOnline_Voice_P{playerId}") { hideFlags = HideFlags.HideAndDontSave };
            VoicePlayback playback = null;
            try
            {
                DontDestroyOnLoad(go);
                playback = go.AddComponent<VoicePlayback>();
                playback.Init(playerId, sourceRate, gain);
                return playback;
            }
            catch
            {
                if (playback != null) playback.Dispose();
                else Destroy(go);
                throw;
            }
        }

        private void Init(byte playerId, int sourceRate, float gain)
        {
            _sourceRate = sourceRate;
            _playerId = playerId;
            SetGain(gain);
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
            _registered = true;
            if (++_activePlaybacks == 1)
            {
                SceneManager.sceneLoaded += OnSceneLoaded;
                SceneManager.sceneUnloaded += OnSceneUnloaded;
            }
            bool createdListener = RefreshListener();
            int outputRate = OutputRate();
            RebuildOutput(outputRate);
            AudioSettings.OnAudioConfigurationChanged += OnAudioConfigurationChanged;
            string listener = createdListener ? "新建 AudioListener" : "复用 AudioListener";
            InariOnlinePlugin.Log?.LogInfo($"[Voice] 语音播放器已创建：sender=P{playerId} sourceRate={sourceRate} outputRate={outputRate} {listener}");
        }

        private static int OutputRate()
        {
            int rate = AudioSettings.outputSampleRate;
            return rate > 0 ? rate : 48000;
        }

        private void OnAudioConfigurationChanged(bool deviceWasChanged) => Interlocked.Exchange(ref _configurationChanged, 1);

        private void Update()
        {
            if (_released || Time.unscaledTime < _retryOutputAt || Interlocked.Exchange(ref _configurationChanged, 0) == 0) return;
            try
            {
                int rate = OutputRate();
                bool createdListener = RefreshListener();
                RebuildOutput(rate);
                string listener = createdListener ? "新建 AudioListener" : "复用 AudioListener";
                InariOnlinePlugin.Log?.LogInfo($"[Voice] 输出设备已刷新：sender=P{_playerId} outputRate={rate} {listener}");
            }
            catch (Exception ex)
            {
                _retryOutputAt = Time.unscaledTime + 2f;
                Interlocked.Exchange(ref _configurationChanged, 1);
                InariOnlinePlugin.Log?.LogWarning("[Voice] 重建输出设备失败：" + ex.GetType().Name);
            }
        }

        private void RebuildOutput(int outputRate)
        {
            var pcm = new VoicePcmBuffer(_sourceRate, outputRate);
            var clip = AudioClip.Create("inari_voice_silence", outputRate / 10, 1, outputRate, false);
            if (clip == null) throw new InvalidOperationException("Unity AudioClip creation failed");
            var previousClip = _clip;
            try
            {
                _source.Stop();
                _source.clip = clip;
                _clip = clip;
                Interlocked.Exchange(ref _pcm, pcm)?.Close();
                _source.Play();
            }
            finally
            {
                if (_clip != clip)
                {
                    pcm.Close();
                    Destroy(clip);
                }
                else if (previousClip != null) Destroy(previousClip);
            }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => RefreshListener();
        private static void OnSceneUnloaded(Scene scene) => RefreshListener();

        private static bool RefreshListener()
        {
            // 游戏主要使用 FMOD。没有 Unity AudioListener 的场景由所有语音源共享一个监听器。
            var listeners = FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
            foreach (var listener in listeners)
            {
                if (listener != _fallbackListener && listener.isActiveAndEnabled)
                {
                    RemoveFallbackListener();
                    return false;
                }
            }
            if (_fallbackListener != null) return false;
            var go = new GameObject("InariOnline_Voice_Listener") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                DontDestroyOnLoad(go);
                _fallbackListener = go.AddComponent<AudioListener>();
                return true;
            }
            catch
            {
                Destroy(go);
                throw;
            }
        }

        private static void RemoveFallbackListener()
        {
            if (_fallbackListener == null) return;
            _fallbackListener.enabled = false;
            Destroy(_fallbackListener.gameObject);
            _fallbackListener = null;
        }

        public void SetGain(float gain) => _gain = Mathf.Clamp01(gain);
        public void Clear() => _pcm?.Clear();
        public void EnqueuePcm16(byte[] pcm, int bytes) => _pcm?.Enqueue(pcm, bytes);

        private void OnAudioFilterRead(float[] data, int channels)
        {
            var pcm = Volatile.Read(ref _pcm);
            if (pcm != null) pcm.Read(data, channels, _gain);
            else Array.Clear(data, 0, data.Length);
        }

        public void Dispose()
        {
            if (_released) return;
            Release();
            if (this != null) Destroy(gameObject);
        }

        private void OnDestroy() => Release();

        private void Release()
        {
            if (_released) return;
            _released = true;
            AudioSettings.OnAudioConfigurationChanged -= OnAudioConfigurationChanged;
            // 先阻断音频回调读入旧 PCM，再在主线程停播、解除 Clip 引用并销毁对象。
            Interlocked.Exchange(ref _pcm, null)?.Close();
            if (_source != null)
            {
                _source.Stop();
                _source.clip = null;
            }
            if (_clip != null) Destroy(_clip);
            if (_registered && --_activePlaybacks == 0)
            {
                SceneManager.sceneLoaded -= OnSceneLoaded;
                SceneManager.sceneUnloaded -= OnSceneUnloaded;
                RemoveFallbackListener();
            }
        }
    }
}
