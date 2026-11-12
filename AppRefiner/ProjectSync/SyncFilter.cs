using AppRefiner.Database;
using AppRefiner.Database.Models;

namespace AppRefiner.ProjectSync
{
    /// <summary>How a definition's name is tested against the sync prefixes.</summary>
    public enum PrefixRule
    {
        /// <summary>The name starts with a prefix.</summary>
        Name,
        /// <summary>
        /// A record: the name starts with a prefix, or with <c>FUNCLIB_</c>/<c>WEBLIB_</c> plus a
        /// prefix (function library and iScript records carry the prefix after those).
        /// </summary>
        Record,
        /// <summary>
        /// An HTML definition: the name starts with a prefix, or with <c>PT_RTE_CFG_</c> plus a
        /// prefix (rich text editor configurations carry the prefix after it).
        /// </summary>
        Html,
        /// <summary>No name to test (message catalog entries are numbered): always passes the prefix.</summary>
        Any,
    }

    /// <summary>
    /// What the filter needs to know about one definition: the name the prefix applies to
    /// (the package root for app classes, the record for record PeopleCode, the definition name
    /// otherwise) and how to read its LASTUPDOPRID.
    /// </summary>
    public sealed record SyncSubject(string Name, PrefixRule Rule, Func<IDataManager, string?> LastUpdOprid)
    {
        /// <summary>Other names that also pass the prefix for it (a document's package as well as its own name).</summary>
        public IReadOnlyList<string> OtherNames { get; init; } = Array.Empty<string>();

        public static SyncSubject Definition(DefinitionOwnerType type, string name, PrefixRule rule = PrefixRule.Name) =>
            new(name, rule, dm => dm.GetDefinitionLastUpdOprid(type, name));

        public static SyncSubject PeopleCode(string name, PrefixRule rule, IReadOnlyList<Tuple<int, string>> programFields) =>
            new(name, rule, dm => dm.GetPeopleCodeLastUpdOprid(programFields));
    }

    /// <summary>
    /// Which definitions sync and load references consider, from the
    /// <c>ProjectSyncPrefix</c> and <c>ProjectSyncIncludePeopleTools</c> settings:
    /// only names with one of the prefixes (if any are set), and no PeopleTools-delivered
    /// definitions (LASTUPDOPRID = PPLTOOLS) unless included.
    /// </summary>
    public sealed class SyncFilter
    {
        public const string PeopleToolsOprid = "PPLTOOLS";

        private static readonly string[] RecordPrefixWrappers = { "FUNCLIB_", "WEBLIB_" };
        private static readonly string[] HtmlPrefixWrappers = { "PT_RTE_CFG_" };

        public static SyncFilter None { get; } = new(Array.Empty<string>(), includePeopleTools: true);

        public SyncFilter(IEnumerable<string> prefixes, bool includePeopleTools)
        {
            Prefixes = prefixes.Select(p => p.Trim()).Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            IncludePeopleTools = includePeopleTools;
        }

        public IReadOnlyList<string> Prefixes { get; }
        public bool IncludePeopleTools { get; }

        public static SyncFilter FromSettings() => new(
            ParsePrefixes(Properties.Settings.Default.ProjectSyncPrefix),
            Properties.Settings.Default.ProjectSyncIncludePeopleTools);

        /// <summary>Prefixes separated by commas, semicolons or spaces.</summary>
        public static IEnumerable<string> ParsePrefixes(string? setting) =>
            (setting ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        public string Describe()
        {
            string prefixes = Prefixes.Count == 0 ? "any name" : "names starting " + string.Join(", ", Prefixes);
            return $"{prefixes}; PeopleTools definitions {(IncludePeopleTools ? "included" : "skipped")}";
        }

        public bool Matches(string name, PrefixRule rule)
        {
            if (Prefixes.Count == 0 || rule == PrefixRule.Any) return true;
            name = name.Trim();
            foreach (string prefix in Prefixes)
            {
                if (StartsWithPrefix(name, prefix)) return true;
                string[] wrappers = rule switch
                {
                    PrefixRule.Record => RecordPrefixWrappers,
                    PrefixRule.Html => HtmlPrefixWrappers,
                    _ => Array.Empty<string>(),
                };
                if (wrappers.Any(w => StartsWithPrefix(name, w + prefix)))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Starts with <paramref name="prefix"/>, or is exactly the prefix without its trailing
        /// underscore: prefix IDA_ matches IDA_X and IDA (so FUNCLIB_IDA passes the record rule),
        /// but not IDAX.
        /// </summary>
        private static bool StartsWithPrefix(string name, string prefix)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            string bare = prefix.TrimEnd('_');
            return bare.Length < prefix.Length && name.Equals(bare, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Why <paramref name="subject"/> is skipped, or null to keep it. The prefix test is
        /// free; the PeopleTools test is a query, so it runs only when the prefix passes. A
        /// failed owner lookup keeps the definition.
        /// </summary>
        public string? Reject(SyncSubject subject, IDataManager dataManager)
        {
            if (!Matches(subject.Name, subject.Rule) && !subject.OtherNames.Any(n => Matches(n, subject.Rule)))
                return $"outside prefix {string.Join("/", Prefixes)}";
            if (IncludePeopleTools) return null;

            try
            {
                string? oprid = subject.LastUpdOprid(dataManager);
                return string.Equals(oprid?.Trim(), PeopleToolsOprid, StringComparison.OrdinalIgnoreCase)
                    ? "PeopleTools definition"
                    : null;
            }
            catch (Exception ex)
            {
                Debug.Log($"ProjectSync: owner lookup for {subject.Name} failed, keeping it: {ex.Message}");
                return null;
            }
        }
    }
}
