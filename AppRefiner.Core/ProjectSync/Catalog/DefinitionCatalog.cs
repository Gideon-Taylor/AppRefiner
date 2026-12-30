using AppRefiner.Database;
using AppRefiner.ProjectSync.Import;
using System.Data;
using System.Globalization;
using T = AppRefiner.ProjectSync.ProjectObjectType;

namespace AppRefiner.ProjectSync.Catalog
{
    /// <summary>
    /// Every definition in a database, kind by kind, for the first import: a project lists only its own.
    /// <para>
    /// One query returns at most <see cref="ImportProbe.RowCap"/> rows, so a kind is read in ranges of one key column
    /// (<see cref="CatalogKind.PageColumn"/>). A range that comes back full is split at a value one of its rows has, into
    /// the rows below that value and the rows from it up. Only the database decides which rows a range has: page values
    /// are never compared here to decide what comes next, so a database that sorts differently from how it compares (or
    /// takes upper and lower case as equal) still gives every row. A list is never cut short without saying so
    /// (<see cref="CatalogList.Incomplete"/>).
    /// </para>
    /// </summary>
    public sealed class DefinitionCatalog
    {
        private readonly Func<CatalogKind, string?, bool, string?, DataTable> range;
        private readonly Func<CatalogKind, int> count;
        private readonly Func<CatalogKind, bool>? inRelease;

        /// <param name="range">
        /// A kind's rows with from &lt;= page column &lt; to (to null: no upper end; from null: no lower end; fromExclusive:
        /// &gt; rather than &gt;=), in page column order, at most <see cref="ImportProbe.RowCap"/>: its key columns in order,
        /// then its operator column if it has one.
        /// </param>
        /// <param name="count">How many rows a kind has, under its fixed filter.</param>
        /// <param name="inRelease">Whether this database's release has a kind's table; null: every kind's.</param>
        public DefinitionCatalog(Func<CatalogKind, string?, bool, string?, DataTable> range, Func<CatalogKind, int> count, Func<CatalogKind, bool>? inRelease = null)
        {
            this.range = range;
            this.count = count;
            this.inRelease = inRelease;
        }

        /// <summary>The catalog of the database Application Designer is signed in to, read through its SQL proxy.</summary>
        /// <remarks>
        /// A kind whose table the release doesn't have isn't read (<see cref="OptionalTables"/>): its list is
        /// <see cref="CatalogList.NotInRelease"/>, not incomplete.
        /// </remarks>
        public static DefinitionCatalog For(SqlProxyDataManager dataManager) => new(
            dataManager.ListCatalogRange, dataManager.CountCatalog, kind => OptionalTables.Listed(dataManager, kind.Record));

        /// <summary>The kinds listed, in <see cref="ListAll"/>'s order. See <see cref="CatalogKinds"/> for what is never listed.</summary>
        public static IReadOnlyList<CatalogKind> Kinds => CatalogKinds.All;

        /// <summary>
        /// One kind's definitions that pass the filter. Never throws: a query that fails or a cancelled token give what
        /// was listed so far, with <see cref="CatalogList.Incomplete"/> saying why. A table this PeopleTools release
        /// doesn't have gives an empty list that is <see cref="CatalogList.NotInRelease"/>: nothing is missing from it.
        /// <para>
        /// The filter is tested here on the listed rows, not in the query. When a kind's first read fails with its
        /// operator column, it is read once more without: an operator column the table turns out not to have costs only
        /// who saved each definition (and the list says so).
        /// </para>
        /// After an unfiltered listing the rows are compared with the table's count, twice if they differ (someone may have
        /// saved meanwhile).
        /// </summary>
        public CatalogList List(CatalogKind kind, CatalogFilter filter, IProgress<SyncProgress>? progress, CancellationToken token)
        {
            try
            {
                return Listed(kind, filter, progress, token);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"DefinitionCatalog: listing {kind.Name} failed");
                return new CatalogList(kind.Name, Array.Empty<CatalogEntry>(), $"the listing failed ({ex.Message})");
            }
        }

