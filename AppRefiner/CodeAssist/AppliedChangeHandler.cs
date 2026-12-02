namespace AppRefiner.CodeAssist
{
    /// <summary>A change review just put into an App Designer editor, unsaved.</summary>
    /// <param name="Path">The session file, relative to the session folder.</param>
    /// <param name="Target">The definition the editor shows.</param>
    /// <param name="Editor">The editor holding the applied text (null if AppRefiner lost track of it).</param>
    public sealed record AppliedChange(CodeAssistSession Session, string Path, IEditorTarget Target, ScintillaEditor? Editor);

    /// <summary>What happens to a change after it's applied to the editor.</summary>
    public interface IAppliedChangeHandler
    {
        /// <summary>
        /// Called on AppRefiner's UI thread once per applied change, after it's recorded as Applied (with
        /// its definition stamp) in review-state.json. Returns a line for the review window, or null.
        /// A save made here is read back like any App Designer save.
        /// </summary>
        Task<string?> AfterAppliedAsync(AppliedChange change);
    }

    /// <summary>
    /// The step after "applied to the editor". AppRefiner never saves to the database: the default
    /// leaves the change unsaved for the developer to check and save in App Designer, which reads it
    /// back. Another build can put its own handler in <see cref="Current"/> at startup; there is no
    /// setting for it.
    /// </summary>
    public static class AppliedChangeHandler
    {
        public static IAppliedChangeHandler Current { get; set; } = new LeaveUnsaved();

        /// <summary>Runs <see cref="Current"/>; a failure is logged and reported, never thrown.</summary>
        internal static async Task<string?> AfterAppliedAsync(AppliedChange change)
        {
            try
            {
                return await Current.AfterAppliedAsync(change);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: after-apply step for {change.Path} failed");
                return $"After applying {change.Target.Display}: {ex.Message}";
            }
        }

        private sealed class LeaveUnsaved : IAppliedChangeHandler
        {
            public Task<string?> AfterAppliedAsync(AppliedChange change) => Task.FromResult<string?>(null);
        }
    }
}
