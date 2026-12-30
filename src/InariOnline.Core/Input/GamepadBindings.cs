using System;
using System.Collections.Generic;

namespace InariOnline.Core.Input
{
    public enum GamepadAction
    {
        PanelToggle, Diagnostics, Confirm, Back, TabPrev, TabNext,
        GatherAccept, JoinRequestApprove, JoinRequestReject, VoicePushToTalk, SelfMute
    }

    [Flags]
    public enum GamepadBindingContext
    {
        Gameplay = 1,
        Panel = 2,
        GatherPrompt = 4,
        JoinRequest = 8
    }

    public readonly struct GamepadBindingConflict
    {
        public GamepadAction FirstAction { get; }
        public GamepadAction SecondAction { get; }
        public GamepadBindingContext Contexts { get; }
        public GamepadBinding Binding { get; }

        internal GamepadBindingConflict(GamepadAction firstAction, GamepadAction secondAction,
            GamepadBindingContext contexts, GamepadBinding binding)
        {
            FirstAction = firstAction;
            SecondAction = secondAction;
            Contexts = contexts;
            Binding = binding;
        }
    }

    [Serializable]
    public sealed class GamepadBindings
    {
        private const GamepadBindingContext AllContexts = GamepadBindingContext.Gameplay | GamepadBindingContext.Panel |
            GamepadBindingContext.GatherPrompt | GamepadBindingContext.JoinRequest;

        public GamepadBinding PanelToggle { get; set; } = new GamepadBinding(GamepadButton.Select);
        public GamepadBinding Diagnostics { get; set; } = new GamepadBinding(GamepadButton.Start, GamepadButton.Select);
        public GamepadBinding Confirm { get; set; } = new GamepadBinding(GamepadButton.South);
        public GamepadBinding Back { get; set; } = new GamepadBinding(GamepadButton.East);
        public GamepadBinding TabPrev { get; set; } = new GamepadBinding(GamepadButton.LeftShoulder);
        public GamepadBinding TabNext { get; set; } = new GamepadBinding(GamepadButton.RightShoulder);
        public GamepadBinding GatherAccept { get; set; } = new GamepadBinding(GamepadButton.North);
        public GamepadBinding JoinRequestApprove { get; set; } = new GamepadBinding(GamepadButton.North);
        public GamepadBinding JoinRequestReject { get; set; } = new GamepadBinding(GamepadButton.West);
        public GamepadBinding VoicePushToTalk { get; set; } = new GamepadBinding(GamepadButton.LeftShoulder);
        public GamepadBinding SelfMute { get; set; } = new GamepadBinding(GamepadButton.DpadDown);

        public GamepadBinding GetBinding(GamepadAction action) => action switch
        {
            GamepadAction.PanelToggle => PanelToggle,
            GamepadAction.Diagnostics => Diagnostics,
            GamepadAction.Confirm => Confirm,
            GamepadAction.Back => Back,
            GamepadAction.TabPrev => TabPrev,
            GamepadAction.TabNext => TabNext,
            GamepadAction.GatherAccept => GatherAccept,
            GamepadAction.JoinRequestApprove => JoinRequestApprove,
            GamepadAction.JoinRequestReject => JoinRequestReject,
            GamepadAction.VoicePushToTalk => VoicePushToTalk,
            GamepadAction.SelfMute => SelfMute,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        public static GamepadBindingContext GetContexts(GamepadAction action) => action switch
        {
            GamepadAction.PanelToggle or GamepadAction.Diagnostics => AllContexts,
            GamepadAction.Confirm or GamepadAction.TabPrev or GamepadAction.TabNext => GamepadBindingContext.Panel,
            GamepadAction.Back => GamepadBindingContext.Panel | GamepadBindingContext.GatherPrompt | GamepadBindingContext.JoinRequest,
            GamepadAction.GatherAccept => GamepadBindingContext.GatherPrompt,
            GamepadAction.JoinRequestApprove or GamepadAction.JoinRequestReject => GamepadBindingContext.JoinRequest,
            GamepadAction.VoicePushToTalk or GamepadAction.SelfMute => GamepadBindingContext.Gameplay,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        /// <summary>Reports identical single-button gestures in shared contexts. The caller can allow specific pairs.</summary>
        public IReadOnlyList<GamepadBindingConflict> FindConflicts(Predicate<GamepadBindingConflict> allowConflict = null)
        {
            var conflicts = new List<GamepadBindingConflict>();
            var actions = (GamepadAction[])Enum.GetValues(typeof(GamepadAction));
            for (int first = 0; first < actions.Length; first++)
            {
                var binding = GetBinding(actions[first]);
                if (binding == null || binding.SecondButton.HasValue) continue;

                for (int second = first + 1; second < actions.Length; second++)
                {
                    var contexts = GetContexts(actions[first]) & GetContexts(actions[second]);
                    if (contexts == 0 || !binding.Equals(GetBinding(actions[second]))) continue;
                    var conflict = new GamepadBindingConflict(actions[first], actions[second], contexts, binding);
                    if (allowConflict?.Invoke(conflict) != true) conflicts.Add(conflict);
                }
            }
            return conflicts;
        }
    }
}
