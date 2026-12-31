using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using InariOnline.Core.Input;
using InariOnline.Game.Input;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;
using GamepadButton = InariOnline.Core.Input.GamepadButton;

namespace InariOnline.Mod
{
    internal sealed class GamepadInputService : IDisposable
    {
        private static readonly GamepadAction[] Actions = (GamepadAction[])Enum.GetValues(typeof(GamepadAction));
        private static readonly GamepadButton[] Buttons = (GamepadButton[])Enum.GetValues(typeof(GamepadButton));
        private static readonly uint WindowActions = Bit(GamepadAction.PanelToggle) | Bit(GamepadAction.Diagnostics);

        private readonly OnlineConfig _config;
        private readonly ManualLogSource _log;
        private readonly Func<bool> _panelOpen;
        private readonly Func<bool> _textInputOpen;
        private readonly Func<bool> _gamepadTextInputOpen;
        private readonly Predicate<GamepadAction> _canUseAction;
        private readonly GamepadInputGate _gate = new GamepadInputGate();
        private readonly GamepadRepeatState _repeat = new GamepadRepeatState();
        private readonly Dictionary<Gamepad, PadState> _pads = new Dictionary<Gamepad, PadState>();
        private readonly PropertyInfo _nativeDeviceProperty;
        private readonly PropertyInfo _nativeGamepadProperty;

        private ActiveInputDeviceModel _device = new ActiveInputDeviceModel();
        private Gamepad _lastUsedPad;
        private int _configRevision = -1;
        private bool _nativeDeviceUnavailable;
        private bool _hasActivity;
        private bool _enabled;
        private bool _focused;
        private bool _blockingPad;
        private bool _faulted;
        private uint _pendingPresses;
        private uint _framePresses;
        private uint _pendingTextButtons;
        private uint _frameTextButtons;

        public InputDeviceKind CurrentDevice => _device.CurrentDevice;
        public bool IsGamepadActive => _device.IsGamepadActive;
        public bool IsGamepadUiActive => _enabled && _focused && !_faulted && IsGamepadActive && HasGamepad;
        public bool HasGamepad => ActivePad != null;
        public GamepadDeviceFamily GamepadFamily => ActivePadState?.Family ?? GamepadDeviceFamily.Generic;
        public string GamepadName => ActivePadState?.Name;
        public int ConflictCount { get; private set; }
        public GamepadBindings Bindings { get; private set; }
        public GamepadDirection? Direction { get; private set; }

        public GamepadInputService(OnlineConfig config, ManualLogSource log, Func<bool> panelOpen,
            Func<bool> textInputOpen, Func<bool> gamepadTextInputOpen, Predicate<GamepadAction> canUseAction)
        {
            _config = config;
            _log = log;
            _panelOpen = panelOpen;
            _textInputOpen = textInputOpen;
            _gamepadTextInputOpen = gamepadTextInputOpen;
            _canUseAction = canUseAction;
            _focused = Application.isFocused;
            try
            {
                _nativeDeviceProperty = typeof(InputManager).GetProperty("CurrentUsedDeviceType");
                _nativeGamepadProperty = typeof(InputManager).GetProperty("LastUsedGamepad");
            }
            catch (Exception) { _nativeDeviceUnavailable = true; }
            RefreshBindings();

            InputSystem.onEvent += OnInputEvent;
            InputSystem.onDeviceChange += OnDeviceChange;
        }

        public bool WasPressed(GamepadAction action) =>
            _enabled && _focused && !_faulted && (_framePresses & Bit(action)) != 0 && _canUseAction(action);

        public bool WasTextButtonPressed(GamepadButton button) =>
            IsGamepadUiActive && _gamepadTextInputOpen() && (_frameTextButtons & Bit(button)) != 0;

        public void ResetTextInputNavigation() => ResetGestures();

        public bool IsHeld(GamepadAction action) =>
            _enabled && _focused && !_faulted && _canUseAction(action) && ActivePadState?.Gestures[(int)action].IsHeld == true;

