using AppRefiner.Database;
using AppRefiner.Database.SqlProxy;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using System.Data;
using System.Diagnostics;
using System.Text;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// request_field_change: a field the agent wants created or changed. Unlike other definition requests
    /// the developer doesn't do it by hand: Apply in the requests window has AppRefiner make it through
    /// %Metadata inside App Designer (<see cref="FieldChanges.ApplyAsync"/>). Values are as the agent gave
    /// them, validated; lengths are worked out when it's applied.
    /// </summary>
    public sealed class FieldChange
    {
        public const string Create = "create";
        public const string Update = "update";
        public const string Delete = "delete";

        /// <summary><see cref="Create"/>, <see cref="Update"/> or <see cref="Delete"/>.</summary>
        public string Action { get; set; } = Create;

        public string Field { get; set; } = string.Empty;

        /// <summary>Create only: a key of <see cref="FieldChanges.Types"/>.</summary>
        public string? Type { get; set; }

        /// <summary>Character / long character length (long character: 0 = no limit).</summary>
        public int? Length { get; set; }

        public int? IntegerPositions { get; set; }

        public int? DecimalPositions { get; set; }

        /// <summary>The field's description (DESCRLONG).</summary>
        public string? Description { get; set; }

        public List<FieldLabelChange> Labels { get; set; } = new();

        /// <summary>When Apply made the change in the database (null until then).</summary>
        public DateTime? AppliedUtc { get; set; }

        /// <summary>What the last Apply reported, step by step, success or not.</summary>
        public string? ApplyLog { get; set; }
    }

    public sealed class FieldLabelChange
    {
        public string Id { get; set; } = string.Empty;
        public string? LongName { get; set; }
        public string? ShortName { get; set; }

        /// <summary>Make this the field's default label.</summary>
        public bool Default { get; set; }

        /// <summary>Update only: remove this label.</summary>
        public bool Delete { get; set; }
    }

    /// <summary>
    /// Validating, describing and applying <see cref="FieldChange"/>s. The program run in App Designer is
    /// built only from the verified templates (Metadata/Templates) with the values as escaped literals, so
    /// the agent's text never becomes PeopleCode. It is all-or-nothing: committed only if every step
    /// returns OK, rolled back otherwise.
    /// </summary>
    public static class FieldChanges
    {
        public const int MaxLabelId = 18;
        public const int MaxLongName = 30;
        public const int MaxShortName = 15;
        public const int MaxDescription = 1000;
        public const int MaxLabels = 10;
        public const int MaxCharLength = 254;
        public const int MaxDigits = 31;

        /// <summary>Type name → PSDBFIELD.FIELDTYPE. Image types aren't offered.</summary>
        public static readonly IReadOnlyDictionary<string, int> Types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["char"] = 0,
            ["long_char"] = 1,
            ["number"] = 2,
            ["signed_number"] = 3,
            ["date"] = 4,
            ["time"] = 5,
            ["datetime"] = 6,
        };

        /// <summary>A field as the database has it now.</summary>
        public sealed record CurrentField(int Type, int Length, int DecimalPos)
        {
            public bool IsNumber => Type is 2 or 3;

            /// <summary>Integer positions of a number field (LENGTH less the decimals, the point and the sign).</summary>
            public int IntegerPositions => Length - DecimalPos - (DecimalPos > 0 ? 1 : 0) - (Type == 3 ? 1 : 0);
        }

        /// <summary>The field's row in PSDBFIELD, or null if there isn't one.</summary>
        public static CurrentField? ReadCurrent(IDataManager dataManager, string field)
        {
            var rows = dataManager.QueryRecordRows("PSDBFIELD", string.Empty, new[] { "FIELDNAME" }, new[] { field }, 1);
            foreach (DataRow row in rows.Rows)
            {
                if (!string.Equals(row["FIELDNAME"]?.ToString()?.Trim(), field, StringComparison.OrdinalIgnoreCase)) continue;
                return new CurrentField(Convert.ToInt32(row["FIELDTYPE"]), Convert.ToInt32(row["LENGTH"]), Convert.ToInt32(row["DECIMALPOS"]));
            }
            return null;
        }

        /// <summary>
        /// Checks a change and normalises it (names upper-cased and trimmed, a create's default label
        /// chosen). <paramref name="current"/> is the field as it is now (null if it doesn't exist);
        /// <paramref name="pendingType"/> the type an open create request gives it, for an update of a
        /// field not created yet. Throws <see cref="ArgumentException"/> with a message for the agent.
        /// </summary>
        public static void Validate(FieldChange change, CurrentField? current, int? pendingType)
        {
            change.Field = (change.Field ?? string.Empty).Trim().ToUpperInvariant();
            if (!IsName(change.Field))
                throw new ArgumentException($"'field' must be a field name: letters, digits and _, starting with a letter (got '{change.Field}').");
            if (NameLimits.TooLong(PSCLASSID.FIELD, change.Field) is string tooLong) throw new ArgumentException(tooLong);
            change.Action = (change.Action ?? string.Empty).Trim().ToLowerInvariant();
            if (change.Description != null)
            {
                change.Description = change.Description.Replace("\r\n", "\n").Trim();
                if (change.Description.Length > MaxDescription)
                    throw new ArgumentException($"'description' is at most {MaxDescription} characters.");
                if (change.Description.Any(c => char.IsControl(c) && c != '\n'))
                    throw new ArgumentException("'description' can't hold control characters other than line breaks.");
            }
            if (change.Labels.Count > MaxLabels) throw new ArgumentException($"At most {MaxLabels} labels per request.");
            foreach (var label in change.Labels) ValidateLabel(label);
            var ids = change.Labels.GroupBy(l => l.Id).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (ids.Count > 0) throw new ArgumentException($"Label {string.Join(", ", ids)} is listed more than once.");
            if (change.Labels.Count(l => l.Default) > 1) throw new ArgumentException("Only one label can be the default.");

            switch (change.Action)
            {
                case FieldChange.Create:
                    ValidateCreate(change, current);
                    break;
                case FieldChange.Update:
                    ValidateUpdate(change, current, pendingType);
                    break;
                case FieldChange.Delete:
                    if (current == null) throw new ArgumentException($"Field {change.Field} doesn't exist, so there's nothing to delete.");
                    if (change.Type != null || change.Length != null || change.IntegerPositions != null || change.DecimalPositions != null ||
                        change.Description != null || change.Labels.Count > 0)
                        throw new ArgumentException("A delete takes only the field name and the reason.");
                    break;
                default:
                    throw new ArgumentException($"'action' must be \"{FieldChange.Create}\", \"{FieldChange.Update}\" or \"{FieldChange.Delete}\".");
            }
        }

        private static void ValidateCreate(FieldChange change, CurrentField? current)
        {
            if (current != null) throw new ArgumentException($"Field {change.Field} already exists. Use action \"update\" to change it.");
            change.Type = change.Type?.Trim().ToLowerInvariant();
            if (change.Type == null)
                throw new ArgumentException($"'type' is required to create a field: one of {string.Join(", ", Types.Keys)}.");
            if (!Types.TryGetValue(change.Type, out int type))
                throw new ArgumentException($"Type '{change.Type}' can't be created here: use one of {string.Join(", ", Types.Keys)}.");
            ValidateSize(change, type, creating: true);
            if (change.Labels.Count == 0)
                throw new ArgumentException("A new field needs at least one label (id, longName, shortName); the field's name is the usual id.");
            if (change.Labels.Any(l => l.Delete)) throw new ArgumentException("A new field has no labels to delete.");
            if (!change.Labels.Any(l => l.Default)) change.Labels[0].Default = true;
        }

        private static void ValidateUpdate(FieldChange change, CurrentField? current, int? pendingType)
        {
            if (change.Type != null)
                throw new ArgumentException("A field's type can't be changed here. Leave 'type' out of an update.");
            int? type = current?.Type ?? pendingType;
            if (type == null)
                throw new ArgumentException($"Field {change.Field} doesn't exist (and no open request creates it). Use action \"create\".");
            ValidateSize(change, type.Value, creating: false);
            if (change.Length == null && change.IntegerPositions == null && change.DecimalPositions == null &&
                change.Description == null && change.Labels.Count == 0)
                throw new ArgumentException("Nothing to change: give a size, a description or labels.");
        }

        private static void ValidateSize(FieldChange change, int type, bool creating)
        {
            string typeName = Types.First(t => t.Value == type).Key;
            bool number = type is 2 or 3;
            if (type is 0 or 1)
            {
                if (change.IntegerPositions != null || change.DecimalPositions != null)
                    throw new ArgumentException($"A {typeName} field has a length, not integer/decimal positions.");
                if (type == 0)
                {
                    if (creating && change.Length == null) throw new ArgumentException("'length' is required for a char field.");
                    if (change.Length is { } l && (l < 1 || l > MaxCharLength))
                        throw new ArgumentException($"A char field's length is 1 to {MaxCharLength}.");
                }
                else if (change.Length is < 0)
                    throw new ArgumentException("A long_char field's length is 0 (no limit) or more.");
            }
            else if (number)
            {
                if (change.Length != null)
                    throw new ArgumentException($"A {typeName} field takes integerPositions and decimalPositions, not length.");
                if (creating && change.IntegerPositions == null)
                    throw new ArgumentException($"'integerPositions' is required for a {typeName} field.");
                if (change.IntegerPositions is < 0 || change.DecimalPositions is < 0)
                    throw new ArgumentException("Positions can't be negative.");
                if (creating && change.IntegerPositions!.Value + (change.DecimalPositions ?? 0) is < 1 or > MaxDigits)
                    throw new ArgumentException($"A number has 1 to {MaxDigits} digits in all (integer plus decimal positions).");
            }
            else if (change.Length != null || change.IntegerPositions != null || change.DecimalPositions != null)
                throw new ArgumentException($"A {typeName} field has a fixed size: leave out length and positions.");
        }

        private static void ValidateLabel(FieldLabelChange label)
        {
            label.Id = (label.Id ?? string.Empty).Trim().ToUpperInvariant();
            if (!IsName(label.Id) || label.Id.Length > MaxLabelId)
                throw new ArgumentException($"Label id '{label.Id}' must be letters, digits and _, starting with a letter, at most {MaxLabelId} characters.");
            if (label.Delete)
            {
                if (label.Default) throw new ArgumentException($"Label {label.Id} can't be both deleted and the default.");
                if (label.LongName != null || label.ShortName != null)
                    throw new ArgumentException($"Label {label.Id} is being deleted: leave out its names.");
                return;
            }
            label.LongName = label.LongName?.Trim();
            label.ShortName = label.ShortName?.Trim();
            if (string.IsNullOrEmpty(label.LongName) || label.LongName.Length > MaxLongName)
                throw new ArgumentException($"Label {label.Id} needs a longName of 1 to {MaxLongName} characters.");
            if (string.IsNullOrEmpty(label.ShortName) || label.ShortName.Length > MaxShortName)
                throw new ArgumentException($"Label {label.Id} needs a shortName of 1 to {MaxShortName} characters.");
            if (label.LongName.Any(char.IsControl) || label.ShortName.Any(char.IsControl))
                throw new ArgumentException($"Label {label.Id}'s names can't hold control characters.");
        }

        private static bool IsName(string text) =>
            text.Length > 0 && char.IsAsciiLetter(text[0]) && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        /// <summary>A short title for the ticket.</summary>
        public static string Title(FieldChange change) => change.Action switch
        {
            FieldChange.Create => $"Create field {change.Field} ({SizeText(change) ?? change.Type})",
            FieldChange.Delete => $"Delete field {change.Field}",
            _ => $"Change field {change.Field}",
        };

        private static string? SizeText(FieldChange change)
        {
            if (change.IntegerPositions != null || change.DecimalPositions != null)
            {
                string size = $"{change.IntegerPositions?.ToString() ?? "?"}.{change.DecimalPositions ?? 0}";
                return change.Type == null ? size : $"{change.Type} {size}";
            }
            if (change.Length != null) return change.Type == null ? $"length {change.Length}" : $"{change.Type} {change.Length}";
            return null;
        }

        /// <summary>What Apply will do, one line each, for the developer.</summary>
        public static List<string> Describe(FieldChange change)
        {
            var lines = new List<string>();
            if (change.Action == FieldChange.Delete)
            {
                lines.Add($"Delete field {change.Field} and its labels (refused if any record uses it)");
                return lines;
            }
            if (change.Action == FieldChange.Create)
            {
                lines.Add($"Create field {change.Field}, type {change.Type}" +
                          (change.Type is "number" or "signed_number"
                              ? $", {change.IntegerPositions} integer and {change.DecimalPositions ?? 0} decimal positions"
                              : change.Length is { } l ? $", length {(l == 0 && change.Type == "long_char" ? "0 (no limit)" : l)}" : ""));
            }
            else
            {
                if (change.Length != null) lines.Add($"Set {change.Field}'s length to {change.Length}");
                if (change.IntegerPositions != null || change.DecimalPositions != null)
                    lines.Add($"Set {change.Field}'s " + string.Join(" and ", new[]
                    {
                        change.IntegerPositions is { } i ? $"integer positions to {i}" : null,
                        change.DecimalPositions is { } d ? $"decimal positions to {d}" : null,
                    }.Where(p => p != null)));
            }
            if (change.Description != null)
                lines.Add($"{(change.Action == FieldChange.Create ? "Description" : "Set the description to")}: {change.Description.Replace("\n", " / ")}");
            foreach (var label in change.Labels)
            {
                lines.Add(label.Delete
                    ? $"Delete label {label.Id}"
                    : $"{(change.Action == FieldChange.Create ? "Label" : "Add or update label")} {label.Id}: \"{label.LongName}\" / \"{label.ShortName}\"" +
                      (label.Default ? " (default)" : ""));
            }
            return lines;
        }

        /// <summary>
        /// The program Apply runs: the template functions, one checked step per change, then a read of the
        /// field so the log shows what's saved. <paramref name="current"/> is the field now (null for a create).
        /// </summary>
        public static string BuildProgram(FieldChange change, CurrentField? current)
        {
            string S(string? v) => MetadataTemplates.Str(v ?? string.Empty);
            string name = S(change.Field);
            var script = new MetadataTemplates.ScriptBuilder();
            var templates = new List<string> { MetadataTemplates.FieldGet };

            if (change.Action == FieldChange.Delete)
            {
                templates.Add(MetadataTemplates.FieldDelete);
                script.Step($"delete {change.Field}", $"DeleteField({name})");
                script.Step($"check {change.Field} is gone", $"GetField({name})", expectOk: false);
                return MetadataTemplates.BuildProgram(templates, script.Build());
            }

            if (change.Action == FieldChange.Create)
            {
                int type = Types[change.Type!];
                var (length, decimals) = Size(type, change.Length, change.IntegerPositions, change.DecimalPositions, null);
                var first = change.Labels.First(l => l.Default);
                templates.Add(MetadataTemplates.FieldCreate);
                script.Step($"create {change.Field}",
                    $"CreateField({name}, {type}, {length}, {decimals}, {S(change.Description)}, {S(first.Id)}, {S(first.LongName)}, {S(first.ShortName)})");
                foreach (var label in change.Labels.Where(l => l != first))
                {
                    templates.Add(MetadataTemplates.FieldLabelUpsert);
                    script.Step($"label {label.Id}", $"UpsertFieldLabel({name}, {S(label.Id)}, {S(label.LongName)}, {S(label.ShortName)}, False)");
                }
            }
            else
            {
                var props = new List<string>();
                var values = new List<string>();
                if (change.Length != null || change.IntegerPositions != null || change.DecimalPositions != null)
                {
                    if (current == null) throw new InvalidOperationException($"Field {change.Field} doesn't exist.");
                    var (length, decimals) = Size(current.Type, change.Length, change.IntegerPositions, change.DecimalPositions, current);
                    props.Add("\"Length\""); values.Add(length.ToString());
                    if (current.IsNumber) { props.Add("\"DecimalPos\""); values.Add(decimals.ToString()); }
                }
                if (change.Description != null) { props.Add("\"DescrLong\""); values.Add(S(change.Description)); }
                if (props.Count > 0)
                {
                    templates.Add(MetadataTemplates.FieldUpdate);
                    script.Step($"update {change.Field}", $"UpdateField({name}, CreateArray({string.Join(", ", props)}), CreateArrayAny({string.Join(", ", values)}))");
                }
                // Adds and updates first, so deleting the old default after naming a new one works.
                foreach (var label in change.Labels.Where(l => !l.Delete))
                {
                    templates.Add(MetadataTemplates.FieldLabelUpsert);
                    script.Step($"label {label.Id}",
                        $"UpsertFieldLabel({name}, {S(label.Id)}, {S(label.LongName)}, {S(label.ShortName)}, {(label.Default ? "True" : "False")})");
                }
                foreach (var label in change.Labels.Where(l => l.Delete))
                {
                    templates.Add(MetadataTemplates.FieldLabelDelete);
                    script.Step($"delete label {label.Id}", $"DeleteFieldLabel({name}, {S(label.Id)})");
                }
            }
            script.Step($"read {change.Field}", $"GetField({name})");
            return MetadataTemplates.BuildProgram(templates, script.Build());
        }

        /// <summary>
        /// PSDBFIELD LENGTH and DECIMALPOS. Number: integer + decimal positions, +1 for the point when there
        /// are decimals, +1 for a sign (EMPL_RCD 3.0 = 3, 4.2 = 7, MONETARY_AMOUNT signed 23.3 = 28, checked
        /// against the database). Date 10, time 15, datetime 26. Values not given come from
        /// <paramref name="current"/>.
        /// </summary>
        public static (int Length, int DecimalPos) Size(int type, int? length, int? integerPositions, int? decimalPositions, CurrentField? current)
        {
            switch (type)
            {
                case 0:
                case 1:
                    return (length ?? current?.Length ?? 0, 0);
                case 2:
                case 3:
                {
                    int ints = integerPositions ?? current?.IntegerPositions ?? 0;
                    int decs = decimalPositions ?? current?.DecimalPos ?? 0;
                    if (ints + decs is < 1 or > MaxDigits)
                        throw new ArgumentException($"A number has 1 to {MaxDigits} digits in all (that would be {ints}.{decs}).");
                    return (ints + decs + (decs > 0 ? 1 : 0) + (type == 3 ? 1 : 0), decs);
                }
                case 4: return (10, 0);
                case 5: return (15, 0);
                case 6: return (26, 0);
                default: throw new ArgumentException($"Field type {type} isn't supported here.");
            }
        }

        /// <summary>
        /// Apply: makes the change in the database through %Metadata inside App Designer (committed only if
        /// every step returned OK), then checks and re-syncs the field and answers the request Done, as Done on
        /// any definition request does. A change already applied (the re-sync failed last time) only re-checks.
        /// Runs off the UI thread.
        /// </summary>
        public static async Task<RequestDoneResult> ApplyAsync(CodeAssistSession session, Ticket ticket)
        {
            var change = ticket.Request?.FieldChange ?? throw new ArgumentException($"Ticket {ticket.Id} isn't a field change.");
            if (change.AppliedUtc == null)
            {
                var applied = Run(session, ticket, change);
                if (!applied.Done) return applied;
            }
            if (change.Action == FieldChange.Delete) return await CompleteDeleteAsync(session, ticket, change).ConfigureAwait(false);
            string doneBy = "applied by AppRefiner (%Metadata in App Designer)";
            string? build = BuildNote(session, change);
            if (build != null) doneBy += "; " + build;
            var done = await DefinitionRequests.DoneAsync(session, ticket, doneBy).ConfigureAwait(false);
            if (!done.Done) return done;
            return new RequestDoneResult(true, done.Message + " An open App Designer window on the field shows the old version: close and reopen it.");
        }

        /// <summary>
        /// After a delete: checks the field is gone, removes its synced files (the project's fields/NAME.yaml and
        /// .refs/fields/NAME.yaml, committed as the new baseline) and answers Done.
        /// </summary>
        private static async Task<RequestDoneResult> CompleteDeleteAsync(CodeAssistSession session, Ticket ticket, FieldChange change)
        {
            var dataManager = session.AppDesigner.DataManager;
            if (dataManager?.IsConnected != true)
                return new RequestDoneResult(false, "Deleted, but AppRefiner has no database connection to check it. Connect, then click Done again.");
            await session.ResyncLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (ReadCurrent(dataManager, change.Field) != null)
                    return new RequestDoneResult(false, $"Field {change.Field} is still in the database. Check the last apply, then click Done again.");
                string projectFile = ProjectSync.Handlers.FieldSyncHandler.PathFor(change.Field);
                var removed = new List<string>();
                bool inProject = false;
                foreach (string path in new[] { projectFile, SyncPaths.ReferencesDir + "/" + projectFile })
                {
                    string full = SyncPaths.Absolute(session.Root, path);
                    if (!File.Exists(full)) continue;
                    File.Delete(full);
                    removed.Add(path);
                    inProject |= path == projectFile;
                }
                if (removed.Count > 0)
                    session.Repository.CommitPaths(removed, $"Field {change.Field} deleted by definition request {ticket.Id} ({DateTime.Now:yyyy-MM-dd HH:mm})");
                string detail = "deleted by AppRefiner (%Metadata in App Designer); gone from the database" +
                                (removed.Count > 0 ? $"; removed {string.Join(", ", removed)}" : "") +
                                (inProject ? "; it's still listed in the App Designer project until the developer removes it" : "");
                session.Tickets.Answer(ticket.Id, RequestAnswer.Done, detail, removed);
                session.RefreshWindow();
                return new RequestDoneResult(true, $"Done: #{ticket.Id} {ticket.Summary}: {detail}." +
                    (inProject ? " Remove the field from the project in App Designer." : ""));
            }
            catch (Exception ex)
            {
                Debug.LogException(ex, $"CodeAssist: finishing field delete {ticket.Id} failed");
                return new RequestDoneResult(false, $"Deleted, but finishing up failed: {ex.Message}. Click Done to try again.");
            }
            finally
            {
                session.ResyncLock.Release();
            }
        }

        /// <summary>Records that have the field (up to <paramref name="max"/>).</summary>
        public static List<string> RecordsUsing(IDataManager dataManager, string field, int max = 50)
        {
            var rows = dataManager.QueryRecordRows("PSRECFIELD", string.Empty, new[] { "FIELDNAME" }, new[] { field }, max);
            return rows.Rows.Cast<DataRow>().Select(r => r["RECNAME"]?.ToString()?.Trim() ?? string.Empty)
                .Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>A size change to a field records already use leaves their tables to be altered (Build), or null.</summary>
        private static string? BuildNote(CodeAssistSession session, FieldChange change)
        {
            if (change.Action != FieldChange.Update || (change.Length == null && change.IntegerPositions == null && change.DecimalPositions == null))
                return null;
            try
            {
                var dm = session.AppDesigner.DataManager;
                if (dm == null) return null;
                var records = RecordsUsing(dm, change.Field);
                if (records.Count == 0) return null;
                return $"the size changed and {(records.Count >= 50 ? "50 or more" : records.Count.ToString())} record(s) use it " +
                       $"({string.Join(", ", records.Take(10))}{(records.Count > 10 ? ", ..." : "")}): their tables need altering (Build) before the new size works";
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't list records using {change.Field}: {ex.Message}");
                return null;
            }
        }

        private static RequestDoneResult Run(CodeAssistSession session, Ticket ticket, FieldChange change)
        {
            var dataManager = session.AppDesigner.DataManager;
            var proxy = MetadataRunner.GetProxy(session.AppDesigner, out string failure);
            if (proxy == null || dataManager == null) return new RequestDoneResult(false, failure);

            string program;
            CurrentField? current;
            try
            {
                current = ReadCurrent(dataManager, change.Field);
                if (change.Action == FieldChange.Create && current != null)
                    return Fail(session, ticket, $"Field {change.Field} already exists in the database. Decline this request, or ask the agent for an update instead.");
                if (change.Action != FieldChange.Create && current == null)
                    return Fail(session, ticket, change.Action == FieldChange.Delete
                        ? $"Field {change.Field} isn't in the database (already deleted?). Decline this request."
                        : $"Field {change.Field} doesn't exist yet. Apply the request that creates it first.");
                program = BuildProgram(change, current);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Fail(session, ticket, ex.Message);
            }

            var sw = Stopwatch.StartNew();
            PeopleCodeRunResult result = proxy.ExecPeopleCode(program, PeopleCodeRunFlags.CommitOnOk);
            sw.Stop();
            Debug.Log($"CodeAssist: field change #{ticket.Id} ({change.Action} {change.Field}): status={result.Status} stage={result.Stage} " +
                      $"evalRc={result.EvalRc} committed={result.Committed} in {sw.ElapsedMilliseconds} ms");

            var log = new StringBuilder();
            log.Append(result.ResultText.Replace("\r\n", "\n").Trim());
            if (result.Message.Length > 0) log.Append(log.Length > 0 ? "\n" : "").Append(result.Message);
            if (result.ResultIsOk && result.WasCommitted)
            {
                session.Tickets.Update(ticket.Id, t => { t.Request!.FieldChange!.AppliedUtc = DateTime.UtcNow; t.Request.FieldChange.ApplyLog = log.ToString(); });
                return new RequestDoneResult(true, "Applied.");
            }
            string why = !result.Succeeded ? $"the run failed at {result.Stage} ({result.Status})" : "a step didn't return OK, so nothing was saved (rolled back)";
            if (result.Stage == PeopleCodeRunStage.Compile) Debug.Log($"CodeAssist: field change #{ticket.Id} program:\n{program}");
            return Fail(session, ticket, $"Not applied: {why}.", log.ToString());
        }

        private static RequestDoneResult Fail(CodeAssistSession session, Ticket ticket, string message, string? log = null)
        {
            session.Tickets.Update(ticket.Id, t => t.Request!.FieldChange!.ApplyLog = log == null ? message : message + "\n" + log);
            return new RequestDoneResult(false, message);
        }
    }
}
