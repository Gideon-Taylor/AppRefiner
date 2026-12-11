using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Data;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>
    /// find_definitions' <c>portal_folder</c> kind: a portal's folders (PSPRSMDEFN, PORTAL_REFTYPE 'F') by object name and/or
    /// label, each with the directory its content references go in under the sync layout (<see cref="PortalRegistryLayout"/>:
    /// the parent chain below the root folder). Folders aren't created from files, so this is how an agent finds where a new
    /// content reference file goes. Reads only: one keyed SELECT of the portal's folders, matched in memory.
    /// </summary>
    public static class PortalFolderSearch
    {
        public const string Kind = "portal_folder";
        public const string DefaultPortal = "EMPLOYEE";

        /// <summary>The most folders read from one portal.</summary>
        public const int MaxFolders = 50000;

        private const int MaxDepth = 30;

        public sealed record Match(string Portal, string Folder, string Label, string Parent, string CrefDirectory);

        /// <summary>
        /// The folders of <paramref name="portal"/> whose object name matches <paramref name="name"/> (a prefix: % or * match
        /// anything, _ is literal; blank matches all) and whose label contains <paramref name="label"/> (ignoring case; blank
        /// matches all), sorted by name, at most <paramref name="limit"/> (<paramref name="truncated"/> when there were more).
        /// </summary>
        public static List<Match> Find(IDataManager dataManager, string portal, string name, string label, int limit, out bool truncated)
        {
            portal = portal.Trim().ToUpperInvariant();
            DataTable rows = dataManager.QueryRecordRows("PSPRSMDEFN", string.Empty, new[] { "PORTAL_NAME", "PORTAL_REFTYPE" }, new[] { portal, "F" }, MaxFolders);
            var folders = rows.Rows.Cast<DataRow>()
                .Select(r => (Name: DbValue.Text(r, "PORTAL_OBJNAME").Trim(), Label: DbValue.Text(r, "PORTAL_LABEL").Trim(), Parent: DbValue.Text(r, "PORTAL_PRNTOBJNAME").Trim()))
                .Where(f => f.Name.Length > 0);
            return Shape(portal, folders, name, label, limit, out truncated);
        }

        /// <summary><see cref="Find"/> over folder rows already read (name, label, parent).</summary>
        public static List<Match> Shape(string portal, IEnumerable<(string Name, string Label, string Parent)> folders, string name, string label, int limit,
            out bool truncated)
        {
            var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var all = new List<(string Name, string Label, string Parent)>();
            foreach (var f in folders)
                if (parents.TryAdd(f.Name, f.Parent)) all.Add(f);

            var namePattern = NamePattern(name);
            string text = label.Trim();
            var matched = all
                .Where(f => namePattern == null || namePattern.IsMatch(f.Name))
                .Where(f => text.Length == 0 || f.Label.Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            truncated = matched.Count > limit;
            return matched.Take(limit).Select(f => new Match(portal, f.Name, f.Label, f.Parent, CrefDirectory(portal, f.Name, parents))).ToList();
        }

        /// <summary>
        /// The directory a content reference in <paramref name="folder"/> goes in: portal_registry/PORTAL, then the folder chain
        /// below the root folder (the folder itself included unless it's the root), as <see cref="PortalRegistryLayout"/> lays
        /// out a content reference whose parent is <paramref name="folder"/>.
        /// </summary>
        private static string CrefDirectory(string portal, string folder, IReadOnlyDictionary<string, string> parents)
        {
            var chain = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string current = folder;
            while (current.Length > 0 && chain.Count < MaxDepth && seen.Add(current))
            {
                // The root folder (no parent), or a folder missing from the portal, isn't a level.
                if (!parents.TryGetValue(current, out var parent) || parent.Length == 0) break;
                chain.Insert(0, current);
                current = parent;
            }
            var segments = new List<string> { PortalRegistryLayout.RootDir, portal };
            segments.AddRange(chain);
            return SyncPaths.Relative(segments.ToArray());
        }

        /// <summary>find_definitions' name rule as a regex: a prefix, % or * match anything, everything else literal; null for blank.</summary>
        private static Regex? NamePattern(string name)
        {
            string trimmed = name.Trim();
            if (trimmed.Length == 0) return null;
            string body = string.Concat(trimmed.Select(c => c is '%' or '*' ? ".*" : Regex.Escape(c.ToString())));
            return new Regex("^" + body, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