        public bool IsDown(GamepadBinding binding) =>
            _enabled && _focused && !_faulted && binding != null && ActivePadState is PadState pad && binding.IsDown(pad.IsButtonDown);

        public string ButtonLabel(GamepadButton button) => GamepadButtonLabels.GetLabel(GamepadFamily, button);

        private PadState ActivePadState => ActivePad is Gamepad pad ? GetPadState(pad) : null;

        private Gamepad ActivePad
        {
            get
            {
                if (IsAvailable(_lastUsedPad)) return _lastUsedPad;
                var current = Gamepad.current;
                if (IsAvailable(current)) return current;
                foreach (var pad in Gamepad.all)
                    if (IsAvailable(pad)) return pad;
                return null;
            }
        }

        private static bool IsAvailable(Gamepad pad) => pad != null && pad.added && pad.enabled;

        public void Poll(bool virtualKeyboardOpen)
        {
            if (_faulted) return;
            try
            {
                RefreshBindings();
                SeedNativeDevice();
                var pad = ActivePadState;
                long now = ToMilliseconds(InputState.currentTime);
                if (_enabled && _focused && pad != null) SampleGestures(pad, 0, now);
                _framePresses = _pendingPresses;
                _pendingPresses = 0;
                _frameTextButtons = _pendingTextButtons;
                _pendingTextButtons = 0;

                Direction = null;
                if (_enabled && _focused && IsGamepadActive && pad != null && _panelOpen() &&
                    (virtualKeyboardOpen || !_textInputOpen()))
                    Direction = _repeat.Update(now, pad.DpadDirection, pad.LeftStick.x, pad.LeftStick.y);
                else _repeat.Reset();
            }
            catch (Exception ex) { RecoverFromError(ex); }
        }

        public void SyncGate()
        {
            if (_faulted) return;
            try { UpdateGate(); }
            catch (Exception ex) { RecoverFromError(ex); }
        }

        public void SetFocused(bool focused)
        {
            if (_focused == focused) return;
            _focused = focused;
            ResetGestures();
            if (!focused)
            {
                _device = new ActiveInputDeviceModel();
                _hasActivity = true; // Wait for fresh activity after focus returns.
            }
            SyncGate();
        }

        public void RecoverFromError(Exception error)
        {
            if (_faulted) return;
            _faulted = true;
            _blockingPad = false;
            ResetGestures();
            try { _gate.Update(false); }
            catch (Exception restoreError) { _log.LogWarning($"[Input] Could not restore player input: {restoreError.Message}"); }
            _log.LogWarning($"[Input] Gamepad input stopped: {error.Message}");
        }

        public void Dispose()
        {
            InputSystem.onEvent -= OnInputEvent;
            InputSystem.onDeviceChange -= OnDeviceChange;
            try { _gate.Dispose(); }
            catch (Exception ex) { _log.LogWarning($"[Input] Could not restore player input: {ex.Message}"); }
        }

        private void RefreshBindings()
        {
            int revision = _config.GamepadRevision;
            if (revision == _configRevision) return;
            Bindings = _config.ReadGamepadBindings(_log.LogWarning);
            _enabled = _config.GamepadEnabled.Value;

            var conflicts = Bindings.FindConflicts();
            ConflictCount = conflicts.Count;
            _log.LogDebug($"[Input] Gamepad enabled={_enabled}, binding conflicts={ConflictCount}.");
            foreach (var conflict in conflicts)
                _log.LogWarning($"[Input] Binding conflict: {conflict.FirstAction} / {conflict.SecondAction} ({conflict.Binding}, {conflict.Contexts}).");

            _configRevision = revision;
            ResetGestures();
        }

