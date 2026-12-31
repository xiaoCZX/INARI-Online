using HarmonyLib;
using InariOnline.Game.Input;

namespace InariOnline.Game.Patches
{
    /// <summary>点击联机面板按钮时不让鼠标左键同时触发游戏攻击。</summary>
    [HarmonyPatch(typeof(PlayerInputController), "HandleAttackPerformed")]
    internal static class Patch_PlayerInputController_AttackMouseHijack
    {
        private static bool Prefix() => !UiInputGate.LeftHijacked;
    }

    /// <summary>点击联机面板按钮时不让鼠标右键同时触发投掷/苦无瞬移。</summary>
    [HarmonyPatch(typeof(PlayerInputController), "HandleThrowPerformed")]
    internal static class Patch_PlayerInputController_ThrowMouseHijack
    {
        private static bool Prefix() => !UiInputGate.RightHijacked;
    }

    /// <summary>拦截文本输入和面板点击产生的游戏输入广播。</summary>
    [HarmonyPatch(typeof(InputManager), "PublishInputEvent")]
    internal static class Patch_InputManager_PublishInputEventHijack
    {
        private static bool Prefix(string __0)
        {
            if (UiInputGate.TextInputActive) return false;
            if ((__0 == "MS_Attack" || __0 == "Attack") && UiInputGate.LeftHijacked) return false;
            if ((__0 == "MS_Throw" || __0 == "Throw") && UiInputGate.RightHijacked) return false;
            return true;
        }
    }

    /// <summary>指针在联机面板上时，不把鼠标按键/滚轮传给游戏底层 UI（避免点穿到游戏菜单/按钮）。</summary>
    [HarmonyPatch(typeof(CustomUIInputModule), "ProcessMouseButtonEvents")]
    internal static class Patch_CustomUIInputModule_MouseButtonsHijack
    {
        private static bool Prefix() => !UiInputGate.PointerOverPanel;
    }

    [HarmonyPatch(typeof(CustomUIInputModule), "ProcessScrollEvents")]
    internal static class Patch_CustomUIInputModule_ScrollHijack
    {
        private static bool Prefix() => !UiInputGate.PointerOverPanel;
    }

    /// <summary>拦截进入本地角色状态机的输入，包括绕过 IsInputable 的 Move 和 RightStick。</summary>
    [HarmonyPatch(typeof(PlayerStateMachine), "InputActionEvent")]
    internal static class Patch_PlayerStateMachine_InputActionEventHijack
    {
        private static bool Prefix(PlayerStateMachine __instance, KeyType __0)
        {
            if (UiInputGate.TextInputActive)
            {
                var game = Singleton<GameManager>.Instance;
                if (game != null && ReferenceEquals(game.PlayerStateMachine, __instance)) return false;
            }
            if (__0 == KeyType.Attack && UiInputGate.LeftHijacked) return false;
            if (__0 == KeyType.Throw && UiInputGate.RightHijacked) return false;
            return true;
        }
    }

    /// <summary>若场景 UI 使用 InputSystemUIInputModule，指针在联机面板上时同样跳过其点击处理，避免点穿到游戏 UI。</summary>
    [HarmonyPatch(typeof(UnityEngine.InputSystem.UI.InputSystemUIInputModule), "Process")]
    internal static class Patch_InputSystemUIInputModule_ProcessHijack
    {
        private static bool Prefix() => !UiInputGate.PointerOverPanel;
    }
}
