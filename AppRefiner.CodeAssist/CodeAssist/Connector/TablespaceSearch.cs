using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Connector
{
    /// <summary>
    /// find_definitions' <c>tablespace</c> kind (only when asked for): the tablespaces App Designer offers (PSTBLSPCCAT, the
    /// list <see cref="Managed.RecordTablespaces"/> cleans) by name, for a record.yaml's <c>tablespace</c>. They have no
    /// description, so only 'name' finds them. Reads only.
    /// </summary>
    public static class TablespaceSearch
    {
        public const string Kind = "tablespace";

        /// <summary>
        /// The entries whose name matches <paramref name="name"/> (a prefix: % or * match anything, _ is literal; blank matches
        /// nothing), at most <paramref name="max"/>, by name; <paramref name="truncated"/> when there were more.
        /// </summary>
        public static List<(string Name, string DbName)> Find(IReadOnlyList<(string Name, string DbName)> list, string name, int max, out bool truncated)
        {
            truncated = false;
            string trimmed = (name ?? "").Trim();
            if (trimmed.Length == 0) return new();
            var pattern = new Regex("^" + string.Concat(trimmed.Select(c => c is '%' or '*' ? ".*" : Regex.Escape(c.ToString()))),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            var found = list.Where(e => pattern.IsMatch(e.Name)).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            truncated = found.Count > max;
            return found.Take(max).ToList();
        }
    }
}