        private CatalogList Listed(CatalogKind kind, CatalogFilter filter, IProgress<SyncProgress>? progress, CancellationToken token)
        {
            var test = new FilterTest(filter);
            if (!test.CanMatch(kind)) return new CatalogList(kind.Name, Array.Empty<CatalogEntry>(), null) { Read = false };
            if (token.IsCancellationRequested)
                return new CatalogList(kind.Name, Array.Empty<CatalogEntry>(), "it wasn't read: the listing was stopped first") { Read = false };
            if (inRelease != null && !inRelease(kind)) return new CatalogList(kind.Name, Array.Empty<CatalogEntry>(), null) { Read = false, NotInRelease = true };

            string? opridUnread = null;
            var reasons = new List<string>();
            var rows = new List<(string[] Keys, string? Oprid)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int keyCount = kind.KeyColumns.Count;
            int pageAt = kind.KeyColumns.ToList().IndexOf(kind.PageColumn);
            var reading = kind; // without the operator column once a read with it failed
            bool first = true, allRead = false;

            // Reads a range and keeps its rows, each once (by its full key).
            DataTable Fetch(string? from, bool fromExclusive, string? to)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new SyncProgress($"Listing {kind.Name}", rows.Count, 0, from ?? string.Empty));
                DataTable table;
                try
                {
                    table = range(reading, from, fromExclusive, to);
                }
                catch (Exception ex) when (first && reading.OpridColumn != null)
                {
                    // The table may not have the column. If it is the table that is missing, this fails too.
                    var without = reading with { OpridColumn = null };
                    table = range(without, from, fromExclusive, to);
                    opridUnread = $"{reading.OpridColumn} couldn't be read ({ex.Message}), so who saved each isn't known and none counts as customized";
                    reading = without;
                }
                first = false;
                foreach (DataRow row in table.Rows)
                {
                    var values = row.ItemArray.Select(Text).ToArray();
                    if (values.Length < keyCount) throw new InvalidOperationException($"a row of {kind.Record} has {values.Length} columns, not its {keyCount} keys");
                    var keys = values.Take(keyCount).ToArray();
                    if (keys.All(k => k.Length == 0) || (table.Rows.Count == 1 && IsNoMatch(kind, values))) continue; // not a row: the proxy's answer for none
                    if (seen.Add(string.Join("\u001f", keys)))
                        rows.Add((keys, reading.OpridColumn != null && values.Length > keyCount ? values[keyCount] : null));
                }
                return table;
            }

            try
            {
                if (pageAt < 0) throw new InvalidOperationException($"{kind.PageColumn} isn't a key column of {kind.Record}");
                var (start, end) = test.Bounds(kind);
                // Ranges still to read, the lowest on top. Read: a range already read that came back full.
                var work = new Stack<(string? From, bool FromExclusive, string? To, DataTable? Read)>();
                // No range is read twice, so the reading ends whatever the database answers.
                var started = new HashSet<string>(StringComparer.Ordinal);
                bool Start(string? from, bool fromExclusive, string? to) => started.Add($"{from ?? "\u0001"}\u001f{fromExclusive}\u001f{to ?? "\u0001"}");
                work.Push((start, false, end, null));
                while (work.Count > 0)
                {
                    var (from, fromExclusive, to, read) = work.Pop();
                    if (read == null && !Start(from, fromExclusive, to))
                    {
                        // Splitting led back to a range already read: the database's comparisons don't add up.
                        reasons.Add($"the rows from {kind.PageColumn} = '{from}' couldn't be read in ranges, so some may be missing");
                        continue;
                    }
                    var table = read ?? Fetch(from, fromExclusive, to);
                    if (table.Rows.Count < ImportProbe.RowCap) continue;

                    // Full, so there may be more. Split at a value one of its rows has: the last row's first, which is the
                    // highest when the database sorts as it compares; then the first's and the middle's, for when it doesn't.
                    var pivots = new[] { table.Rows.Count - 1, 0, table.Rows.Count / 2 }.Select(i => Text(table.Rows[i][pageAt])).Distinct(StringComparer.Ordinal).ToList();
                    bool split = false;
                    foreach (string pivot in pivots)
                    {
                        // Nothing is below the value the range starts at.
                        if ((from != null && !fromExclusive && Text(from) == pivot) || !Start(from, fromExclusive, pivot)) continue;
                        var lower = Fetch(from, fromExclusive, pivot);
                        if (lower.Rows.Count == 0) continue;
                        work.Push((pivot, false, to, null));
                        if (lower.Rows.Count >= ImportProbe.RowCap) work.Push((from, fromExclusive, pivot, lower));
                        split = true;
                        break;
                    }
                    if (split) continue;

                    // Nothing is below any of them, so the rows read all have the lowest value: more rows share it than one
                    // query returns. Keep those read and go on just above it.
                    reasons.Add($"{Number(ImportProbe.RowCap)} or more rows have {kind.PageColumn} = '{pivots[0]}' and only {Number(ImportProbe.RowCap)} of them can be read, so some may be missing");
                    work.Push((pivots[0], true, to, null));
                }
                allRead = true;
            }
            catch (OperationCanceledException)
            {
                reasons.Add("stopped before every row was read");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"DefinitionCatalog: listing {kind.Name} failed");
                reasons.Add(ex.Message);
            }

            if (allRead && test.Everything)
            {
                try
                {
                    // A difference may be a save made meanwhile, so it counts only if it is still there.
                    if (count(reading) != rows.Count && count(reading) is int now && now != rows.Count)
                        reasons.Add($"{Number(rows.Count)} rows were listed but {kind.Record} has {Number(now)}");
                }
                catch (Exception ex)
                {
                    Debug.LogException(ex, $"DefinitionCatalog: counting {kind.Name} failed");
                    reasons.Add($"the rows couldn't be counted ({ex.Message})");
                }
            }

            // Rows to entries. Rows that give one id are one entry: the one whose item's keys sort last, which is the
            // latest effective date where the item has its date (an App Engine section, and the PeopleCode of its steps:
            // the latest date there is, a future one too).
            var entries = new List<CatalogEntry>();
            var places = new Dictionary<DefinitionId, int>();
            int unread = 0, leftOut = 0;
            string? firstUnread = null, firstLeftOut = null;
            foreach (var (keys, oprid) in rows)
            {
                CatalogEntry? entry;
                try
                {
                    entry = kind.ToEntry(keys);
                }
                catch (Exception ex)
                {
                    unread++;
                    firstUnread ??= $"{RowKeys(keys)}: {ex.Message}";
                    continue;
                }
                if (entry == null)
                {
                    leftOut++;
                    firstLeftOut ??= RowKeys(keys);
                    continue;
                }
                entry = entry with { LastUpdOprid = oprid };
                if (!places.TryGetValue(entry.Id, out int place))
                {
                    places[entry.Id] = entries.Count;
                    entries.Add(entry);
                }
                else if (string.CompareOrdinal(ItemKeys(entry), ItemKeys(entries[place])) > 0)
                {
                    entries[place] = entry;
                }
            }
            if (unread > 0) reasons.Add($"{Number(unread)} {(unread == 1 ? "row" : "rows")} couldn't be read as definitions (the first: {firstUnread})");

            var listed = entries;
            if (!test.Everything)
            {
                listed = new List<CatalogEntry>();
                int untested = 0;
                string? firstUntested = null;
                foreach (var entry in entries)
                {
                    try
                    {
                        if (test.Matches(entry)) listed.Add(entry);
                    }
                    catch (Exception ex)
                    {
                        untested++;
                        firstUntested ??= $"{entry.Id}: {ex.Message}";
                    }
                }
                if (untested > 0) reasons.Add($"{Number(untested)} definitions couldn't be tested against the filter and were left out (the first: {firstUntested})");
            }

            string? missing = reasons.Count == 0 ? null : string.Join("; ", reasons);
            return new CatalogList(kind.Name, listed, opridUnread == null ? missing : missing == null ? opridUnread : $"{opridUnread}; {missing}")
            {
                // Without the operators, customized definitions can't be found.
                MissingEntries = missing ?? (filter.Customized ? opridUnread : null),
                OpridUnread = opridUnread,
                LeftOut = leftOut,
                FirstLeftOut = firstLeftOut,
                Unreadable = unread,
                FirstUnreadable = firstUnread,
            };
        }

        /// <summary>
        /// Whether a result's only row is what the proxy returns for no match: zeros in the number columns and blanks in the
        /// rest, who saved it too. A kind with only numbers for keys can have a definition like that (message 0, 0), so the
        /// database is asked for it.
        /// </summary>
        private bool IsNoMatch(CatalogKind kind, string[] values)
        {
            bool Number(int i) => i < kind.KeyColumns.Count && kind.NumberColumns.Contains(kind.KeyColumns[i]);
            bool Zero(string value) => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal number) && number == 0;
            if (!values.Select((value, i) => value.Length == 0 || (Number(i) && Zero(value))).All(empty => empty)) return false;
            if (!kind.KeyColumns.All(kind.NumberColumns.Contains)) return true;
            string that = string.Join(" AND ", kind.KeyColumns.Select(c => $"{c} = 0"));
            return count(kind with { Filter = kind.Filter == null ? that : $"{kind.Filter} AND {that}" }) == 0;
        }

        /// <summary>
        /// Every kind's list, in <see cref="Kinds"/>' order, read as it is asked for. An id is listed once: where two kinds
        /// have it (a style sheet in both of its tables), the second leaves it out and counts it
        /// (<see cref="CatalogList.AlreadyListed"/>). A kind that can't be listed doesn't stop
        /// the others. Once the token is cancelled the kinds not read yet come back empty, with
        /// <see cref="CatalogList.Incomplete"/> saying so: there is always a list for every kind.
        /// </summary>
        public IEnumerable<CatalogList> ListAll(CatalogFilter filter, IProgress<SyncProgress>? progress, CancellationToken token)
        {
            var listed = new HashSet<DefinitionId>();
            foreach (var kind in Kinds)
            {
                var list = List(kind, filter, progress, token);
                var fresh = list.Entries.Where(e => listed.Add(e.Id)).ToList();
                yield return fresh.Count == list.Entries.Count ? list : list with { Entries = fresh, AlreadyListed = list.Entries.Count - fresh.Count };
            }
        }

        private static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

        private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

        /// <summary>A row's key values, to find it by, without the blanks and zeros at the end (a program has seven pairs, most unused).</summary>
        private static string RowKeys(string[] keys)
        {
            int count = keys.Length;
            while (count > 1 && keys[count - 1] is "" or "0") count--;
            return string.Join("|", keys.Take(count));
        }

        private static string ItemKeys(CatalogEntry entry) => string.Join("\u001f", entry.Item.Keys.Select(k => k.Value));

        /// <summary>A <see cref="CatalogFilter"/>'s tests, as sync's own filter makes them.</summary>
        private sealed class FilterTest
        {
            private readonly CatalogFilter filter;
            private readonly SyncFilter prefixes;
            private readonly Dictionary<int, IProjectSyncHandler> handlers = new();

            public FilterTest(CatalogFilter filter)
            {
                this.filter = filter;
                prefixes = new SyncFilter(filter.Prefixes, includePeopleTools: true);
            }

            private bool ByPrefix => prefixes.Prefixes.Count > 0;

            public bool Everything => filter.IsEmpty;

            private static bool IsMessages(CatalogKind kind) => kind.ObjectType == T.MessageCatalogEntry;

            /// <summary>Whether any of the kind's definitions could pass: a kind none can isn't read at all.</summary>
            public bool CanMatch(CatalogKind kind) =>
                Everything || (IsMessages(kind) ? filter.Messages.Count > 0 : ByPrefix || (filter.Customized && kind.OpridColumn != null));

            /// <summary>The ends of the first range: all of the kind, or for messages the sets asked for.</summary>
            public (string? From, string? To) Bounds(CatalogKind kind)
            {
                if (Everything || !IsMessages(kind) || !kind.NumericPage || filter.Messages.Count == 0) return (null, null);
                int low = filter.Messages.Min(m => m.Set), high = filter.Messages.Max(m => m.Set);
                return (low.ToString(CultureInfo.InvariantCulture), high == int.MaxValue ? null : (high + 1).ToString(CultureInfo.InvariantCulture));
            }

            public bool Matches(CatalogEntry entry)
            {
                // Numbered, not named: only a message range finds a message.
                if (entry.Id.ObjectType == T.MessageCatalogEntry)
                {
                    return entry.Id.Keys.Count == 2 && Whole(entry.Id.Keys[0]) is int set && Whole(entry.Id.Keys[1]) is int number
                        && filter.Messages.Any(m => m.Set == set && number >= m.From && number <= m.To);
                }
                if (filter.Customized && entry.LastUpdOprid != null && !entry.LastUpdOprid.Trim().Equals(SyncFilter.PeopleToolsOprid, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!ByPrefix || HandlerOf(entry) is not { } handler) return false;
                var subject = handler.Subject(entry.Item);
                // A name that isn't tested passes sync's prefix filter; here it would let in every such definition.
                if (subject.Rule == PrefixRule.Any) return false;
                return prefixes.Matches(subject.Name, subject.Rule) || subject.OtherNames.Any(name => prefixes.Matches(name, subject.Rule));
            }

            private IProjectSyncHandler? HandlerOf(CatalogEntry entry)
            {
                if (handlers.TryGetValue(entry.Item.ObjectType, out var known) && known.CanHandle(entry.Item)) return known;
                var handler = ProjectSyncEngine.DefaultHandlers.FirstOrDefault(h => h.CanHandle(entry.Item));
                if (handler != null) handlers[entry.Item.ObjectType] = handler;
                return handler;
            }

            private static int? Whole(string text) =>
                decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value) && value == decimal.Truncate(value)
                && value >= int.MinValue && value <= int.MaxValue ? (int)value : null;
        }
    }
}