        private void SeedNativeDevice()
        {
            if (_hasActivity || _nativeDeviceUnavailable || _nativeDeviceProperty == null || !_focused) return;
            try
            {
                var game = Singleton<GameManager>.Instance;
                if (game == null || game.InputManager == null) return;
                var nativeDevice = _nativeDeviceProperty.GetValue(game.InputManager)?.ToString();
                _device.SetNativeDevice(nativeDevice switch
                {
                    "Gamepad" when HasGamepad => InputDeviceKind.Gamepad,
                    "MouseKeyboard" or "KeyboardMouse" => InputDeviceKind.KeyboardMouse,
                    _ => InputDeviceKind.Unknown
                });
                if (nativeDevice == "Gamepad" && _nativeGamepadProperty?.GetValue(game.InputManager) is Gamepad pad && IsAvailable(pad))
                    _lastUsedPad = pad;
            }
            catch (Exception) { _nativeDeviceUnavailable = true; }
        }

        private void RecordActivity(InputActivity activity)
        {
            _hasActivity = true;
            bool changed = _device.SetNativeDevice(InputDeviceKind.Unknown);
            changed |= _device.RecordActivity(activity);
            if (changed) _repeat.Reset();
        }

        private void OnInputEvent(InputEventPtr eventPtr, InputDevice device)
        {
            if (_faulted || !eventPtr.valid) return;
            try
            {
                bool stateEvent = eventPtr.IsA<StateEvent>() || eventPtr.IsA<DeltaStateEvent>();
                if (device is Gamepad gamepad && stateEvent && IsAvailable(gamepad))
                {
                    RefreshBindings();
                    var pad = GetPadState(gamepad);
                    bool active = pad.Observe(eventPtr, out uint newlyPressed);
                    if (_focused && active)
                    {
                        if (_lastUsedPad != gamepad)
                        {
                            // A new press can switch pads. Holds from before the switch must rearm.
                            pad.ResetGestures(Bindings, newlyPressed);
                            _repeat.Reset();
                            _pendingTextButtons = 0;
                        }
                        _lastUsedPad = gamepad;
                        RecordActivity(InputActivity.GamepadActivity);
                    }

                    if (_enabled && _focused && ReferenceEquals(gamepad, ActivePad))
                    {
                        SampleGestures(pad, newlyPressed, ToMilliseconds(eventPtr.time));
                        if (_gamepadTextInputOpen()) _pendingTextButtons |= newlyPressed;
                    }

                    // Apply the gate before Unity delivers the first gamepad event that opens a mod window.
                    UpdateGate((_pendingPresses & WindowActions) != 0 && !_textInputOpen());
                    if (_blockingPad)
                    {
                        pad.BlockHeldControls();
                        eventPtr.handled = true;
                    }
                    else pad.FilterCapturedControls(eventPtr);
                }
                else if (_focused && (device is Keyboard || device is Mouse) &&
                    ((stateEvent && HasChangedControls(eventPtr, device)) || eventPtr.IsA<TextEvent>()))
                {
                    RecordActivity(InputActivity.KeyboardOrMouseActivity);
                    UpdateGate();
                }
            }
            catch (Exception ex) { RecoverFromError(ex); }
        }

        private static bool HasChangedControls(InputEventPtr eventPtr, InputDevice device)
        {
            foreach (var control in eventPtr.EnumerateChangedControls(device))
            {
                // Mouse delta/scroll are reset at the start of each update. A zero is not off-device activity.
                if (device is Mouse mouse && (control.parent == mouse.delta || control.parent == mouse.scroll) &&
                    control is AxisControl axis && axis.ReadValueFromEvent(eventPtr) == 0f) continue;
                return true;
            }
            return false;
        }

        private void OnDeviceChange(InputDevice device, InputDeviceChange change)
        {
            if (!(device is Gamepad pad) || (change != InputDeviceChange.Removed && change != InputDeviceChange.Disconnected &&
                change != InputDeviceChange.Disabled)) return;

            _pads.Remove(pad);
            if (_lastUsedPad != pad && HasGamepad) return;
            _lastUsedPad = null;
            _device = new ActiveInputDeviceModel();
            if (Keyboard.current != null || Mouse.current != null) RecordActivity(InputActivity.KeyboardOrMouseActivity);
            ResetGestures();
            SyncGate();
        }

