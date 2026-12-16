namespace AppRefiner.LiveProject
{
    /// <summary>
    /// Where the open project comes from and goes to: App Designer's project window (through the hook) in AppRefiner,
    /// or the project definition itself (%Metadata) when there is no App Designer.
    /// </summary>
    public interface IProjectSource
    {
        /// <summary>The project as it is now, or null with why not in <paramref name="failure"/>.</summary>
        LiveProjectState? GetLiveProjectState(out string? failure);

        /// <summary>Adds the definition (<paramref name="objectType"/>, <paramref name="keys"/>) to the project.</summary>
        Task<ProjectOperationResult> RestoreProjectItemAsync(
            int objectType, IReadOnlyList<LiveProjectKey> keys,
            LiveProjectItemAttrs attrs = default, CancellationToken cancellationToken = default);
    }
}
