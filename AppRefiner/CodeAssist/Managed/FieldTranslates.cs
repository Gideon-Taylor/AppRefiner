using System.Data;
using System.Globalization;
using System.Text;
using AppRefiner.Database;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>One translate value row (PSXLATITEM): keyed by value and effective date, as App Designer keys them.</summary>
    public sealed record TranslateRow(string Value, DateOnly EffDt, string Status, string LongName, string ShortName)
    {
        public string Date => EffDt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public string Key => Value + "|" + Date;

        public string StatusWord => Status == "I" ? "inactive" : "active";
    }

    /// <summary>What a field file's <c>translate_values</c> change does to the field's TranslateDefn.</summary>
    public sealed class TranslateChange
    {
        /// <summary>The field has no translate values yet (no PSXLATDEFN row): CreateDefn + SaveNewDefn; otherwise GetDefnToUpdate + UpdateDefn.</summary>
        public bool IsNew { get; init; }

        public List<TranslateRow> Add { get; } = new();

        public List<(TranslateRow Old, TranslateRow New)> Change { get; } = new();

        public List<TranslateRow> Remove { get; } = new();

        /// <summary>Every row the field has after the save: the read-back compares PSXLATITEM to this.</summary>
        public List<TranslateRow> Expected { get; } = new();

        public bool Empty => Add.Count == 0 && Change.Count == 0 && Remove.Count == 0;

        /// <summary>
        /// UpdateDefn commits by itself when it's the run's first write (live, EP92U058 8.63): the plan says the save self-commits.
        /// SaveNewDefn never does.
        /// </summary>
        public bool SelfCommits => !IsNew;
    }

    /// <summary>
    /// Field translate values through %Metadata <c>TranslateDefn</c> (key <c>Key(Key:Class_Field, FIELD)</c>, rows <c>Fvt</c> =
    /// XtmValue {FieldValue, EffDt, EffStatus, LongName, ShortName}). Rows are added, edited in place and deleted the way App
    /// Designer's Translates dialog does; the manager keeps PSXLATDEFN, SYNCID and LASTUPD* itself. TranslateDefn doesn't
    /// check the field exists, so the checks here (char, length 4 or less, value fits) come first.
    /// </summary>
    public static class FieldTranslates
    {
        /// <summary>PSXLATITEM.FIELDVALUE is 4 characters: App Designer allows translate values on char fields up to length 4.</summary>
        public const int MaxFieldLength = 4;
        public const int MaxLongName = 30;
        public const int MaxShortName = 10;
        public static readonly DateOnly DefaultEffDt = new(1900, 1, 1);

        /// <summary>
        /// The file's rows, checked: value given, no surrounding spaces or control characters, names 1-30 / 1-10 characters,
        /// effective_date YYYY-MM-DD (default 1900-01-01), status active / inactive (default active), no value + date twice.
        /// <paramref name="lenient"/> (the synced baseline) only reads, it doesn't check names.
        /// </summary>
        public static List<TranslateRow> Parse(IEnumerable<TranslateValueDocument> docs, List<string> problems, bool lenient = false)
        {
            var rows = new List<TranslateRow>();
            foreach (var doc in docs)
            {
                string value = doc.Value ?? string.Empty;
                string at = $"translate_values {(value.Length > 0 ? value : "(no value)")}";
                if (!lenient)
                {
                    if (value.Trim().Length == 0) { problems.Add($"{at}: give the value."); continue; }
                    if (value != value.Trim() || value.Any(char.IsControl))
                        problems.Add($"{at}: the value can't start or end with spaces or hold control characters.");
                }
                DateOnly date = DefaultEffDt;
                string dateText = (doc.EffectiveDate ?? string.Empty).Trim();
                // The synced baseline (lenient) keeps whatever date the database has; the agent's rows are 1900-01-01 or later.
                if (dateText.Length > 0 && (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) || !lenient && date.Year < 1900))
                {
                    problems.Add($"{at}: effective_date {dateText} isn't a date (YYYY-MM-DD, 1900-01-01 or later).");
                    continue;
                }
                string status = (doc.Status ?? string.Empty).Trim().ToLowerInvariant() switch
                {
                    "" or "active" or "a" => "A",
                    "inactive" or "i" => "I",
                    var s => lenient ? s.ToUpperInvariant() : "?",
                };
                if (status == "?") { problems.Add($"{at}: status is active or inactive (got {doc.Status})."); continue; }
                string longName = (doc.Long ?? string.Empty).Trim(), shortName = (doc.Short ?? string.Empty).Trim();
                if (!lenient)
                {
                    if (longName.Length is 0 or > MaxLongName) problems.Add($"{at}: long is 1 to {MaxLongName} characters.");
                    if (shortName.Length is 0 or > MaxShortName) problems.Add($"{at}: short is 1 to {MaxShortName} characters.");
                    if (longName.Any(char.IsControl) || shortName.Any(char.IsControl)) problems.Add($"{at}: the names can't hold control characters.");
                }
                rows.Add(new TranslateRow(value, date, status, longName, shortName));
            }
            foreach (var dup in rows.GroupBy(r => r.Key).Where(g => g.Count() > 1))
                problems.Add($"translate_values: {dup.First().Value} with effective_date {dup.First().Date} is listed more than once.");
            return rows;
        }

        /// <summary>Translate values need a char field of length 4 or less, and each value must fit the field.</summary>
        public static void CheckField(string field, IReadOnlyList<TranslateRow> rows, int fieldType, int length, List<string> problems)
        {
            if (rows.Count == 0) return;
            if (fieldType != 0)
            {
                problems.Add($"translate_values: {field} isn't a char field; translate values need a char field of length {MaxFieldLength} or less.");
                return;
            }
            if (length > MaxFieldLength)
            {
                problems.Add($"translate_values: {field} is length {length}; translate values need a char field of length {MaxFieldLength} or less " +
                             $"(PSXLATITEM.FIELDVALUE is {MaxFieldLength} characters). Shorten the field or use a prompt table.");
                return;
            }
            foreach (var row in rows.Where(r => r.Value.Length > length))
                problems.Add($"translate_values: {row.Value} is longer than {field} (length {length}).");
        }

        /// <summary>Rows added, changed (status or names) and removed, by value + effective date. A new date is a remove plus an add.</summary>
        public static TranslateChange Diff(IReadOnlyList<TranslateRow> before, IReadOnlyList<TranslateRow> after, bool isNew)
        {
            var change = new TranslateChange { IsNew = isNew };
            var old = before.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First());
            var now = after.GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First());
            foreach (var row in after)
            {
                if (!old.TryGetValue(row.Key, out var o)) change.Add.Add(row);
                else if (o.Status != row.Status || o.LongName != row.LongName || o.ShortName != row.ShortName) change.Change.Add((o, row));
            }
            change.Remove.AddRange(before.Where(r => !now.ContainsKey(r.Key)));
            change.Expected.AddRange(now.Values);
            return change;
        }

        /// <summary>Whether the field has a TranslateDefn now (a PSXLATDEFN or PSXLATITEM row).</summary>
        public static bool Exists(IDataManager dataManager, string field) =>
            HasRow(dataManager, "PSXLATDEFN", field) || HasRow(dataManager, "PSXLATITEM", field);

        /// <summary>How many active PSXLATITEM rows (EFF_STATUS A) the field has (up to <paramref name="max"/>): what a drop-down can list.</summary>
        public static int ActiveCount(IDataManager dataManager, string field, int max = 1) =>
            dataManager.QueryRecordRows("PSXLATITEM", string.Empty, new[] { "FIELDNAME", "EFF_STATUS" }, new[] { field, "A" }, max).Rows.Cast<DataRow>()
                .Count(r => string.Equals(r["FIELDNAME"]?.ToString()?.Trim(), field, StringComparison.OrdinalIgnoreCase));

        private static bool HasRow(IDataManager dataManager, string table, string field) =>
            // Only rows that really are the field: the SQL proxy can return one empty row when nothing matches.
            dataManager.QueryRecordRows(table, string.Empty, new[] { "FIELDNAME" }, new[] { field }, 1).Rows.Cast<DataRow>()
                .Any(r => string.Equals(r["FIELDNAME"]?.ToString()?.Trim(), field, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// One line per row change. A removed row and an added row of the same value (a new effective date) read as a move;
        /// the program still deletes one row and appends the other.
        /// </summary>
        public static List<string> Describe(TranslateChange change)
        {
            var lines = new List<string>();
            var removed = change.Remove.ToList();
            var added = change.Add.ToList();
            foreach (var r in change.Remove)
            {
                var to = added.FirstOrDefault(a => a.Value == r.Value);
                if (to == null) continue;
                removed.Remove(r);
                added.Remove(to);
                lines.Add($"Move translate value {r.Value} from {r.Date} to {to.Date}: \"{to.LongName}\" / \"{to.ShortName}\", {to.StatusWord}");
            }
            foreach (var r in removed) lines.Add($"Remove translate value {r.Value} ({r.Date})");
            foreach (var (_, r) in change.Change) lines.Add($"Change translate value {r.Value} ({r.Date}): \"{r.LongName}\" / \"{r.ShortName}\", {r.StatusWord}");
            foreach (var r in added) lines.Add($"Add translate value {r.Value} ({r.Date}, {r.StatusWord}): \"{r.LongName}\" / \"{r.ShortName}\"");
            return lines;
        }

        /// <summary>The plan's warnings: a removed value may still be stored in data (not checked: that would mean searching every table using the field).</summary>
        public static IEnumerable<string> Warnings(string field, TranslateChange change)
        {
            // Only values left with no row at all: a value moved to another date (or with another date row kept) is still there.
            var gone = change.Remove.Where(r => !change.Expected.Any(e => e.Value == r.Value)).ToList();
            if (gone.Count == 0) yield break;
            change = new TranslateChange { IsNew = change.IsNew };
            change.Remove.AddRange(gone);
            string values = string.Join(", ", change.Remove.Select(r => $"{r.Value} ({r.Date})"));
            string stored = string.Join(", ", change.Remove.Select(r => r.Value).Distinct());
            yield return $"Removing translate value{(change.Remove.Count > 1 ? "s" : "")} {values} of {field} deletes the row{(change.Remove.Count > 1 ? "s" : "")}, " +
                         $"as App Designer does; data that stores {stored} keeps it and shows the bare code. To retire a value that may be in use, " +
                         "set status: inactive instead.";
        }

        /// <summary>Name of the program function <see cref="Function"/> writes; call it as <c>ArSaveTranslates(&amp;arPass)</c>.</summary>
        public const string Call = "ArSaveTranslates(&arPass)";

        /// <summary>
        /// <c>ArSaveTranslates(&amp;go)</c>: skipped (ERR) when a step before it failed; otherwise checks, edits the rows, saves and
        /// reads PSXLATITEM back (row count and each row's status and names). An update's failures after UpdateDefn carry
        /// <see cref="ManagedApplier.SavedMarker"/> (it may have committed).
        /// </summary>
        public static string Function(string field, TranslateChange change)
        {
            string S(string v) => MetadataTemplates.Str(v);
            string D(DateOnly d) => $"Date3({d.Year}, {d.Month}, {d.Day})";
            string name = S(field);
            string after = change.IsNew ? "" : ManagedApplier.SavedMarker + " ";
            var f = new StringBuilder();
            f.Append("Function ArXlatCount(&sql As string, &fld As string) Returns integer\n");
            f.Append("   Local integer &n;\n   SQLExec(&sql, &fld, &n);\n   Return &n;\nEnd-Function;\n\n");
            f.Append("Function ArXlatRow(&fld As string, &val As string, &dt As string, &st As string, &long As string, &short As string) Returns integer\n");
            f.Append("   Local integer &n;\n");
            f.Append("   SQLExec(\"SELECT COUNT(*) FROM PSXLATITEM WHERE FIELDNAME = :1 AND FIELDVALUE = :2 AND EFFDT = %DateIn(:3) AND EFF_STATUS = :4 AND XLATLONGNAME = :5 AND XLATSHORTNAME = :6\", " +
                     "&fld, &val, &dt, &st, &long, &short, &n);\n");
            f.Append("   Return &n;\nEnd-Function;\n\n");
            f.Append("Function ArSaveTranslates(&go As boolean) Returns string\n");
            f.Append("   Local %metadata:TranslateDefn:TranslateDefn_Manager &m = create %metadata:TranslateDefn:TranslateDefn_Manager();\n");
            f.Append("   Local %metadata:TranslateDefn:TranslateDefn &d;\n");
            f.Append("   Local %metadata:TranslateDefn:XtmValue &v;\n");
            f.Append("   Local integer &i, &n;\n   Local integer &found = 0;\n   Local boolean &saved = False;\n   Local string &val;\n   Local date &dt;\n");
            f.Append("   If Not &go Then\n      Return \"ERR: not run (a step before it failed)\";\n   End-If;\n");
            f.Append("   try\n");
            if (change.IsNew)
            {
                f.Append($"      If ArXlatCount(\"SELECT COUNT(*) FROM PSXLATDEFN WHERE FIELDNAME = :1\", {name}) > 0 Then\n" +
                         $"         Return \"ERR: {field} already has translate values (re-sync the field)\";\n      End-If;\n");
                f.Append($"      &d = &m.CreateDefn();\n      &d.FieldName = {name};\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(Key:Class_Field, {name}));\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (translate values of {field}) returned nothing (re-sync the field)\";\n      End-If;\n");
            }
            int scanned = change.Remove.Count + change.Change.Count;
            if (scanned > 0)
            {
                // From the last row down, so a delete doesn't move the rows still to look at.
                f.Append("      For &i = &d.Count_Fvt To 1 Step - 1\n");
                // The key is read first: a deleted row's object can't be read again ("no longer valid", live).
                f.Append("         &v = &d.Get_Fvt(&i);\n         &val = RTrim(&v.FieldValue);\n         &dt = &v.EffDt;\n");
                foreach (var r in change.Remove)
                    f.Append($"         If &val = {S(r.Value)} And &dt = {D(r.EffDt)} Then\n" +
                             "            &d.Delete_Fvt(&i);\n            &found = &found + 1;\n         End-If;\n");
                foreach (var (_, r) in change.Change)
                    f.Append($"         If &val = {S(r.Value)} And &dt = {D(r.EffDt)} Then\n" +
                             $"            &v.EffStatus = {S(r.Status)};\n            &v.LongName = {S(r.LongName)};\n            &v.ShortName = {S(r.ShortName)};\n" +
                             "            &found = &found + 1;\n         End-If;\n");
                f.Append("      End-For;\n");
                f.Append($"      If &found < {scanned} Then\n         Return \"ERR: found \" | &found | \" of the {scanned} translate values of {field} to change or remove (re-sync the field)\";\n      End-If;\n");
            }
            foreach (var r in change.Add)
            {
                f.Append("      &v = &d.Append_Fvt(&d.Count_Fvt);\n");
                f.Append($"      &v.FieldValue = {S(r.Value)};\n      &v.EffDt = {D(r.EffDt)};\n      &v.EffStatus = {S(r.Status)};\n");
                f.Append($"      &v.LongName = {S(r.LongName)};\n      &v.ShortName = {S(r.ShortName)};\n");
            }
            if (change.IsNew)
                f.Append($"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (translate values of {field}) returned False\";\n      End-If;\n");
            else
                f.Append($"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (translate values of {field}) returned False\";\n      End-If;\n" +
                         "      &saved = True;\n");
            f.Append($"      &n = ArXlatCount(\"SELECT COUNT(*) FROM PSXLATITEM WHERE FIELDNAME = :1\", {name});\n");
            f.Append($"      If &n <> {change.Expected.Count} Then\n         Return \"ERR: {after}PSXLATITEM has \" | &n | \" rows for {field} after the save, not {change.Expected.Count}\";\n      End-If;\n");
            foreach (var r in change.Expected)
                f.Append($"      If ArXlatRow({name}, {S(r.Value)}, \"{r.Date}\", {S(r.Status)}, {S(r.LongName)}, {S(r.ShortName)}) = 0 Then\n" +
                         $"         Return \"ERR: {after}PSXLATITEM has no row for \" | {S(r.Value)} | \" ({r.Date}) with the status and names given\";\n      End-If;\n");
            f.Append($"      Return \"OK: {field} has {change.Expected.Count} translate value rows\";\n");
            f.Append("   catch Exception &e\n");
            if (!change.IsNew) f.Append($"      If &saved Then\n         Return \"ERR: {ManagedApplier.SavedMarker} \" | &e.ToString();\n      End-If;\n");
            f.Append("      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            return f.ToString();
        }
    }
}
