using HarmonyLib;
using InariOnline.Game.Input;
using UnityEngine;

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

    /// <summary>不向游戏事件总线广播被劫持的鼠标攻击/投掷输入事件。</summary>
    [HarmonyPatch(typeof(InputManager), "PublishInputEvent")]
    internal static class Patch_InputManager_PublishInputEventMouseHijack
    {
        private static bool Prefix(string key)
        {
            if (string.IsNullOrEmpty(key)) return true;
            if ((key == "MS_Attack" || key == "Attack") && UiInputGate.LeftHijacked) return false;
            if ((key == "MS_Throw" || key == "Throw") && UiInputGate.RightHijacked) return false;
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

    /// <summary>第三道保险：角色状态机收到 Attack/Throw 动作时，若鼠标点击正被联机 UI 劫持则直接忽略。</summary>
    [HarmonyPatch(typeof(PlayerStateMachine), "InputActionEvent")]
    internal static class Patch_PlayerStateMachine_InputActionEventMouseHijack
    {
        private static bool Prefix(KeyType keyType)
        {
            if (keyType == KeyType.Attack && UiInputGate.LeftHijacked) return false;
            if (keyType == KeyType.Throw && UiInputGate.RightHijacked) return false;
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
