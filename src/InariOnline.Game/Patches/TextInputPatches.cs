using System;
using HarmonyLib;
using InariOnline.Game.Input;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.UI;
using MethodBase = System.Reflection.MethodBase;

namespace InariOnline.Game.Patches
{
    [HarmonyPatch]
    internal static class Patch_InputActionState_GameTextInput
    {
        private static AccessTools.FieldRef<InputAction, int> _indexInState;

        private static MethodBase TargetMethod()
        {
            var assembly = typeof(InputAction).Assembly;
            var state = assembly.GetType("UnityEngine.InputSystem.InputActionState", throwOnError: true);
            var callbacks = assembly.GetType("UnityEngine.InputSystem.Utilities.CallbackArray`1", throwOnError: true)
                .MakeGenericType(typeof(Action<InputAction.CallbackContext>));
            _indexInState = AccessTools.FieldRefAccess<InputAction, int>("m_ActionIndexInState");
            return PatchRegistry.RequireTarget(state, "CallActionListeners", false, typeof(void),
                typeof(int), typeof(InputActionMap), typeof(InputActionPhase), callbacks.MakeByRefType(), typeof(string));
        }

        private static bool Prefix(int __0, InputActionMap __1, InputActionPhase __2)
        {
            // Release callbacks clear native held state. The local state machine and event bus still ignore them.
            if (!UiInputGate.TextInputActive || __2 == InputActionPhase.Canceled) return true;
            var game = Singleton<GameManager>.Instance;
            var actions = game != null ? game.InputManager?.InputActionAsset : null;
            if (actions == null || !ReferenceEquals(__1.asset, actions)) return true;
            if (__1.name != "UI") return false;

            // Input System indexes all actions in the asset consecutively, starting with the map's first action.
            // Native pointer UI can still receive clicks through the chat history. IMGUI uses its own event stream.
            var mapActions = __1.actions;
            if (mapActions.Count == 0) return false;
            int index = __0 - _indexInState(mapActions[0]);
            if ((uint)index >= (uint)mapActions.Count) return false;
            var action = mapActions[index];
            return action.activeControl?.device is Pointer &&
                action.name is "Point" or "Click" or "RightClick" or "MiddleClick" or "ScrollWheel";
        }
    }

    [HarmonyPatch(typeof(InputSystemUIInputModule), "ProcessNavigation")]
    internal static class Patch_InputSystemUIInputModule_TextNavigation
    {
        private static bool Prefix() => !UiInputGate.TextInputActive;
    }

    [HarmonyPatch(typeof(UIManager), "OnPausePerformed")]
    internal static class Patch_UIManager_TextPause
    {
        private static bool Prefix() => !UiInputGate.TextInputActive;
    }

    // QTEs and dialogue choices also poll buttons directly. Keep the reader's edge bookkeeping current.
    [HarmonyPatch(typeof(ActionPressReader), nameof(ActionPressReader.Sample))]
    internal static class Patch_ActionPressReader_TextInput
    {
        private static void Postfix(ref bool __0, ref bool __1, ref bool __2)
        {
            if (!UiInputGate.TextInputActive) return;
            __0 = __1 = __2 = false;
        }
    }

    // These two Update methods only handle the shop's legacy keyboard shortcuts.
    [HarmonyPatch(typeof(ShopUIController), "Update")]
    internal static class Patch_ShopUIController_TextInput
    {
        private static bool Prefix() => !UiInputGate.TextInputActive;
    }

    [HarmonyPatch(typeof(ShopInspectBubble), "Update")]
    internal static class Patch_ShopInspectBubble_TextInput
    {
        private static bool Prefix() => !UiInputGate.TextInputActive;
    }
}
