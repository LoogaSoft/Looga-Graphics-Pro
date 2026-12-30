using System;

namespace LoogaSoft.Setup.Editor
{
    /// <summary>The part of the project that a setup item changes. The setup goes through them in this order.</summary>
    public enum LoogaSetupSection
    {
        Project,
        Renderer,
        Scene
    }

    public enum LoogaSetupState
    {
        /// <summary>Nothing to do.</summary>
        Done,

        /// <summary>The setup of all items does this one too.</summary>
        Missing,

        /// <summary>The project has its own choice here. Only the button of the item changes it.</summary>
        Choice,

        /// <summary>The change is done and needs a restart of the editor.</summary>
        Restart,

        /// <summary>The item is possible after the restart of the editor.</summary>
        Waiting,

        /// <summary>The project or the scene has no use for this item now.</summary>
        NotUsed
    }

    /// <summary>The state of a setup item, with one short sentence for the user.</summary>
    public readonly struct LoogaSetupStatus
    {
        public readonly LoogaSetupState State;
        public readonly string Message;

        public LoogaSetupStatus(LoogaSetupState state, string message)
        {
            State = state;
            Message = message;
        }

        public static LoogaSetupStatus Done(string message) => new(LoogaSetupState.Done, message);
        public static LoogaSetupStatus Missing(string message) => new(LoogaSetupState.Missing, message);
        public static LoogaSetupStatus Choice(string message) => new(LoogaSetupState.Choice, message);
        public static LoogaSetupStatus Restart(string message) => new(LoogaSetupState.Restart, message);
        public static LoogaSetupStatus Waiting(string message) => new(LoogaSetupState.Waiting, message);
        public static LoogaSetupStatus NotUsed(string message) => new(LoogaSetupState.NotUsed, message);
    }

    /// <summary>One line of the setup window: a check, and the change that makes the check pass.</summary>
    public sealed class LoogaSetupItem
    {
        private readonly Func<LoogaSetupTarget, LoogaSetupStatus> _check;
        private readonly Action<LoogaSetupTarget> _apply;

        public LoogaSetupItem(LoogaSetupSection section, int order, string name, string action,
            Func<LoogaSetupTarget, LoogaSetupStatus> check, Action<LoogaSetupTarget> apply)
        {
            Section = section;
            Order = order;
            Name = name;
            Action = action;
            _check = check;
            _apply = apply;
        }

        public LoogaSetupSection Section { get; }

        /// <summary>The place in the section, from low to high.</summary>
        public int Order { get; }

        public string Name { get; }

        /// <summary>What the item changes, as an instruction: "Set the color space to Linear".</summary>
        public string Action { get; }

        /// <summary>The text of the button for a choice. The other states have a fixed text.</summary>
        public string ChoiceButton { get; set; } = "Change";

        /// <summary>The item needs the Universal Render Pipeline and its renderer.</summary>
        public bool NeedsRenderer { get; set; }

        public LoogaSetupStatus Check(LoogaSetupTarget target)
        {
            if (NeedsRenderer && !target.Renderer) return LoogaSetupStatus.NotUsed("Needs the Universal Render Pipeline first.");

            LoogaSetupStatus status = _check(target);
            bool waits = Section != LoogaSetupSection.Project && !LoogaSetup.CanDraw &&
                status.State is LoogaSetupState.Missing or LoogaSetupState.Choice;
            return waits ? LoogaSetupStatus.Waiting("Comes after the restart with Direct3D 12.") : status;
        }

        internal void Apply(LoogaSetupTarget target)
        {
            _apply(target);
        }
    }

    /// <summary>
    /// Adds items to the setup window. A package makes a class with this base and an empty constructor. The setup finds it, so
    /// no registration is necessary and a script reload has no extra work.
    /// </summary>
    public abstract class LoogaSetupProvider
    {
        public abstract LoogaSetupItem[] CreateItems();
    }
}
