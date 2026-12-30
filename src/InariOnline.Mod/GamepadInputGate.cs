using System;
using HarmonyLib;

namespace InariOnline.Mod
{
    internal sealed class GamepadInputGate : IDisposable
    {
        private static GamepadInputGate _active;
        private PlayerInputController _controller;
        private bool _restoreInputable;
        private bool _changingInputable;

        public GamepadInputGate() => _active = this;

        public void Update(bool blockInput)
        {
            PlayerInputController controller = null;
            if (blockInput)
            {
                var game = Singleton<GameManager>.Instance;
                if (game != null && game.PlayerStateMachine != null)
                    controller = game.PlayerStateMachine.InputController;
            }

            if (ReferenceEquals(_controller, controller)) return;
            Restore();
            if (controller == null) return;

            _controller = controller;
            _restoreInputable = controller.IsInputable;
            if (!_restoreInputable) return;

            _changingInputable = true;
            try { controller.SetInputable(false); }
            finally { _changingInputable = false; }
        }

        private void Restore()
        {
            var controller = _controller;
            _controller = null;
            if (controller != null && _restoreInputable) controller.SetInputable(true);
        }

        public void Dispose()
        {
            try { Restore(); }
            finally { if (ReferenceEquals(_active, this)) _active = null; }
        }

        internal static void Install(Harmony harmony)
        {
            var setter = AccessTools.Method(typeof(PlayerInputController), nameof(PlayerInputController.SetInputable), new[] { typeof(bool) });
            harmony.Patch(setter, prefix: new HarmonyMethod(typeof(GamepadInputGate), nameof(PreserveNativeInputLock)));
        }

        private static void PreserveNativeInputLock(PlayerInputController __instance, ref bool __0)
        {
            var gate = _active;
            if (gate == null || gate._changingInputable || !ReferenceEquals(gate._controller, __instance)) return;

            // A scene, cutscene or death can change the native lock while the mod owns the controller.
            gate._restoreInputable = __0;
            __0 = false;
        }
    }
}
