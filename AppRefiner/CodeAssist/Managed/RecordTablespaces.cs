namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// The tablespace a record's table is built in (PSRECTBLSPC): the list App Designer offers (PSTBLSPCCAT, through
    /// <see cref="Database.IDataManager.GetTablespaces"/>), the default for a new table (the review window's choice,
    /// remembered per database; else PTAPP; else the first), and close matches for a name that isn't in the list.
    /// See docs/superpowers/specs/2026-12-11-classic-ui-managed-design.md, "Record tablespace".
    /// </summary>
    public static class RecordTablespaces
    {
        /// <summary>PeopleTools' general application space: the default when the developer hasn't chosen one.</summary>
        public const string Preferred = "PTAPP";

        /// <summary>The list as offered: blank rows dropped (the SQL proxy can return one), names trimmed and upper case, one per name, by name.</summary>
        public static List<(string Name, string DbName)> Clean(IEnumerable<(string Name, string DbName)>? rows) =>
            (rows ?? Enumerable.Empty<(string Name, string DbName)>())
                .Select(r => (Name: (r.Name ?? "").Trim().ToUpperInvariant(), DbName: (r.DbName ?? "").Trim().ToUpperInvariant()))
                .Where(r => r.Name.Length > 0)
                .GroupBy(r => r.Name, StringComparer.Ordinal).Select(g => g.First())
                .OrderBy(r => r.Name, StringComparer.Ordinal)
                .ToList();

        /// <summary>The entry named <paramref name="name"/> (any case), or null.</summary>
        public static (string Name, string DbName)? Find(IReadOnlyList<(string Name, string DbName)> list, string? name)
        {
            string wanted = (name ?? "").Trim();
            foreach (var entry in list)
                if (string.Equals(entry.Name, wanted, StringComparison.OrdinalIgnoreCase)) return entry;
            return null;
        }

        /// <summary>The default for a new table: <paramref name="remembered"/> when it's in the list, else PTAPP, else the first; null for an empty list.</summary>
        public static (string Name, string DbName)? Choose(IReadOnlyList<(string Name, string DbName)> list, string? remembered) =>
            Find(list, remembered) ?? Find(list, Preferred) ?? (list.Count > 0 ? list[0] : null);

        /// <summary>The space remembered for <paramref name="database"/> in the setting ("DB=SPACE;DB2=SPACE2"), or null.</summary>
        public static string? Remembered(string? setting, string database)
        {
            if (database.Trim().Length == 0) return null;
            foreach (var (db, space) in Entries(setting))
                if (string.Equals(db, database.Trim(), StringComparison.OrdinalIgnoreCase)) return space;
            return null;
        }

        /// <summary>
        /// The setting with <paramref name="space"/> remembered for <paramref name="database"/> (replacing its earlier choice);
        /// unchanged for a blank database name (it couldn't be read back).
        /// </summary>
        public static string Remember(string? setting, string database, string space)
        {
            string db = database.Trim().ToUpperInvariant();
            if (db.Length == 0) return setting ?? string.Empty;
            var entries = Entries(setting).Where(e => !string.Equals(e.Database, db, StringComparison.OrdinalIgnoreCase)).ToList();
            entries.Add((db, space.Trim().ToUpperInvariant()));
            return string.Join(";", entries.Select(e => $"{e.Database}={e.Space}"));
        }

        private static IEnumerable<(string Database, string Space)> Entries(string? setting)
        {
            foreach (string part in (setting ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0 || eq == part.Length - 1) continue;
                yield return (part[..eq].Trim(), part[(eq + 1)..].Trim());
            }
        }

        /// <summary>Up to <paramref name="max"/> names nearest <paramref name="name"/>: ones containing it (or it them) first, then by edit distance.</summary>
        public static List<string> CloseMatches(IReadOnlyList<(string Name, string DbName)> list, string name, int max = 5)
        {
            string wanted = name.Trim().ToUpperInvariant();
            return list.Select(e => e.Name)
                .OrderBy(n => n.Contains(wanted, StringComparison.Ordinal) || wanted.Contains(n, StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(n => Distance(n, wanted))
                .ThenBy(n => n, StringComparer.Ordinal)
                .Take(max)
                .ToList();
        }

        private static int Distance(string a, string b)
        {
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) previous[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                (previous, current) = (current, previous);
            }
            return previous[b.Length];
        }
    }
}