        private void UpdateGate(bool openingWindow = false)
        {
            bool panelOwnsPad = _enabled && _focused && HasGamepad && IsGamepadActive && (_panelOpen() || openingWindow);
            bool blockPad = panelOwnsPad || (_focused && UiInputGate.TextInputActive);
            if (blockPad && !_blockingPad)
            {
                foreach (var device in Gamepad.all)
                {
                    if (!device.enabled) continue;
                    GetPadState(device).BlockHeldControls();
                    // Cancel game actions that were already held before the panel opened.
                    InputSystem.ResetDevice(device);
                }
            }
            _blockingPad = blockPad;
            _gate.Update(panelOwnsPad);
        }

        private void SampleGestures(PadState pad, uint newlyPressed, long now)
        {
            // Diagnostics gets first use of a shared PanelToggle button. Use the single button on release.
            var diagnostics = Bindings.Diagnostics;
            SampleAction(pad, GamepadAction.Diagnostics, diagnostics, newlyPressed, now);
            foreach (var action in Actions)
            {
                if (action == GamepadAction.Diagnostics) continue;
                var binding = Bindings.GetBinding(action);
                bool sharedPanelButton = action == GamepadAction.PanelToggle && binding != null && !binding.SecondButton.HasValue &&
                    diagnostics?.SecondButton != null && (Mask(diagnostics) & Bit(binding.Button)) != 0;
                SampleAction(pad, action, binding, newlyPressed, now, sharedPanelButton);
            }
        }

        private void SampleAction(PadState pad, GamepadAction action, GamepadBinding binding, uint newlyPressed, long now,
            bool sharedPanelButton = false)
        {
            if (binding == null) return;
            var gesture = pad.Gestures[(int)action];
            bool available = _canUseAction(action) && (!sharedPanelButton || !pad.Gestures[(int)GamepadAction.Diagnostics].IsArmed);
            if (gesture.Sample(binding.IsDown(pad.IsButtonDown), available, binding.HoldMs, now, sharedPanelButton && binding.HoldMs == 0))
                _pendingPresses |= Bit(action);

            if (!available) return;
            uint buttons = Mask(binding);
            if (action is GamepadAction.PanelToggle or GamepadAction.Diagnostics)
            {
                if (gesture.IsArmed) pad.CaptureButtons(buttons);
            }
            else if (action is GamepadAction.GatherAccept or GamepadAction.JoinRequestApprove or GamepadAction.JoinRequestReject)
            {
                // A prompt owns the buttons of its gesture from the initial press, including a configured hold.
                pad.CaptureButtons(gesture.IsArmed ? buttons : newlyPressed & buttons);
            }
        }

        private void ResetGestures()
        {
            _pendingPresses = _framePresses = 0;
            _pendingTextButtons = _frameTextButtons = 0;
            _repeat.Reset();
            Direction = null;
            foreach (var pad in _pads.Values) pad.ResetGestures(Bindings);
        }

        private PadState GetPadState(Gamepad gamepad)
        {
            if (_pads.TryGetValue(gamepad, out var state)) return state;
            state = new PadState(gamepad, Bindings);
            _pads.Add(gamepad, state);
            return state;
        }

        private static long ToMilliseconds(double time) => Math.Max(0, (long)(time * 1000));
        private static uint Bit(GamepadAction action) => 1u << (int)action;
        private static uint Bit(GamepadButton button) => 1u << (int)button;
        private static uint Mask(GamepadBinding binding) => Bit(binding.Button) |
            (binding.SecondButton.HasValue ? Bit(binding.SecondButton.Value) : 0);

