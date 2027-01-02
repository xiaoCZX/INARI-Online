using System.Reflection;
using DHUtil.Scenario;
using HarmonyLib;
using InariOnline.Game.Coop;
using UnityEngine;

namespace InariOnline.Game.Patches
{
    [HarmonyPatch]
    internal static class Patch_BossChallenge_Select
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeSelectUI), "StartSelected", false, typeof(void));
        private static bool Prefix(BossChallengeSelectUI __instance) => BossChallengeRuntime.HandleSelection(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_Entry
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(GameManager), nameof(GameManager.BossChallengeScene), false, typeof(void), typeof(string));
        private static bool Prefix(string __0) => BossChallengeRuntime.AllowNativeEntry(__0);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_Advance
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(GameManager), nameof(GameManager.MoveScene2NextStage), false, typeof(void), typeof(string), typeof(bool));
        private static bool Prefix(string __0) => BossChallengeRuntime.AllowNativeAdvance(__0);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_TravelTrigger
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(SceneMoveTrigger), "OnTriggerEnter2D", false, typeof(void), typeof(UnityEngine.Collider2D));
        private static bool Prefix(SceneMoveTrigger __instance, UnityEngine.Collider2D __0) =>
            BossChallengeRuntime.AllowTravelTrigger(__instance, __0);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_Intro
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossBlackboard), nameof(BossBlackboard.PlayIntroCutSceneAndBoss), false, typeof(void));
        private static bool Prefix(BossBlackboard __instance) => BossChallengeRuntime.AllowBossIntro(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_Start
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossBlackboard), "CommitBossStart", false, typeof(void));
        private static bool Prefix(BossBlackboard __instance) => BossChallengeRuntime.AllowBossIntro(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_AnimationReplay
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(CustomAnimator), nameof(CustomAnimator.ReplayCurrentClip), false, typeof(void));
        private static void Postfix(CustomAnimator __instance) => BossChallengeRuntime.NotifyAnimationReplay(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_TickStage
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeStage), "Update", false, typeof(void));
        private static bool Prefix() => !BossChallengeRuntime.IsGuestSave;
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_RecordStage
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeStage), "RecordClear", false, typeof(void));
        private static bool Prefix() => !BossChallengeRuntime.IsGuestSave;
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_CanRetry
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeTimer), "get_CanInteract", false, typeof(bool));
        private static bool Prefix(ref bool __result)
        {
            if (!BossChallengeRuntime.IsGuestSave) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_DefenceRebuild
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossDefenceUI), "RebuildSegments", false, typeof(void), typeof(float), typeof(float));
        private static void Prefix(ref float __0, ref float __1)
        {
            if (BossChallengeRuntime.IsGuestSave) BossChallengeRuntime.ClampDefenceUi(ref __0, ref __1);
        }
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_DefenceCount
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossDefenceUI), "SetActiveCount", false, typeof(void), typeof(int));
        private static void Prefix(ref int __0)
        {
            if (BossChallengeRuntime.IsGuestSave) __0 = BossChallengeRuntime.ClampDefenceSegmentCount(__0);
        }
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_Retry
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeTimer), "Restart", false, typeof(void));
        private static bool Prefix(BossChallengeTimer __instance) => BossChallengeRuntime.HandleTimerRestart(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_MarkCleared
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeRecord), nameof(BossChallengeRecord.MarkCleared), true, typeof(void), typeof(string));
        private static bool Prefix() => !BossChallengeRuntime.IsGuestSave;
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_SubmitTime
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeRecord), nameof(BossChallengeRecord.SubmitTime), true, typeof(void), typeof(string), typeof(float));
        private static bool Prefix() => !BossChallengeRuntime.IsGuestSave;
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_DeathMusic
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(PlayerDeadState), "StopBgmIfBossStarted", true, typeof(void));
        private static bool Prefix() => !BossChallengeRuntime.IsNetworkFight;
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_ExitMusic
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(BossChallengeBgmStopTrigger), "OnTriggerEnter2D", false, typeof(void), typeof(UnityEngine.Collider2D));
        private static bool Prefix() => !BossChallengeRuntime.IsNetworkFight;
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_DoorToggle
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(Door), nameof(Door.Toggle), false, typeof(void));
        private static bool Prefix(Door __instance) => BossChallengeRuntime.AllowDoorToggle(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_DeathRestart
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(GameRestartScenarioEvent), nameof(GameRestartScenarioEvent.StartScenario), true, typeof(void), typeof(GameRestartScenarioEvent));
        private static bool Prefix() => !BossChallengeRuntime.IsNetworkFight;
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_ReturnMainMenu
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(GameInGame2MainMenuScenarioEvent), nameof(GameInGame2MainMenuScenarioEvent.StartScenario), true, typeof(void), typeof(GameInGame2MainMenuScenarioEvent));
        private static bool Prefix() => BossChallengeRuntime.AllowMainMenuReturn();
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_BombSpawn
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(GameSequenceManager), nameof(GameSequenceManager.RegisterDynamicObject), false, typeof(void), typeof(InGameEntity));
        private static void Postfix(InGameEntity __0)
        {
            if (__0 is KanaeBomb bomb) BossChallengeHazards.Track(bomb);
        }
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_ChainBombSpawn
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(KanaeChainBomb), nameof(KanaeChainBomb.Init), false, typeof(void),
            typeof(InGameEntity), typeof(BossBlackboard), typeof(float), typeof(float), typeof(string),
            typeof(Vector3), typeof(Vector3), typeof(Vector3), typeof(float), typeof(bool));
        private static void Postfix(KanaeChainBomb __instance) => BossChallengeHazards.Track(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_AxeLaunch
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(KeeperAxe), nameof(KeeperAxe.Launch), false, typeof(void),
            typeof(DamageSender), typeof(Vector2), typeof(float), typeof(InGameEntity), typeof(float));
        private static void Postfix(KeeperAxe __instance, InGameEntity __3)
        {
            if (__3 is BossInGameEntity) BossChallengeHazards.TrackAxeLaunch(__instance);
        }
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_BombTick
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(KanaeBomb), "FixedUpdate", false, typeof(void));
        private static void Postfix(KanaeBomb __instance) => BossChallengeHazards.TickBombContact(__instance);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_PetalTargets
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(KanaePetalField), "get_IsPlayerDead", false, typeof(bool));
        private static void Postfix(ref bool __result)
        {
            if (__result && CombatSyncRuntime.HasLivingChallengeGuest()) __result = false;
        }
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_OrbWarning
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(KanaePetalField), nameof(KanaePetalField.AddOrbBurst), false, typeof(float),
            typeof(Vector2), typeof(float), typeof(float), typeof(float), typeof(KanaePetalBurst), typeof(InGameEntity),
            typeof(Transform), typeof(string), typeof(SfxCategory));
        private static void Postfix(KanaePetalField __instance, Vector2 __0, float __3, float __result) =>
            BossChallengeHazards.RecordOrb(__0, __3, __result - __instance.Now);
    }

    [HarmonyPatch]
    internal static class Patch_BossChallenge_PetalWarning
    {
        private static MethodBase TargetMethod() => PatchRegistry.RequireTarget(typeof(KanaePetalField), "DrawPetal", false, typeof(void),
            typeof(KanaePetalField).GetNestedType("Style", BindingFlags.NonPublic), typeof(Vector2), typeof(float), typeof(float),
            typeof(float), typeof(float), typeof(float), typeof(int), typeof(float), typeof(float), typeof(float));
        private static void Postfix(Vector2 __1, float __2, float __3, float __4, float __10) =>
            BossChallengeHazards.SampleArmedPetal(__1, __2, __3, __4, __10);
    }
}
