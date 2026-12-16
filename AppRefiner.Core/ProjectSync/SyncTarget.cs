using AppRefiner.Database;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// The connection, project snapshot and folder a sync works on. In AppRefiner, <c>SyncTargets.Resolve</c> makes one
    /// for an App Designer.
    /// </summary>
    public sealed record SyncTarget(IDataManager DataManager, LiveProjectState State, SyncContext Context)
    {
        public string Root => SyncPaths.ProjectRoot(Context.BaseDirectory, Context.DbName, Context.Oprid, State.Name);
    }
}
