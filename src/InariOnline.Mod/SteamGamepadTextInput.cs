using System;
using InariOnline.Steam;
using Steamworks;
using UnityEngine;

namespace InariOnline.Mod
{
    internal sealed class SteamGamepadTextInput
    {
        private const float TimeoutSeconds = 90f;
        private float _deadline;
        private float _nextFallbackLog;
        private float _retryAfter;
        private int _requestId;
        private Callback<GamepadTextInputDismissed_t> _callback;
        private bool _dismissed;
        private string _enteredText;

        public bool IsPending => _callback != null;

        public bool TryOpen(string description, string text, int maxLength, bool masked)
        {
            try
            {
                if (!Application.isFocused || !OnlineRuntime.Attached || !SteamGateway.IsReady())
                    return Fallback("Steam or the game window is unavailable");
                float now = Time.realtimeSinceStartup;
                if (now < _retryAfter) return Fallback("waiting for the previous Steam dialog to close");
                if (!SteamGateway.IsOverlayEnabled && !SteamUtils.IsSteamInBigPictureMode())
                    return Fallback("the Steam overlay is unavailable");

                int requestId = ++_requestId;
                var appId = SteamUtils.GetAppID();
                _callback = Callback<GamepadTextInputDismissed_t>.Create(result => OnDismissed(requestId, appId, result));
                var mode = masked ? EGamepadTextInputMode.k_EGamepadTextInputModePassword
                    : EGamepadTextInputMode.k_EGamepadTextInputModeNormal;
                if (SteamUtils.ShowGamepadTextInput(mode, EGamepadTextInputLineMode.k_EGamepadTextInputLineModeSingleLine,
                    description, (uint)maxLength, text))
                {
                    _deadline = now + TimeoutSeconds;
                    return true;
                }

                ReleaseCallback();
                return Fallback("Steam declined to open the keyboard");
            }
            catch (Exception ex)
            {
                ReleaseCallback();
                return Fallback(ex.GetType().Name);
            }
        }

        public bool TryFinish(out string enteredText)
        {
            enteredText = null;
            if (!IsPending) return false;
            if (_dismissed)
            {
                enteredText = _enteredText;
                ReleaseCallback();
                return true;
            }
            if (Time.realtimeSinceStartup < _deadline) return false;

            Fallback("Steam sent no dismissal callback before the timeout");
            Cancel();
            return true;
        }

        public void Cancel()
        {
            if (!IsPending) return;
            bool dismissNative = !_dismissed;
            ReleaseCallback();
            if (!dismissNative) return;

            // Steam's dismissal event has no request ID. Allow the pump to drain a forced dismissal.
            _retryAfter = Time.realtimeSinceStartup + 1f;
            try { SteamUtils.DismissGamepadTextInput(); }
            catch (Exception ex) { Fallback(ex.GetType().Name); }
        }

        private void OnDismissed(int requestId, AppId_t appId, GamepadTextInputDismissed_t result)
        {
            if (!IsPending || requestId != _requestId || _dismissed ||
                (result.m_unAppID.m_AppId != 0 && result.m_unAppID.m_AppId != appId.m_AppId)) return;
            _dismissed = true;
            if (!result.m_bSubmitted)
            {
                Fallback("the Steam keyboard was cancelled");
                return;
            }

            try
            {
                // Steamworks.NET decodes UTF-8. The SDK reports the required buffer size in bytes.
                uint length = SteamUtils.GetEnteredGamepadTextLength();
                if (length == 0 && result.m_unSubmittedText == 0) _enteredText = string.Empty;
                else if (length > 0 && SteamUtils.GetEnteredGamepadTextInput(out var text, length)) _enteredText = text;
                if (_enteredText == null) Fallback("Steam could not return the entered text");
            }
            catch (Exception ex) { Fallback(ex.GetType().Name); }
        }

        private void ReleaseCallback()
        {
            var callback = _callback;
            _callback = null;
            _dismissed = false;
            _enteredText = null;
            try { callback?.Dispose(); }
            catch (Exception ex) { Fallback(ex.GetType().Name); }
        }

        private bool Fallback(string reason)
        {
            float now = Time.realtimeSinceStartup;
            if (now >= _nextFallbackLog)
            {
                _nextFallbackLog = now + 5f;
                InariOnlinePlugin.Log.LogDebug("[Input] Steam text input fallback: " + reason);
            }
            return false;
        }
    }
}
