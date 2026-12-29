using AppRefiner.Database;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.LiveProject
{
    /// <summary>A definition a project needs because of another item in it.</summary>
    public sealed record RequiredItem(int ObjectType, string Description, IReadOnlyList<LiveProjectKey> Keys);

    /// <summary>The rules of <see cref="RequiredItems"/>, each switched on or off by the user.</summary>
    [Flags]
    public enum RequiredItemKinds
    {
        None = 0,
        /// <summary>An app class's packages.</summary>
        AppPackages = 1,
        /// <summary>The record of a view's SQL.</summary>
        ViewRecords = 2,
        /// <summary>The parent folders of a content reference or folder.</summary>
        PortalFolders = 4,
    }

    /// <summary>
    /// The definitions App Designer leaves out when an item is inserted into a project, but which
    /// the item needs to be copied to another database. One rule per object type:
    /// an app class needs its packages, view SQL its record, a portal registry entry its folders.
    /// </summary>
    public static class RequiredItems
    {
        private const string ViewSqlType = "2";

        /// <summary>The rule that covers <paramref name="item"/>, or None.</summary>
        public static RequiredItemKinds KindOf(LiveProjectItem item) => item.ObjectType switch
        {
            ProjectObjectType.AppPackagePeopleCode => RequiredItemKinds.AppPackages,
            ProjectObjectType.Sql when KeyValue(item, PSCLASSID.SQLTYPE) == ViewSqlType => RequiredItemKinds.ViewRecords,
            ProjectObjectType.PortalRegistry => RequiredItemKinds.PortalFolders,
            _ => RequiredItemKinds.None,
        };

        /// <summary>Whether <see cref="For"/> has to read the database for this item.</summary>
        public static bool NeedsDatabase(LiveProjectItem item) => KindOf(item) == RequiredItemKinds.PortalFolders;

        /// <summary>
        /// What <paramref name="item"/> needs, in the order to insert it (outermost parent first),
        /// whether or not the project already has it. Empty if no rule covers the item.
        /// </summary>
        /// <param name="dataManager">Required when <see cref="NeedsDatabase"/> is true.</param>
        public static IReadOnlyList<RequiredItem> For(LiveProjectItem item, IDataManager? dataManager) => KindOf(item) switch
        {
            RequiredItemKinds.AppPackages => Packages(item),
            RequiredItemKinds.ViewRecords => ViewRecord(item),
            RequiredItemKinds.PortalFolders when dataManager != null => PortalFolders(item, dataManager),
            _ => Array.Empty<RequiredItem>(),
        };

        /// <summary>
        /// Whether the project has the definition. One the user removed (not saved yet) counts as
        /// present: that was deliberate.
        /// </summary>
        public static bool IsPresent(LiveProjectState snap, RequiredItem required) =>
            snap.Items.Any(i => i.ObjectType == required.ObjectType && i.HasKeys(required.Keys));

        private static string KeyValue(LiveProjectItem item, PSCLASSID id) =>
            item.Keys.FirstOrDefault(k => k.ClassId == (int)id).Value?.Trim() ?? string.Empty;

        private static IReadOnlyList<RequiredItem> Packages(LiveProjectItem item)
        {
            var segments = AppPackagePaths.PackageSegments(item.Keys);
            if (segments == null)
            {
                Debug.Log($"RequiredItems: unrecognised app class keys [{LiveProjectKeyText.Format(item.Keys)}]");
                return Array.Empty<RequiredItem>();
            }
            return segments.Select((_, depth) => new RequiredItem(ProjectObjectType.AppPackage,
                "package " + string.Join(":", segments.Take(depth + 1)),
                AppPackagePaths.PackageKeys(segments, depth))).ToList();
        }

        // View text is stored under the record's own name (SQLTYPE 2).
        private static IReadOnlyList<RequiredItem> ViewRecord(LiveProjectItem item)
        {
            string name = KeyValue(item, PSCLASSID.SQL);
            if (name.Length == 0) return Array.Empty<RequiredItem>();
            return new[]
            {
                new RequiredItem(ProjectObjectType.Record, "record " + name, new[] { new LiveProjectKey((int)PSCLASSID.RECORD, name) }),
            };
        }

        // Keys: portal, C (content reference) or F (folder), object name.
        private static IReadOnlyList<RequiredItem> PortalFolders(LiveProjectItem item, IDataManager dataManager)
        {
            if (item.Keys.Count < 3) return Array.Empty<RequiredItem>();
            string portal = item.Keys[0].Value.Trim();
            var folders = PortalRegistryLayout.ParentFolders(dataManager, portal, item.Keys[1].Value.Trim(), item.Keys[2].Value.Trim());
            return folders.Select(folder => new RequiredItem(ProjectObjectType.PortalRegistry, $"portal folder {portal}.{folder}", new[]
            {
                new LiveProjectKey(item.Keys[0].ClassId, portal),
                new LiveProjectKey(item.Keys[1].ClassId, "F"),
                new LiveProjectKey(item.Keys[2].ClassId, folder),
            })).ToList();
        }
    }
}
