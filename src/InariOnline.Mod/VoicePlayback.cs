using System;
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
                playback.Init(sourceRate, gain);
                return playback;
            }
            catch
            {
                if (playback != null) playback.Dispose();
                else Destroy(go);
                throw;
            }
        }

        private void Init(int sourceRate, float gain)
        {
            int outputRate = AudioSettings.outputSampleRate;
            if (outputRate <= 0) outputRate = 48000;
            _pcm = new VoicePcmBuffer(sourceRate, outputRate);
            SetGain(gain);
            _clip = AudioClip.Create("inari_voice_silence", outputRate / 10, 1, outputRate, false);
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

            _registered = true;
            if (++_activePlaybacks == 1)
            {
                SceneManager.sceneLoaded += OnSceneLoaded;
                SceneManager.sceneUnloaded += OnSceneUnloaded;
            }
            RefreshListener();
            _source.Play();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => RefreshListener();
        private static void OnSceneUnloaded(Scene scene) => RefreshListener();

        private static void RefreshListener()
        {
            // 游戏主要使用 FMOD。没有 Unity AudioListener 的场景由所有语音源共享一个监听器。
            var listeners = FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
            foreach (var listener in listeners)
            {
                if (listener != _fallbackListener && listener.isActiveAndEnabled)
                {
                    RemoveFallbackListener();
                    return;
                }
            }
            if (_fallbackListener != null) return;
            var go = new GameObject("InariOnline_Voice_Listener") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                DontDestroyOnLoad(go);
                _fallbackListener = go.AddComponent<AudioListener>();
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
            if (_pcm != null) _pcm.Read(data, channels, _gain);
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
            // 先阻断音频回调读入旧 PCM，再在主线程停播、解除 Clip 引用并销毁对象。
            _pcm?.Close();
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
