namespace AppRefiner.LiveProject.Recovery
{
    public enum RecoveryActionKind
    {
        /// <summary>Add the item back (it was added and not saved).</summary>
        AddBack,
        /// <summary>Remove the item again (it was removed and not saved).</summary>
        RemoveAgain,
        /// <summary>The project already has the change; optionally put the recorded Upgrade values back.</summary>
        AlreadyDone,
        /// <summary>A removal of an item the project doesn't have: nothing to do.</summary>
        NotInProject,
        /// <summary>The target project isn't open yet, so its current state is unknown.</summary>
        Pending,
    }

    /// <summary>What recovery would do with one snapshot item, against the project as it is now.</summary>
    public sealed class RecoveryAction
    {
        public RecoveryAction(RecoveryItem item, RecoveryActionKind kind, string note, bool selected)
        {
            Item = item;
            Kind = kind;
            Note = note;
            Selected = selected;
        }

        public RecoveryItem Item { get; }
        public RecoveryActionKind Kind { get; }
        public string Note { get; }

        /// <summary>Whether to apply it. AlreadyDone actions start unselected (only Upgrade values would change).</summary>
        public bool Selected { get; set; }

        public bool CanApply => Kind is RecoveryActionKind.AddBack or RecoveryActionKind.RemoveAgain
            or RecoveryActionKind.AlreadyDone or RecoveryActionKind.Pending;

        public string KindText => Kind switch
        {
            RecoveryActionKind.AddBack => "Add back",
            RecoveryActionKind.RemoveAgain => "Remove again",
            RecoveryActionKind.AlreadyDone => "Already done",
            RecoveryActionKind.NotInProject => "Nothing to do",
            _ => Item.IsRemoval ? "Remove again" : "Add back",
        };
    }

    public static class RecoveryPlanner
    {
        /// <summary>
        /// Plans each snapshot item against <paramref name="current"/>, or as <see cref="RecoveryActionKind.Pending"/>
        /// when it's null (the snapshot's project will be opened first).
        /// </summary>
        public static List<RecoveryAction> Plan(RecoverySnapshot snapshot, LiveProjectState? current) =>
            snapshot.Items.Select(item => PlanItem(item, current)).ToList();

        private static RecoveryAction PlanItem(RecoveryItem item, LiveProjectState? current)
        {
            string upgrade = item.Attrs is { } a ? $"upgrade action: {LiveProjectItemAttrs.ActionName(a.UpgradeAction)}" : "";
            if (current == null)
                return new RecoveryAction(item, RecoveryActionKind.Pending,
                    item.IsRemoval ? "skipped if the project no longer has it" : "skipped if the project already has it", true);

            var keys = item.LiveKeys();
            var now = current.Items.FirstOrDefault(i => i.SameDefinition(item.ObjectType, keys));

            if (item.IsRemoval)
            {
                if (now == null) return new RecoveryAction(item, RecoveryActionKind.NotInProject, "the project doesn't have it", false);
                if (now.Status == LiveProjectItemStatus.RemovedUnsaved)
                    return new RecoveryAction(item, RecoveryActionKind.AlreadyDone, "already removed", false);
                return new RecoveryAction(item, RecoveryActionKind.RemoveAgain, "", true);
            }

            if (now == null) return new RecoveryAction(item, RecoveryActionKind.AddBack, upgrade, true);
            if (now.Status == LiveProjectItemStatus.RemovedUnsaved)
                return new RecoveryAction(item, RecoveryActionKind.AddBack, $"un-remove; {upgrade}", true);

            // Present already: only the Upgrade values could still differ (e.g. a Delete item
            // re-added by hand as Copy).
            var recorded = item.LiveAttrs();
            if (recorded.Valid && now.Attrs.Valid &&
                (recorded.UpgradeAction != now.Attrs.UpgradeAction || recorded.TakeAction != now.Attrs.TakeAction))
                return new RecoveryAction(item, RecoveryActionKind.AlreadyDone,
                    $"in the project as {now.Attrs.Describe()}; select to set it back to {recorded.Describe()}", false);
            return new RecoveryAction(item, RecoveryActionKind.AlreadyDone, "already in the project", false);
        }

        /// <summary>
        /// Applies the selected actions in order. Stops early if the hook reports the write path
        /// doesn't work on this build. Returns each attempted action with its result.
        /// </summary>
        public static async Task<List<(RecoveryAction Action, ProjectOperationResult Result)>> ApplyAsync(
            AppDesignerProcess appDesigner, IEnumerable<RecoveryAction> actions)
        {
            var results = new List<(RecoveryAction, ProjectOperationResult)>();
            foreach (var action in actions.Where(a => a.Selected && a.CanApply))
            {
                var item = action.Item;
                var result = item.IsRemoval
                    ? await appDesigner.RemoveProjectItemAsync(item.ObjectType, item.LiveKeys())
                    : await appDesigner.RestoreProjectItemAsync(item.ObjectType, item.LiveKeys(), item.LiveAttrs());
                results.Add((action, result));
                Debug.Log($"ProjectRecovery: {action.KindText} {item.ObjectTypeName} {item.DisplayName()}: {result.Status} {result.Error}");
                if (result.Status is LiveProjectStatus.Unsupported or LiveProjectStatus.Fault) break;
            }
            return results;
        }
    }
}
