using System;
using HarmonyLib;
using InariOnline.Core.Input;
using InariOnline.Game.Input;

namespace InariOnline.Mod
{
    internal sealed class GamepadInputGate : IDisposable
    {
        private static readonly InputLockState ControllerLock = new InputLockState();
        private static Action<PlayerInputController> _releaseThrowTrigger;
        private static PlayerInputController _lockedController;
        private static int _panelHolds;
        private static bool _modWrite;
        private static bool _tracksNativeLocks;

        private bool _holdingPanel;

        public void Update(bool blockInput)
        {
            if (_holdingPanel != blockInput)
            {
                _holdingPanel = blockInput;
                _panelHolds += blockInput ? 1 : -1;
            }
            Sync();
        }

        public void Dispose() => Update(false);

        internal static void Install(Harmony harmony)
        {
            var controller = typeof(PlayerInputController);
            var gate = typeof(GamepadInputGate);
            var release = AccessTools.Method(controller, "HandleGamePadThrowNShurikenMoveCanceled");
            _releaseThrowTrigger = (Action<PlayerInputController>)release?.CreateDelegate(typeof(Action<PlayerInputController>));
            harmony.Patch(AccessTools.PropertyGetter(controller, nameof(PlayerInputController.IsInputable)),
                postfix: new HarmonyMethod(gate, nameof(ReadNativeInputable)));
            harmony.Patch(AccessTools.Method(controller, nameof(PlayerInputController.SetMaintainInput)),
                postfix: new HarmonyMethod(gate, nameof(ObserveMaintainInput)));
            harmony.Patch(AccessTools.Method(controller, nameof(PlayerInputController.SetInputable), new[] { typeof(bool) }),
                prefix: new HarmonyMethod(gate, nameof(PreserveNativeInputLock)));
            _tracksNativeLocks = true;
        }

        internal static void Sync()
        {
            var controller = _tracksNativeLocks && (UiInputGate.TextInputActive || _panelHolds > 0) ? LocalController() : null;
            if (ReferenceEquals(_lockedController, controller)) return;

            var previous = _lockedController;
            _lockedController = null;
            if (ControllerLock.Release() && previous != null)
                WriteInputable(previous, true);

            if (controller == null) return;
            ControllerLock.Hold(controller.IsInputable);
            _lockedController = controller;
            if (!ControllerLock.NativeInputable) return;

            // The native trigger release handler only clears its latch while input is enabled.
            if (controller.LeftTriggerPressed) _releaseThrowTrigger?.Invoke(controller);
            WriteInputable(controller, false);
        }

        private static PlayerInputController LocalController()
        {
            var game = Singleton<GameManager>.Instance;
            var player = game != null ? game.PlayerStateMachine : null;
            var controller = player != null ? player.InputController : null;
            return controller != null ? controller : null;
        }

        private static void WriteInputable(PlayerInputController controller, bool inputable)
        {
            _modWrite = true;
            try { controller.SetInputable(inputable); }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning($"[Input] Could not set player input to {inputable}: {ex.Message}"); }
            finally { _modWrite = false; }
        }

        private static void ReadNativeInputable(PlayerInputController __instance, ref bool __result)
        {
            // Native cutscene locks take their own snapshot through this getter.
            // PlayerInputController's handlers use the backing field set to false.
            if (ReferenceEquals(_lockedController, __instance)) __result = ControllerLock.NativeInputable;
        }

        private static void ObserveMaintainInput(PlayerInputController __instance)
        {
            // SetMaintainInput writes the backing field directly for scripted movement.
            if (ReferenceEquals(_lockedController, __instance)) ControllerLock.SetNativeInputable(false);
        }

        private static void PreserveNativeInputLock(PlayerInputController __instance, ref bool __0)
        {
            if (_modWrite || !ReferenceEquals(_lockedController, __instance)) return;
            ControllerLock.SetNativeInputable(__0);
            __0 = false;
        }
    }
}