        private sealed class PadState
        {
            // Input System has already applied the layout's stick dead zone. Use the game's movement
            // threshold for activity, and the separate Core dead zone for UI direction repeat.
            private const float StickActivitySqr = 0.05f * 0.05f;
            private readonly Gamepad _gamepad;
            private readonly ButtonControl[] _buttons = new ButtonControl[Buttons.Length];
            private uint _pressedButtons;
            private uint _engagedButtons;
            private uint _capturedButtons;
            private bool _capturedLeftStick;
            private bool _capturedRightStick;
            private Vector2 _rightStick;
            private Vector2 _lastActiveLeftStick;
            private Vector2 _lastActiveRightStick;

            public GamepadDeviceFamily Family { get; }
            public string Name { get; }
            public GamepadGestureState[] Gestures { get; } = new GamepadGestureState[Actions.Length];
            public Func<GamepadButton, bool> IsButtonDown { get; }
            public Vector2 LeftStick { get; private set; }
            public GamepadDirection? DpadDirection =>
                IsButtonDown(GamepadButton.DpadUp) ? GamepadDirection.Up :
                IsButtonDown(GamepadButton.DpadDown) ? GamepadDirection.Down :
                IsButtonDown(GamepadButton.DpadLeft) ? GamepadDirection.Left :
                IsButtonDown(GamepadButton.DpadRight) ? GamepadDirection.Right : (GamepadDirection?)null;

            public PadState(Gamepad gamepad, GamepadBindings bindings)
            {
                _gamepad = gamepad;
                var description = gamepad.description;
                Family = GamepadDeviceFamilyDetector.Detect(gamepad.layout, description.manufacturer, description.product,
                    gamepad.displayName, gamepad.name, gamepad.GetType().Name, description.interfaceName);
                Name = string.IsNullOrWhiteSpace(description.product) ? gamepad.displayName : description.product;
                if (string.IsNullOrWhiteSpace(Name)) Name = gamepad.name;
                IsButtonDown = button => (_pressedButtons & Bit(button)) != 0;
                foreach (var button in Buttons)
                {
                    var control = GetControl(gamepad, button);
                    _buttons[(int)button] = control;
                    if (control != null) SetButton(button, control, control.ReadValue());
                }
                _lastActiveLeftStick = LeftStick = gamepad.leftStick?.ReadValue() ?? Vector2.zero;
                _lastActiveRightStick = _rightStick = gamepad.rightStick?.ReadValue() ?? Vector2.zero;
                foreach (var action in Actions) Gestures[(int)action] = new GamepadGestureState();
                ResetGestures(bindings);
            }

            public void ResetGestures(GamepadBindings bindings, uint newlyPressed = 0)
            {
                uint heldButtons = _pressedButtons & ~newlyPressed;
                foreach (var action in Actions)
                {
                    var binding = bindings.GetBinding(action);
                    uint mask = binding == null ? 0 : Mask(binding);
                    Gestures[(int)action].Reset(mask != 0 && (heldButtons & mask) == mask);
                }
            }

            public bool Observe(InputEventPtr eventPtr, out uint newlyPressed)
            {
                uint previous = _pressedButtons;
                foreach (var button in Buttons)
                {
                    var control = _buttons[(int)button];
                    if (control != null && control.ReadValueFromEvent(eventPtr, out float value)) SetButton(button, control, value);
                }
                newlyPressed = _pressedButtons & ~previous;
                LeftStick = ReadStick(_gamepad.leftStick, eventPtr, LeftStick);
                _rightStick = ReadStick(_gamepad.rightStick, eventPtr, _rightStick);
                bool leftMoved = StickMoved(LeftStick, ref _lastActiveLeftStick);
                bool rightMoved = StickMoved(_rightStick, ref _lastActiveRightStick);
                return newlyPressed != 0 || leftMoved || rightMoved;
            }

            public void CaptureButtons(uint mask) => _capturedButtons |= mask & _engagedButtons;

