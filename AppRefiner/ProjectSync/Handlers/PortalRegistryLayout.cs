using AppRefiner.Database;
using AppRefiner.Database.Models;
using System.Data;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// Portal registry entries nested the way the portal is, by object name:
    /// <code>
    /// portal_registry/&lt;PORTAL&gt;/&lt;FOLDER&gt;/.../&lt;FOLDER&gt;/_folder.yaml   a folder
    /// portal_registry/&lt;PORTAL&gt;/&lt;FOLDER&gt;/.../&lt;CREF&gt;.yaml              a content reference
    /// </code>
    /// The folders come from each entry's PORTAL_PRNTOBJNAME chain up to the root folder, which
    /// isn't a level of its own. Moving an entry to another folder moves its file on the next sync.
    /// </summary>
    internal static class PortalRegistryLayout
    {
        public const string RootDir = "portal_registry";
        public const string FolderFileName = "_folder.yaml";

        private const int MaxDepth = 30;
        private static readonly string[] EntryKeys = { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" };

        /// <summary>Path without the parent folders: used only where the database isn't at hand.</summary>
        public static string FallbackPath(IReadOnlyList<string> keys) => PathFor(keys, Array.Empty<string>());

        public static string ResolvePath(IReadOnlyList<string> keys, IDataManager dataManager, GenericDefinition definition)
        {
            string portal = keys[0];
            var row = definition.Tables.FirstOrDefault(t => t.RecName.Equals("PSPRSMDEFN", StringComparison.OrdinalIgnoreCase))?.Rows.FirstOrDefault();
            if (row == null || !row.TryGetValue("portal_prntobjname", out var firstParent)) return FallbackPath(keys);

            var folders = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { keys[2] };
            string parent = firstParent.Trim();
            while (parent.Length > 0 && folders.Count < MaxDepth && seen.Add(parent))
            {
                string grandParent = ParentOf(dataManager, portal, parent) ?? string.Empty;
                if (grandParent.Length == 0) break; // the root folder isn't a level (also stops at a missing folder)
                folders.Insert(0, parent);
                parent = grandParent;
            }
            return PathFor(keys, folders);
        }

        private static string PathFor(IReadOnlyList<string> keys, IReadOnlyList<string> folders)
        {
            var segments = new List<string> { RootDir, keys[0] };
            segments.AddRange(folders);
            if (keys[1] == "F")
            {
                segments.Add(keys[2]);
                segments.Add(FolderFileName);
            }
            else
            {
                segments.Add(keys[2] + ".yaml");
            }
            return SyncPaths.Relative(segments.ToArray());
        }

        // Folder parents, cached briefly: a sync walks the same folders for every entry.
        private static readonly object CacheLock = new();
        private static readonly Dictionary<string, (DateTime At, IDataManager DataManager, string? Parent)> ParentCache = new();

        /// <summary>
        /// Drops the cached folder parents ("doesn't exist" included): something was just saved (a folder created, moved
        /// or deleted), so the next path is worked out from the database.
        /// </summary>
        internal static void ForgetParents()
        {
            lock (CacheLock) ParentCache.Clear();
        }

        /// <summary>The folder's own parent, "" for the root, null if the folder doesn't exist.</summary>
        private static string? ParentOf(IDataManager dataManager, string portal, string folder)
        {
            string key = portal + "\u0001" + folder;
            lock (CacheLock)
            {
                if (ParentCache.TryGetValue(key, out var hit) && ReferenceEquals(hit.DataManager, dataManager)
                    && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(60))
                    return hit.Parent;
            }
            DataTable rows = dataManager.QueryRecordRows("PSPRSMDEFN", string.Empty, EntryKeys, new[] { portal, "F", folder }, 1);
            string? parent = rows.Rows.Count > 0 ? DbValue.Text(rows.Rows[0], "PORTAL_PRNTOBJNAME") : null;
            lock (CacheLock) ParentCache[key] = (DateTime.UtcNow, dataManager, parent);
            return parent;
        }
    }
}
