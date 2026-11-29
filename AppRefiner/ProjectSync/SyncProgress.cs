namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// Progress of a long sync step (project sync, reference discovery, writing references), for a
    /// progress dialog.
    /// </summary>
    /// <param name="Phase">What is happening, e.g. "Syncing project".</param>
    /// <param name="Done">Items finished so far.</param>
    /// <param name="Total">Items in all, or 0 when not known in advance (the dialog shows a running count).</param>
    /// <param name="Current">The item being worked on, for display.</param>
    public readonly record struct SyncProgress(string Phase, int Done, int Total, string Current);
}