            public void BlockHeldControls()
            {
                _capturedButtons = _engagedButtons;
                _capturedLeftStick = LeftStick.sqrMagnitude > 0f;
                _capturedRightStick = _rightStick.sqrMagnitude > 0f;
            }

            public void FilterCapturedControls(InputEventPtr eventPtr)
            {
                // Neutralize only captured controls, so a fresh press or movement can pass through after closing.
                if (_capturedButtons != 0)
                {
                    foreach (var button in Buttons)
                        if ((_capturedButtons & Bit(button)) != 0) _buttons[(int)button]?.ResetToDefaultStateInEvent(eventPtr);
                    _capturedButtons &= _engagedButtons;
                }
                if (_capturedLeftStick) ResetStick(_gamepad.leftStick, eventPtr);
                if (_capturedRightStick) ResetStick(_gamepad.rightStick, eventPtr);
                _capturedLeftStick &= LeftStick.sqrMagnitude > 0f;
                _capturedRightStick &= _rightStick.sqrMagnitude > 0f;
            }

            private void SetButton(GamepadButton button, ButtonControl control, float value)
            {
                uint bit = Bit(button);
                _pressedButtons = value >= control.pressPointOrDefault ? _pressedButtons | bit : _pressedButtons & ~bit;
                // Keep analog triggers suppressed until release, even below their press threshold.
                bool engaged = value >= control.pressPointOrDefault ||
                    ((button is GamepadButton.LeftTrigger or GamepadButton.RightTrigger) && value > 0.01f);
                _engagedButtons = engaged ? _engagedButtons | bit : _engagedButtons & ~bit;
            }

            private static Vector2 ReadStick(StickControl stick, InputEventPtr eventPtr, Vector2 previous)
            {
                if (stick == null) return Vector2.zero;
                if (stick.ReadValueFromEvent(eventPtr, out Vector2 value)) return value;
                if (stick.x != null && stick.x.ReadValueFromEvent(eventPtr, out float x)) previous.x = x;
                if (stick.y != null && stick.y.ReadValueFromEvent(eventPtr, out float y)) previous.y = y;
                return previous;
            }

            private static bool StickMoved(Vector2 current, ref Vector2 lastActivity)
            {
                if (current.sqrMagnitude <= StickActivitySqr)
                {
                    lastActivity = Vector2.zero;
                    return false;
                }
                if (lastActivity.sqrMagnitude > StickActivitySqr && (current - lastActivity).sqrMagnitude <= StickActivitySqr)
                    return false;

                lastActivity = current;
                return true;
            }

            private static void ResetStick(StickControl stick, InputEventPtr eventPtr)
            {
                if (stick == null || stick.ResetToDefaultStateInEvent(eventPtr)) return;
                stick.x?.ResetToDefaultStateInEvent(eventPtr);
                stick.y?.ResetToDefaultStateInEvent(eventPtr);
            }

            private static ButtonControl GetControl(Gamepad pad, GamepadButton button) => button switch
            {
                GamepadButton.South => pad.buttonSouth,
                GamepadButton.East => pad.buttonEast,
                GamepadButton.West => pad.buttonWest,
                GamepadButton.North => pad.buttonNorth,
                GamepadButton.LeftShoulder => pad.leftShoulder,
                GamepadButton.RightShoulder => pad.rightShoulder,
                GamepadButton.LeftStickClick => pad.leftStickButton,
                GamepadButton.RightStickClick => pad.rightStickButton,
                GamepadButton.DpadUp => pad.dpad?.up,
                GamepadButton.DpadDown => pad.dpad?.down,
                GamepadButton.DpadLeft => pad.dpad?.left,
                GamepadButton.DpadRight => pad.dpad?.right,
                GamepadButton.Start => pad.startButton,
                GamepadButton.Select => pad.selectButton,
                GamepadButton.LeftTrigger => pad.leftTrigger,
                GamepadButton.RightTrigger => pad.rightTrigger,
                _ => throw new ArgumentOutOfRangeException(nameof(button))
            };
        }
    }
}
