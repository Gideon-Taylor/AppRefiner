using System.Data;
using System.Text;
using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Records from <c>records/&lt;REC&gt;/record.yaml</c>: a new file creates the record, an edit changes its
    /// properties and fields (added, removed, reordered, flags, prompt table, default, label), a deleted file
    /// deletes it. A new view's SQL comes from the agent's <c>view.sql</c> next to it. Keys the database works
    /// out itself (field types, the key index) are ignored; ones that can't be changed here refuse.
    /// See docs/superpowers/specs/2026-12-10-record-changes-design.md for the verified %Metadata behaviour.
    /// </summary>
    public sealed class RecordDefinitionChanges : IManagedDefinition
    {
        public const string FileName = "record.yaml";

        // PSRECFIELD.USEEDIT: the 16 flag bits record.yaml decodes, and 0x800000 = no label override (LABEL_ID blank).
        private const int FlagBits = 0xFFFF;
        private const int DefaultLabelBit = 0x800000;
        private const int SubrecordFieldType = 7;
        private const int DefGuiControl = 99;
        private const int MaxDescription = 30;
        private const int MaxDefaultConstant = 18;

        private static readonly Dictionary<string, int> RecTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["table"] = 0, ["view"] = 1, ["derived"] = 2, ["subrecord"] = 3,
        };

        /// <summary>Row properties carried over when a row moves (it's deleted and inserted again). FieldName and FieldType are set apart.</summary>
        private static readonly string[] CopiedRowProperties =
        {
            "UseEdit", "UseEdit2", "AuxFlagMask", "EditTable", "EditTableOverride", "DefRecName", "DefFieldName", "CurCtlFieldName",
            "DefGUICtl", "SetCntrlFld", "LabelID", "TimeZoneUse", "TimeZoneFieldName", "CurrencyCtlUse", "RelTmDtFieldName",
        };

        private static readonly (string Name, int Bit)[] Flags =
        {
            ("key", 1), ("duplicate_order_key", 2), ("system_maintained", 4), ("audit_add", 8), ("alternate_search_key", 16),
            ("list_box_item", 32), ("descending_key", 64), ("audit_change", 128), ("required", 256), ("translate_table_edit", 512),
            ("audit_delete", 1024), ("search_key", 2048), ("reasonable_date", 4096), ("yes_no_table_edit", 8192),
            ("prompt_table_edit", 16384), ("auto_update", 32768),
        };

        public string Kind => "record";

        public bool Owns(string path) => NameOf(path) != null;

        public string? OpenTarget(string name) => $"RECORD.{name}";

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? ProjectItem(name) : null;

        public static LiveProjectItem ProjectItem(string name) => new()
        {
            ObjectType = ProjectObjectType.Record,
            ObjectTypeName = "Record",
            Keys = new List<LiveProjectKey> { new((int)PSCLASSID.RECORD, name) },
        };

        /// <summary>REC from records/REC/record.yaml (upper case), else null.</summary>
        public static string? NameOf(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            return parts.Length == 3 && parts[0].Equals("records", StringComparison.OrdinalIgnoreCase) &&
                   parts[2].Equals(FileName, StringComparison.OrdinalIgnoreCase) && parts[1].Trim().Length > 0
                ? parts[1].Trim().ToUpperInvariant()
                : null;
        }

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a record file.");
            var plan = new ManagedPlan(this, name, context.Action);

            RecordDocument? before = null, after = null;
            if (context.Baseline != null && !TryParse(context.Baseline, out before, out string? why))
                plan.Problems.Add($"The synced record.yaml doesn't read ({why}). Re-sync the record.");
            if (context.Proposed != null)
            {
                if (SyncSchemas.SchemaFor(context.Path) is { } schema)
                    plan.Problems.AddRange(SyncSchemas.Check(context.Proposed, schema).Take(5).Select(p => $"record.yaml: {p}"));
                if (!TryParse(context.Proposed, out after, out why))
                    plan.Problems.Add($"record.yaml doesn't read as YAML: {why}");
            }
            if (plan.Problems.Count > 0) return plan;

            var db = new Lookup(context.DataManager);
            switch (context.Action)
            {
                case ManagedAction.Create: PlanCreate(plan, after!, db, context); break;
                case ManagedAction.Update: PlanUpdate(plan, before!, after!, db, context); break;
                default: PlanDelete(plan, before, db); break;
            }
            return plan;
        }

        // ---------------------------------------------------------------- create

        private static void PlanCreate(ManagedPlan plan, RecordDocument doc, Lookup db, ManagedContext context)
        {
            string name = plan.Name;
            if (NameLimits.TooLong(PSCLASSID.RECORD, name) is string tooLong) plan.Problems.Add(tooLong);
            if (doc.Record.Length > 0 && !doc.Record.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                plan.Problems.Add($"record: is {doc.Record} but the folder is records/{name}/. Make them the same.");
            bool typeKnown = RecTypes.TryGetValue(doc.Type?.Trim() ?? "", out int recType);
            if (!typeKnown)
                plan.Problems.Add($"type: '{doc.Type}' can't be created here. Use one of: {string.Join(", ", RecTypes.Keys)}.");
            if (db.RecordExists(name))
                plan.Problems.Add($"Record {name} already exists. Edit its record.yaml (get it with get_definition) instead of creating it.");

            string? viewSql = null;
            if (recType == 1)
            {
                string viewPath = SyncPaths.Relative("records", name, "view.sql");
                viewSql = context.ReadFile(viewPath);
                // Its content is saved by this plan: it must be submitted too.
                plan.ContentFiles.Add(viewPath);
                if (string.IsNullOrWhiteSpace(viewSql))
                    plan.Problems.Add($"A view needs its SQL: write records/{name}/view.sql (the SELECT) and submit it with record.yaml.");
            }

            var rows = Rows(plan, doc.Fields);
            if (rows.Count == 0) plan.Problems.Add("fields: a record needs at least one field.");
            foreach (var row in rows) CheckNewRow(plan, row, db);
            var props = RecordProps(plan, doc, db);
            var space = typeKnown ? NewTablespace(plan, doc, recType, context) : null;
            if (plan.Problems.Count > 0 || plan.Waiting.Count > 0) return;

            plan.Operations.Add($"Create {doc.Type!.Trim().ToLowerInvariant()} record {name}" +
                                (doc.Description is { Length: > 0 } d ? $" \"{d}\"" : "") + $" with {rows.Count} field(s)" +
                                (Keys(rows) is { Length: > 0 } keys ? $"; keys {keys}" : ""));
            foreach (var p in props.Where(p => p.After.Length > 0 && p.Property != "RecDescr"))
                plan.Operations.Add($"{p.Yaml}: {p.After}");
            if (space is { } chosen)
                plan.Operations.Add($"Tablespace: {chosen.Name} ({chosen.DbName})" + (plan.UsesDefaultTablespace
                    ? " (the review window's choice for new tables; give tablespace: in record.yaml to pick another)" : ""));
            for (int i = 0; i < rows.Count; i++) plan.Operations.Add($"{i + 1}. {RowSummary(rows[i])}");
            if (viewSql != null) plan.Operations.Add($"Save the view SQL from records/{name}/view.sql");
            if (recType == 0 && !rows.Any(r => r.Values is { } v && (v.UseEdit & 1) != 0))
                plan.Warnings.Add("The table has no key field.");

            var w = new Writer();
            w.Line($"SQLExec(\"SELECT COUNT(*) FROM PSRECDEFN WHERE RECNAME = :1\", {Q(name)}, &n);");
            w.Line("If &n > 0 Then");
            w.Line($"   Return \"ERR: record {name} already exists\";");
            w.Line("End-If;");
            w.Line("&r = &rm.CreateDefn();");
            w.Line($"&r.RecName = {Q(name)};");
            w.Line($"&r.RecType = {recType};");
            w.Line("&r.BuildSeqNo = 1;");
            foreach (var p in props.Where(p => p.After.Length > 0)) w.Line($"ArSet(&r, \"{p.Property}\", {Q(p.After)});");
            if (space is { } s) w.Line($"ArSpace(&r, {Q(s.Name)}, {Q(s.DbName)});");
            for (int i = 0; i < rows.Count; i++)
            {
                w.Line($"&row = &r.Append_Rft({i});");
                NewRow(w, rows[i]);
            }
            plan.Program = Program(name, w, "SaveNewDefn", rows.Select(r => r.Name), null,
                viewSql == null ? null : $"ArViewSql({Q(name)}, {Q(viewSql.Trim())})", expectExists: true,
                space is { } built ? $"ArSpaceIs({Q(name)}, {Q(built.Name)})" : null);
            plan.AfterApply = recType switch
            {
                0 => $"Build {name} in App Designer (Build > Current Definition, Create Tables) to create the table.",
                1 => $"Build {name} in App Designer (Build > Current Definition, Create Views) to create the view.",
                _ => null,
            };
        }

        // ---------------------------------------------------------------- update

        private static void PlanUpdate(ManagedPlan plan, RecordDocument before, RecordDocument after, Lookup db, ManagedContext context)
        {
            string name = plan.Name;
            if (!after.Record.Trim().Equals(before.Record.Trim(), StringComparison.OrdinalIgnoreCase))
                plan.Problems.Add($"record: renaming ({before.Record} to {after.Record}) isn't supported. Put the name back.");
            if (!string.Equals(after.Type?.Trim(), before.Type?.Trim(), StringComparison.OrdinalIgnoreCase))
                plan.Problems.Add($"type: changing a record from {before.Type} to {after.Type} isn't supported here. Put it back; " +
                                  "the developer changes the type in App Designer.");
            if (Yaml(UserIndexes(before)) != Yaml(UserIndexes(after)))
                plan.Problems.Add("indexes: only the key index (_) can change, and it follows the fields' key flags. " +
                                  "Put the other indexes back as they were; the developer changes those in App Designer.");
            Ignored(plan, "peoplecode", Yaml(before.Peoplecode) != Yaml(after.Peoplecode), "record PeopleCode is in the .pcode files");
            Ignored(plan, "raw", Yaml(before.Raw) != Yaml(after.Raw), "it's read-only");
            Ignored(plan, "owner_id", before.OwnerId != after.OwnerId, "it isn't changed from here");
            Ignored(plan, "view_sql", Yaml(before.ViewSql) != Yaml(after.ViewSql), "edit view.sql itself");
            Ignored(plan, "query", before.Query != after.Query, "a query view follows its query");

            var oldRows = Rows(plan, before.Fields, quiet: true);
            var newRows = Rows(plan, after.Fields);
            if (newRows.Count == 0) plan.Problems.Add("fields: a record needs at least one field.");
            var oldByName = oldRows.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
            var newNames = new HashSet<string>(newRows.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);

            if (newRows.Any(r => r.Doc.Type != null && oldByName.TryGetValue(r.Name, out var o) && o.Doc.Type != null &&
                                 !string.Equals(o.Doc.Type, r.Doc.Type, StringComparison.OrdinalIgnoreCase)))
                plan.Warnings.Add("A field's type in record.yaml is only shown for reference and isn't applied: change the field's " +
                                  "own fields/FIELD.yaml.");
            foreach (var row in newRows)
            {
                if (oldByName.TryGetValue(row.Name, out var old))
                {
                    if (old.IsSubrecord != row.IsSubrecord)
                        plan.Problems.Add($"{row.Name}: was {(old.IsSubrecord ? "a subrecord" : "a field")}, now marked as {(row.IsSubrecord ? "a subrecord" : "a field")}. Put it back.");
                    else if (!row.IsSubrecord) row.Values = Values(plan, row.Doc, db, checkLabel: false);
                    if (!row.IsSubrecord && old.Values is { } ov && row.Values is { } nv && ov.LabelId != nv.LabelId && nv.LabelId.Length > 0 &&
                        !db.LabelExists(row.Name, nv.LabelId))
                        plan.Problems.Add($"{row.Name}: field {row.Name} has no label {nv.LabelId}.");
                }
                else CheckNewRow(plan, row, db);
            }
            var removed = oldRows.Where(r => !newNames.Contains(r.Name)).ToList();
            foreach (var row in removed.Where(r => !r.IsSubrecord))
            {
                var programs = before.Peoplecode.Where(p => p.Field.Equals(row.Name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Event).ToList();
                if (programs.Count > 0)
                    plan.Problems.Add($"{row.Name} has record PeopleCode ({string.Join(", ", programs)}). Removing the field would leave " +
                                      "those programs behind: keep the field, or ask the developer to delete the PeopleCode first.");
            }
            var props = RecordProps(plan, after, db, before);
            string oldSpace = (before.Tablespace ?? "").Trim().ToUpperInvariant(), newSpace = (after.Tablespace ?? "").Trim().ToUpperInvariant();
            (string Name, string DbName)? move = null;
            if (newSpace.Length > 0 && newSpace != oldSpace)
            {
                if (!HasTablespace(before.Type))
                    plan.Problems.Add($"tablespace: a {before.Type?.Trim()} record has no tablespace (only tables and temporary tables do). Remove tablespace.");
                else
                {
                    move = KnownTablespace(plan, newSpace, context);
                    if (move != null && db.PlatformTablespaces(name) is { Count: > 0 } platformRows)
                        plan.Warnings.Add($"{name} also has platform-specific tablespace rows ({string.Join(", ", platformRows.Select(r => $"DBTYPE {r.DbType}: {r.Space}"))}). " +
                                          "Only the generic row changes here; App Designer builds on that platform with its own row, so change it there " +
                                          "(Tools > Data Administration > Set Tablespace) if the table should move on that platform too.");
                }
            }
            else if (newSpace.Length == 0 && oldSpace.Length > 0)
                plan.Warnings.Add($"tablespace was left out, which changes nothing: {name} stays in {oldSpace}. To move the table, give another tablespace.");
            if (plan.Problems.Count > 0 || plan.Waiting.Count > 0) return;

            // Rows that stay put: the longest run already in the new order. The rest are taken out and put back
            // in place (a move is delete + insert, the row's properties carried over).
            var common = oldRows.Where(r => newNames.Contains(r.Name)).Select(r => r.Name).ToList();
            var newIndex = newRows.Select((r, i) => (r.Name, i)).ToDictionary(x => x.Name, x => x.i, StringComparer.OrdinalIgnoreCase);
            var stay = LongestIncreasing(common, n => newIndex[n]);

            var w = new Writer();
            var current = oldRows.Select(r => r.Name).ToList();
            var stashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var moved = new List<string>();
            for (int i = current.Count - 1; i >= 0; i--)
            {
                string row = current[i];
                if (!newNames.Contains(row))
                {
                    plan.Operations.Add($"Remove {(oldByName[row].IsSubrecord ? "subrecord" : "field")} {row}");
                    w.Line($"&r.Delete_Rft({i + 1});");
                    current.RemoveAt(i);
                }
                else if (!stay.Contains(row))
                {
                    if (!oldByName[row].IsSubrecord)
                    {
                        string stash = $"&s{stashes.Count + 1}";
                        stashes[row] = stash;
                        w.Line($"{stash} = ArStash(&r.Get_Rft({i + 1}), &copy);");
                    }
                    w.Line($"&r.Delete_Rft({i + 1});");
                    current.RemoveAt(i);
                    moved.Add(row);
                }
            }
            for (int i = 0; i < newRows.Count; i++)
            {
                var row = newRows[i];
                if (i < current.Count && current[i].Equals(row.Name, StringComparison.OrdinalIgnoreCase)) continue;
                w.Line($"&row = &r.Append_Rft({i});");
                if (stashes.TryGetValue(row.Name, out string? stash))
                {
                    w.Line($"ArSet(&row, \"FieldName\", {Q(row.Name)});");
                    w.Line($"ArRestore(&row, &copy, {stash});");
                    plan.Operations.Add($"Move {row.Name} to position {i + 1}");
                }
                else if (oldByName.ContainsKey(row.Name))
                {
                    NewRow(w, row); // a subrecord row: nothing to carry over
                    plan.Operations.Add($"Move subrecord {row.Name} to position {i + 1}");
                }
                else
                {
                    NewRow(w, row);
                    plan.Operations.Add($"Add at position {i + 1}: {RowSummary(row)}");
                }
                current.Insert(i, row.Name);
            }
            for (int i = 0; i < newRows.Count; i++)
            {
                var row = newRows[i];
                if (row.IsSubrecord || !oldByName.TryGetValue(row.Name, out var old) || old.Values == null || row.Values == null) continue;
                var sets = Differences(old.Values, row.Values);
                if (sets.Count == 0) continue;
                w.Line($"&row = &r.Get_Rft({i + 1});");
                foreach (var (property, value, _) in sets) w.Line($"ArSet(&row, \"{property}\", {value});");
                plan.Operations.Add($"{row.Name}: {string.Join("; ", sets.Select(s => s.Description).Where(d => d.Length > 0))}");
            }
            foreach (var p in props.Where(p => p.Before != p.After))
            {
                w.Line($"ArSet(&r, \"{p.Property}\", {Q(p.After)});");
                plan.Operations.Add(p.After.Length == 0 ? $"{p.Yaml}: clear (was {p.Before})"
                    : p.Before.Length == 0 ? $"{p.Yaml}: {p.After}" : $"{p.Yaml}: {p.Before} -> {p.After}");
            }
            if (move is { } to)
            {
                // The generic row (every platform) changes in place, or is added; platform-specific rows are left alone.
                w.Line($"ArSpace(&r, {Q(to.Name)}, {Q(to.DbName)});");
                plan.Operations.Add(oldSpace.Length == 0 ? $"tablespace: {to.Name} ({to.DbName})" : $"tablespace: {oldSpace} -> {to.Name} ({to.DbName})");
            }
            if (plan.Operations.Count == 0) return; // nothing the database holds changed

            var prologue = new Writer();
            prologue.Line($"&r = &rm.GetDefnToUpdate(create %metadata:Key(Key:Class_Record, {Q(name)}));");
            prologue.Line("If &r = Null Then");
            prologue.Line($"   Return \"ERR: record {name} not found\";");
            prologue.Line("End-If;");
            prologue.Line($"If ArRowNames(&r) <> {Q(string.Join(",", oldRows.Select(r => r.Name)))} Then");
            prologue.Line($"   Return \"ERR: {name}'s fields aren't the ones synced: \" | ArRowNames(&r);");
            prologue.Line("End-If;");
            prologue.Append(w);
            plan.Program = Program(name, prologue, "UpdateDefn", newRows.Select(r => r.Name), stashes.Count, null, expectExists: true,
                move is { } movedTo ? $"ArSpaceIs({Q(name)}, {Q(movedTo.Name)})" : null);

            bool table = before.Type?.Trim().Equals("table", StringComparison.OrdinalIgnoreCase) == true;
            bool structure = removed.Count > 0 || newRows.Any(r => !oldByName.ContainsKey(r.Name)) ||
                             newRows.Any(r => oldByName.TryGetValue(r.Name, out var o) && o.Values != null && r.Values != null &&
                                              ((o.Values.UseEdit ^ r.Values.UseEdit) & (1 | 2 | 64)) != 0);
            if (removed.Any(r => !r.IsSubrecord) && table)
                plan.Warnings.Add($"Removing {string.Join(", ", removed.Where(r => !r.IsSubrecord).Select(r => r.Name))}: the column's data is lost when the table is altered.");
            if (removed.Count > 0 && db.PagesUsing(name, removed.Select(r => r.Name)) is { Count: > 0 } pages)
                plan.Warnings.Add($"Pages still have removed fields of {name}: {string.Join(", ", pages)}. Those page fields stop working.");
            string? moveNote = move is { } target ? $" The table moves to tablespace {target.Name} only when it's rebuilt." : null;
            plan.AfterApply = before.Type?.Trim().ToLowerInvariant() switch
            {
                "table" when structure => $"Build {name} in App Designer (Build > Current Definition, Alter Tables) so the table and its indexes match." + moveNote,
                "table" when move != null => $"Build {name} in App Designer (Build > Current Definition, Alter Tables) to rebuild it in its new tablespace." + moveNote,
                "temporary_table" when move != null => $"Build {name} in App Designer (Build > Current Definition, Create Tables) so its tables are created in the new tablespace." + moveNote,
                "view" when structure => $"Build {name} in App Designer (Create Views) so the view matches.",
                "subrecord" when structure => $"Records that include subrecord {name} change too: build those tables.",
                _ => null,
            };
        }

        // ---------------------------------------------------------------- delete

        private static void PlanDelete(ManagedPlan plan, RecordDocument? before, Lookup db)
        {
            string name = plan.Name;
            if (!db.RecordExists(name))
            {
                plan.Problems.Add($"Record {name} isn't in the database (already deleted?).");
                return;
            }
            foreach (string blocker in db.DeleteBlockers(name)) plan.Problems.Add(blocker);
            if (plan.Problems.Count > 0)
            {
                plan.Problems.Add($"Deleting {name} would leave those pointing at nothing: remove the uses first, or keep the record.");
                return;
            }
            WebLibraries.WarnUses(plan, db.DataManager, name);
            bool table = before?.Type?.Trim().Equals("table", StringComparison.OrdinalIgnoreCase) == true;
            // A record delete leaves the view's SQL behind (verified live): delete it too.
            bool viewText = before?.Type?.Trim().ToLowerInvariant() is "view" or "dynamic_view";
            plan.Operations.Add($"Delete record {name} (its fields and indexes{(viewText ? ", then its view SQL" : "")})");
            // RecordDefn DeleteDefn leaves the record's PeopleCode behind (committed runs on EP92U058, 2026-12-11, a derived
            // and a SQL table record: PSPCMPROG, PSPCMTXT and PSPCMNAME rows stay; the 2026-12-10 note that it went was a
            // rolled-back run). So the program deletes each program first (PeopleCodeProgram_Manager, as for pages), checks
            // none is left, then deletes the record; Apply then removes the record's files.
            List<ProgramKeys> programs;
            try
            {
                programs = db.RecordProgramKeys(name, out bool capped);
                if (capped)
                {
                    plan.Problems.Add($"{name} has {Lookup.MaxProgramRows} or more PSPCMPROG rows of record PeopleCode, more than AppRefiner reads " +
                                      $"(at most {Lookup.MaxProgramRows}) to plan the delete: delete its PeopleCode in App Designer first, or delete the record there.");
                    return;
                }
            }
            catch (Exception ex)
            {
                plan.Problems.Add($"AppRefiner couldn't list {name}'s record PeopleCode ({ex.Message}), which the delete removes first " +
                                  "(the record delete alone leaves it behind). Try again.");
                return;
            }
            var labels = programs.Select(p => string.Join(".", p.Pairs.Skip(1).Select(k => k.Value))).ToList();
            if (programs.Count > 0)
                plan.Operations.Add($"This also deletes its record PeopleCode ({programs.Count} program{(programs.Count == 1 ? "" : "s")}: " +
                                    $"{string.Join(", ", labels.Take(10))}{(labels.Count > 10 ? ", ..." : "")})");
            plan.RemovesFolder = true;
            var functions = new StringBuilder();
            for (int k = 0; k < programs.Count; k++)
                functions.Append(ProgramDeletion.DeleteFunction($"ArDeletePc{k + 1}", programs[k], $"{name}.{labels[k]}", missingIsOk: true)).Append('\n');
            var w = new Writer();
            w.Line($"SQLExec(\"SELECT COUNT(*) FROM PSRECDEFN WHERE RECNAME = :1\", {Q(name)}, &n);");
            w.Line("If &n = 0 Then");
            w.Line($"   Return \"ERR: record {name} not found\";");
            w.Line("End-If;");
            // The programs are the ones planned: one added since would be left behind. One PROGSEQ 0 row per program.
            w.Line($"SQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1 AND PROGSEQ = 0\", {Q(name)}, &n);");
            w.Line($"If &n <> {programs.Count} Then");
            w.Line($"   Return \"ERR: record {name}'s PeopleCode changed since this was planned (\" | &n | \" programs, not {programs.Count}; nothing was deleted; re-sync it)\";");
            w.Line("End-If;");
            for (int k = 0; k < programs.Count; k++)
            {
                w.Line($"&pcMsg = ArDeletePc{k + 1}();");
                w.Line("If Left(&pcMsg, 2) <> \"OK\" Then");
                w.Line($"   Return \"ERR: record PeopleCode \" | {Q($"{name}.{labels[k]}")} | \": \" | &pcMsg;");
                w.Line("End-If;");
            }
            w.Line($"SQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1\", {Q(name)}, &n);");
            w.Line("If &n > 0 Then");
            w.Line($"   Return \"ERR: record {name} still has record PeopleCode (\" | &n | \" PSPCMPROG rows; the record wasn't deleted)\";");
            w.Line("End-If;");
            w.Line($"If &rm.DeleteDefn(create %metadata:Key(Key:Class_Record, {Q(name)})) Then");
            w.Line($"   Return \"OK: deleted {name}\";");
            w.Line("End-If;");
            w.Line("Return \"ERR: DeleteDefn returned False\";");
            plan.Program = Program(name, w, null, Array.Empty<string>(), null,
                viewText ? $"ArDeleteViewSql({Q(name)})" : null, expectExists: false, functions: functions.ToString());
            plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there." +
                (table ? $" The table itself (PS_{name}, or its SQL table name) is still in the database: drop it if nothing needs its data." : "");
        }

        // ---------------------------------------------------------------- rows

        private sealed class Row
        {
            public Row(RecordFieldDocument doc, string name)
            {
                Doc = doc;
                Name = name;
            }

            public RecordFieldDocument Doc { get; }
            public string Name { get; }
            public bool IsSubrecord => Doc.Subrecord == true;
            public RowValues? Values { get; set; }
        }

        /// <summary>What a field row stores that record.yaml sets.</summary>
        private sealed record RowValues(int UseEdit, int UseEdit2, string EditTable, string DefRecName, string DefFieldName, string SetCntrlFld, string LabelId);

        private static List<Row> Rows(ManagedPlan plan, List<RecordFieldDocument> fields, bool quiet = false)
        {
            var rows = new List<Row>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in fields)
            {
                string name = (f.Name ?? "").Trim().ToUpperInvariant();
                if (name.Length == 0)
                {
                    if (!quiet) plan.Problems.Add("fields: a row has no name.");
                    continue;
                }
                if (!seen.Add(name))
                {
                    if (!quiet) plan.Problems.Add($"fields: {name} is listed twice.");
                    continue;
                }
                var row = new Row(f, name);
                if (!row.IsSubrecord) row.Values = Values(quiet ? null : plan, f, null, checkLabel: false);
                rows.Add(row);
            }
            return rows;
        }

        /// <summary>A row that isn't on the record yet: the field (or subrecord) must exist.</summary>
        private static void CheckNewRow(ManagedPlan plan, Row row, Lookup db)
        {
            if (row.IsSubrecord)
            {
                if (NameLimits.TooLong(PSCLASSID.RECORD, row.Name) is string tooLong) plan.Problems.Add(tooLong);
                else if (db.RecordType(row.Name) is not { } type)
                    plan.Problems.Add($"Subrecord {row.Name} doesn't exist. Create it first (records/{row.Name}/record.yaml, type subrecord) and have it applied.");
                else if (type != 3)
                    plan.Problems.Add($"{row.Name} is a {RecordSyncHandler.RecordTypeName(type)} record, not a subrecord: only subrecords can be included.");
                return;
            }
            if (NameLimits.TooLong(PSCLASSID.FIELD, row.Name) is string fieldTooLong)
            {
                plan.Problems.Add(fieldTooLong);
                return;
            }
            if (!db.FieldExists(row.Name))
                plan.Waiting.Add(new ManagedDependency("field", row.Name,
                    $"Field {row.Name} doesn't exist yet: create it (fields/{row.Name}.yaml) and apply that first.",
                    FieldSyncHandler.PathFor(row.Name)));
            row.Values = Values(plan, row.Doc, db, checkLabel: true);
        }

        private static RowValues? Values(ManagedPlan? plan, RecordFieldDocument f, Lookup? db, bool checkLabel)
        {
            string name = (f.Name ?? "").Trim().ToUpperInvariant();
            int useEdit = (f.UseEdit ?? 0) & ~(FlagBits | DefaultLabelBit);
            foreach (var (flag, bit) in Flags)
                if (FlagValue(f, flag)) useEdit |= bit;

            string label = (f.LabelId ?? "").Trim();
            useEdit = label.Length == 0 ? useEdit | DefaultLabelBit : useEdit & ~DefaultLabelBit;

            string prompt = (f.PromptTable ?? "").Trim().ToUpperInvariant();
            string defRec = "", defField = "";
            if (!string.IsNullOrEmpty(f.DefaultFrom))
            {
                var parts = f.DefaultFrom.Trim().ToUpperInvariant().Split('.');
                if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) plan?.Problems.Add($"{name}: default_from is RECORD.FIELD, not '{f.DefaultFrom}'.");
                else (defRec, defField) = (parts[0], parts[1]);
                if (!string.IsNullOrEmpty(f.DefaultValue)) plan?.Problems.Add($"{name}: give default_value or default_from, not both.");
            }
            else if (f.DefaultValue != null)
            {
                defField = f.DefaultValue;
                if (defField.Length > MaxDefaultConstant) plan?.Problems.Add($"{name}: default_value is at most {MaxDefaultConstant} characters.");
            }
            if (plan != null)
            {
                if (prompt.Length > 0 && NameLimits.TooLong(PSCLASSID.RECORD, prompt) is string p1) plan.Problems.Add($"{name}: prompt_table: {p1}");
                if ((useEdit & 16384) != 0 && prompt.Length == 0) plan.Problems.Add($"{name}: prompt_table_edit needs a prompt_table.");
                if (label.Length > 18) plan.Problems.Add($"{name}: label_id is at most 18 characters.");
                if (db != null)
                {
                    if (prompt.Length > 0 && !prompt.StartsWith('%') && !db.RecordExists(prompt))
                        plan.Warnings.Add($"{name}: prompt table {prompt} doesn't exist (yet).");
                    if (checkLabel && label.Length > 0 && !db.LabelExists(name, label))
                        plan.Problems.Add($"{name}: field {name} has no label {label}.");
                }
            }
            return new RowValues(useEdit, f.UseEdit2 ?? 0, prompt, defRec, defField, (f.SetControlField ?? "").Trim().ToUpperInvariant(), label);
        }

        private static bool FlagValue(RecordFieldDocument f, string flag) => flag switch
        {
            "key" => f.Key == true,
            "duplicate_order_key" => f.DuplicateOrderKey == true,
            "system_maintained" => f.SystemMaintained == true,
            "audit_add" => f.AuditAdd == true,
            "alternate_search_key" => f.AlternateSearchKey == true,
            "list_box_item" => f.ListBoxItem == true,
            "descending_key" => f.DescendingKey == true,
            "audit_change" => f.AuditChange == true,
            "required" => f.Required == true,
            "translate_table_edit" => f.TranslateTableEdit == true,
            "audit_delete" => f.AuditDelete == true,
            "search_key" => f.SearchKey == true,
            "reasonable_date" => f.ReasonableDate == true,
            "yes_no_table_edit" => f.YesNoTableEdit == true,
            "prompt_table_edit" => f.PromptTableEdit == true,
            "auto_update" => f.AutoUpdate == true,
            _ => false,
        };

        private static List<(string Property, string Value, string Description)> Differences(RowValues old, RowValues now)
        {
            var sets = new List<(string, string, string)>();
            if (old.UseEdit != now.UseEdit)
            {
                var on = Flags.Where(f => (now.UseEdit & f.Bit) != 0 && (old.UseEdit & f.Bit) == 0).Select(f => f.Name).ToList();
                var off = Flags.Where(f => (old.UseEdit & f.Bit) != 0 && (now.UseEdit & f.Bit) == 0).Select(f => f.Name).ToList();
                string text = string.Join(", ", on.Select(n => n + " on").Concat(off.Select(n => n + " off")));
                sets.Add(("UseEdit", now.UseEdit.ToString(), text)); // only the label bit: the label_id line says it
            }
            if (old.UseEdit2 != now.UseEdit2) sets.Add(("UseEdit2", now.UseEdit2.ToString(), $"use_edit2 {now.UseEdit2}"));
            void Text(string property, string yaml, string a, string b)
            {
                if (a != b) sets.Add((property, Q(b), b.Length == 0 ? $"{yaml} cleared" : $"{yaml} {b}"));
            }
            Text("EditTable", "prompt_table", old.EditTable, now.EditTable);
            if (old.DefRecName != now.DefRecName || old.DefFieldName != now.DefFieldName)
            {
                sets.Add(("DefRecName", Q(now.DefRecName), ""));
                sets.Add(("DefFieldName", Q(now.DefFieldName), now.DefRecName.Length > 0 ? $"default {now.DefRecName}.{now.DefFieldName}"
                    : now.DefFieldName.Length > 0 ? $"default \"{now.DefFieldName}\"" : "default cleared"));
            }
            Text("SetCntrlFld", "set_control_field", old.SetCntrlFld, now.SetCntrlFld);
            Text("LabelID", "label_id", old.LabelId, now.LabelId);
            return sets.Select(s => (s.Item1, s.Item2, s.Item3)).ToList();
        }

        /// <summary>A new (or moved subrecord) row's code, after <c>&amp;row = &amp;r.Append_Rft(n);</c>.</summary>
        private static void NewRow(Writer w, Row row)
        {
            w.Line($"ArSet(&row, \"FieldName\", {Q(row.Name)});");
            if (row.IsSubrecord)
            {
                w.Line($"ArSet(&row, \"FieldType\", {SubrecordFieldType});");
                return;
            }
            var v = row.Values!;
            w.Line($"ArSet(&row, \"UseEdit\", {v.UseEdit});");
            w.Line($"ArSet(&row, \"DefGUICtl\", {DefGuiControl});");
            if (v.UseEdit2 != 0) w.Line($"ArSet(&row, \"UseEdit2\", {v.UseEdit2});");
            if (v.EditTable.Length > 0) w.Line($"ArSet(&row, \"EditTable\", {Q(v.EditTable)});");
            if (v.DefRecName.Length > 0) w.Line($"ArSet(&row, \"DefRecName\", {Q(v.DefRecName)});");
            if (v.DefFieldName.Length > 0) w.Line($"ArSet(&row, \"DefFieldName\", {Q(v.DefFieldName)});");
            if (v.SetCntrlFld.Length > 0) w.Line($"ArSet(&row, \"SetCntrlFld\", {Q(v.SetCntrlFld)});");
            if (v.LabelId.Length > 0) w.Line($"ArSet(&row, \"LabelID\", {Q(v.LabelId)});");
        }

        private static string RowSummary(Row row)
        {
            if (row.IsSubrecord) return $"subrecord {row.Name}";
            var v = row.Values!;
            var parts = Flags.Where(f => (v.UseEdit & f.Bit) != 0).Select(f => f.Name).ToList();
            if (v.EditTable.Length > 0) parts.Add($"prompt {v.EditTable}");
            if (v.DefRecName.Length > 0) parts.Add($"default {v.DefRecName}.{v.DefFieldName}");
            else if (v.DefFieldName.Length > 0) parts.Add($"default \"{v.DefFieldName}\"");
            if (v.LabelId.Length > 0) parts.Add($"label {v.LabelId}");
            return parts.Count == 0 ? row.Name : $"{row.Name} ({string.Join(", ", parts)})";
        }

        private static string Keys(List<Row> rows) =>
            string.Join(", ", rows.Where(r => r.Values is { } v && (v.UseEdit & 1) != 0).Select(r => r.Name));

        // ---------------------------------------------------------------- record properties

        private sealed record Prop(string Yaml, string Property, string Before, string After);

        private static List<Prop> RecordProps(ManagedPlan plan, RecordDocument doc, Lookup db, RecordDocument? before = null)
        {
            var props = new List<Prop>();
            void Add(string yaml, string property, Func<RecordDocument, string?> get, int max, bool upper = true, bool isRecord = false)
            {
                string Norm(string? s) => upper ? (s ?? "").Trim().ToUpperInvariant() : (s ?? "").Trim();
                string after = Norm(get(doc));
                string old = before == null ? "" : Norm(get(before));
                if (after.Length > max) plan.Problems.Add($"{yaml}: at most {max} characters.");
                if (isRecord && after.Length > 0 && after != old && !db.RecordExists(after))
                    plan.Warnings.Add($"{yaml}: record {after} doesn't exist (yet).");
                props.Add(new Prop(yaml, property, old, after));
            }
            Add("description", "RecDescr", d => d.Description, MaxDescription, upper: false);
            Add("long_description", "DescrLong", d => d.LongDescription?.Replace("\r\n", "\n").TrimEnd(), 10000, upper: false);
            Add("sql_table_name", "SqlTableName", d => d.SqlTableName, 18);
            Add("parent_record", "ParentRecName", d => d.ParentRecord, 15, isRecord: true);
            Add("related_language_record", "RelLangRecName", d => d.RelatedLanguageRecord, 15, isRecord: true);
            Add("query_security_record", "QrySecRecName", d => d.QuerySecurityRecord, 15, isRecord: true);
            Add("audit_record", "AuditRecName", d => d.AuditRecord, 15, isRecord: true);
            Add("set_control_field", "SetCntrlFld", d => d.SetControlField, 18);
            return props;
        }

        // ---------------------------------------------------------------- tablespace

        /// <summary>Record types that have a tablespace (PSRECTBLSPC): table and temporary table.</summary>
        private static bool HasTablespace(string? type) => type?.Trim().ToLowerInvariant() is "table" or "temporary_table";

        /// <summary>
        /// A new record's tablespace: a table's own <c>tablespace</c> (it must be one PSTBLSPCCAT has), else the review window's
        /// default (<see cref="ManagedContext.DefaultTablespace"/>); null for other types, which mustn't give one.
        /// </summary>
        private static (string Name, string DbName)? NewTablespace(ManagedPlan plan, RecordDocument doc, int recType, ManagedContext context)
        {
            string given = (doc.Tablespace ?? "").Trim();
            if (recType != 0)
            {
                if (given.Length > 0)
                    plan.Problems.Add($"tablespace: a {doc.Type?.Trim()} record has no tablespace (only tables do). Remove tablespace.");
                return null;
            }
            if (given.Length > 0) return KnownTablespace(plan, given, context);
            plan.UsesDefaultTablespace = true;
            var chosen = context.DefaultTablespace();
            // The default only fails when there's nothing to choose from (the review window offers PSTBLSPCCAT's list).
            if (chosen == null)
                plan.Problems.Add("tablespace: PSTBLSPCCAT lists no tablespaces; give tablespace: in record.yaml or ask the DBA.");
            return chosen;
        }

        /// <summary>The PSTBLSPCCAT entry for <paramref name="name"/>, or null with a problem naming close matches.</summary>
        private static (string Name, string DbName)? KnownTablespace(ManagedPlan plan, string name, ManagedContext context)
        {
            var list = context.Tablespaces();
            if (RecordTablespaces.Find(list, name) is { } found) return found;
            var close = RecordTablespaces.CloseMatches(list, name);
            plan.Problems.Add($"tablespace: {name.ToUpperInvariant()} isn't one of the tablespaces App Designer offers (PSTBLSPCCAT)." +
                              (close.Count > 0 ? $" Close matches: {string.Join(", ", close)}." : "") +
                              " find_definitions with kinds [\"tablespace\"] lists them.");
            return null;
        }

        // ---------------------------------------------------------------- program

        /// <summary>
        /// The whole program: the helpers, a generated <c>ArApply</c> (the edit in <paramref name="body"/>, then a row
        /// check and the save), optionally the view SQL, then a check that the record is there (or gone), and optionally that
        /// PSRECTBLSPC has the tablespace (<paramref name="spaceCheck"/>).
        /// </summary>
        private static string Program(string name, Writer body, string? save, IEnumerable<string> finalRows, int? stashes,
            string? viewSqlCall, bool expectExists, string? spaceCheck = null, string? functions = null)
        {
            var w = new Writer();
            w.Line("Function ArApply() Returns string");
            w.Indent();
            w.Line("Local %metadata:RecordDefn:RecordDefn_Manager &rm = create %metadata:RecordDefn:RecordDefn_Manager();");
            w.Line("Local %metadata:RecordDefn:RecordDefn &r;");
            w.Line("Local object &row;");
            w.Line("Local integer &n;");
            if (functions != null) w.Line("Local string &pcMsg;");
            w.Line($"Local array of string &copy = CreateArray({string.Join(", ", CopiedRowProperties.Select(Q))});");
            for (int i = 1; i <= (stashes ?? 0); i++) w.Line($"Local array of any &s{i};");
            w.Line("&arErr = \"\";");
            w.Line("try");
            w.Indent();
            w.Append(body);
            if (save != null)
            {
                w.Line("If All(&arErr) Then");
                w.Line("   Return \"ERR: \" | &arErr;");
                w.Line("End-If;");
                w.Line($"If ArRowNames(&r) <> {Q(string.Join(",", finalRows))} Then");
                w.Line("   Return \"ERR: the fields came out as \" | ArRowNames(&r);");
                w.Line("End-If;");
                w.Line($"If &r.{save}() Then");
                w.Line($"   Return \"OK: {save} {name}\";");
                w.Line("End-If;");
                w.Line($"Return \"ERR: {save} returned False\";");
            }
            w.Outdent();
            w.Line("catch Exception &e");
            w.Line("   Return \"ERR: \" | &e.ToString();");
            w.Line("end-try;");
            w.Outdent();
            w.Line("End-Function;");
            w.Line("");

            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{name}", "ArApply()");
            if (viewSqlCall != null) script.Step($"{name} view SQL", viewSqlCall);
            script.Step("check", $"ArRecordIs({Q(name)}, {(expectExists ? "True" : "False")})");
            if (spaceCheck != null) script.Step($"{name} tablespace", spaceCheck);
            return MetadataTemplates.BuildProgram(functions != null ? new[] { "RecordDefn", "SqlRepositoryDefn", "PeopleCodeProgram" } : new[] { "RecordDefn", "SqlRepositoryDefn" },
                new[] { MetadataTemplates.RecordHelpers }, (functions ?? "") + w.Text + script.Build());
        }

        private sealed class Writer
        {
            private readonly List<string> lines = new();
            private int depth;

            public void Line(string line) => lines.Add(line.Length == 0 ? "" : new string(' ', depth * 3) + line);
            public void Indent() => depth++;
            public void Outdent() => depth--;
            public void Append(Writer other) { foreach (var l in other.lines) Line(l); }
            public string Text => string.Join("\n", lines) + "\n";
        }

        private static string Q(string value) => MetadataTemplates.Str(value);

        // ---------------------------------------------------------------- helpers

        /// <summary>The largest set of items whose <paramref name="position"/>s are already increasing (kept in place).</summary>
        private static HashSet<string> LongestIncreasing(List<string> items, Func<string, int> position)
        {
            int n = items.Count;
            var length = new int[n];
            var previous = new int[n];
            int best = -1;
            for (int i = 0; i < n; i++)
            {
                length[i] = 1;
                previous[i] = -1;
                for (int j = 0; j < i; j++)
                    if (position(items[j]) < position(items[i]) && length[j] + 1 > length[i])
                    {
                        length[i] = length[j] + 1;
                        previous[i] = j;
                    }
                if (best < 0 || length[i] > length[best]) best = i;
            }
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = best; i >= 0; i = previous[i]) keep.Add(items[i]);
            return keep;
        }

        private static bool TryParse(string yaml, out RecordDocument? doc, out string? why)
        {
            try
            {
                doc = SyncYaml.Deserializer.Deserialize<RecordDocument>(yaml) ?? new RecordDocument();
                doc.Fields ??= new();
                doc.Indexes ??= new();
                doc.Peoplecode ??= new();
                doc.ViewSql ??= new();
                why = null;
                return true;
            }
            catch (Exception ex)
            {
                doc = null;
                why = ex.InnerException?.Message ?? ex.Message;
                return false;
            }
        }

        private static List<RecordIndexDocument> UserIndexes(RecordDocument doc) =>
            doc.Indexes.Where(i => !string.Equals(i.Type, "key", StringComparison.OrdinalIgnoreCase)).ToList();

        private static string Yaml(object? value) => value == null ? "" : SyncYaml.Serializer.Serialize(value);

        private static void Ignored(ManagedPlan plan, string key, bool changed, string why)
        {
            if (changed) plan.Warnings.Add($"{key} changed, which isn't applied ({why}).");
        }

        /// <summary>Database checks the plan needs.</summary>
        private sealed class Lookup
        {
            private readonly IDataManager dm;

            public Lookup(IDataManager dataManager) => dm = dataManager;
            public IDataManager DataManager => dm;

            public bool RecordExists(string name) => RecordType(name) != null;

            public int? RecordType(string name)
            {
                var row = Query("PSRECDEFN", new[] { "RECNAME" }, new[] { name }, 1).FirstOrDefault();
                if (row == null) return null;
                return int.TryParse(row["RECTYPE"]?.ToString(), out int type) ? type : -1;
            }

            public bool FieldExists(string name) => DefinitionVersions.RowExists(dm, "PSDBFIELD", new[] { "FIELDNAME" }, new[] { name });

            public bool LabelExists(string field, string label) =>
                DefinitionVersions.RowExists(dm, "PSDBFLDLABL", new[] { "FIELDNAME", "LABEL_ID" }, new[] { field, label });

            /// <summary>The record's PSRECTBLSPC rows for one platform (DBTYPE not blank), as (DbType, Space).</summary>
            public List<(string DbType, string Space)> PlatformTablespaces(string record) =>
                Query("PSRECTBLSPC", new[] { "RECNAME" }, new[] { record }, 20)
                    .Select(r => (DbType: Text(r, "DBTYPE"), Space: Text(r, "DDLSPACENAME")))
                    .Where(r => r.DbType.Length > 0 && r.Space.Length > 0)
                    .OrderBy(r => r.DbType, StringComparer.Ordinal)
                    .ToList();

            public List<string> PagesUsing(string record, IEnumerable<string> fields)
            {
                var pages = new List<string>();
                foreach (string field in fields)
                {
                    foreach (DataRow row in Query("PSPNLFIELD", new[] { "RECNAME", "FIELDNAME" }, new[] { record, field }, 20))
                        pages.Add(Text(row, "PNLNAME"));
                }
                return pages.Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            /// <summary>Uses of the record that a delete would break, as messages.</summary>
            public List<string> DeleteBlockers(string name)
            {
                var found = new List<string>();
                void Uses(string what, string table, string column, string show, Func<DataRow, bool>? filter = null)
                {
                    try
                    {
                        var names = Query(table, new[] { column }, new[] { name }, 50)
                            .Where(r => filter == null || filter(r)).Select(r => Text(r, show)).Where(s => s.Length > 0)
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        if (names.Count > 0) found.Add($"{what}: {string.Join(", ", names.Take(10))}{(names.Count > 10 ? ", ..." : "")}");
                    }
                    catch (Exception ex)
                    {
                        found.Add($"AppRefiner couldn't check {what.ToLowerInvariant()} ({ex.Message}).");
                    }
                }
                Uses("Used on pages", "PSPNLFIELD", "RECNAME", "PNLNAME");
                Uses("Search record of components", "PSPNLGRPDEFN", "SEARCHRECNAME", "PNLGRPNAME");
                Uses("Add search record of components", "PSPNLGRPDEFN", "ADDSRCHRECNAME", "PNLGRPNAME");
                Uses("Included as a subrecord in", "PSRECFIELD", "FIELDNAME", "RECNAME", r => Text(r, "SUBRECORD") == "Y");
                Uses("Prompt table of fields on", "PSRECFIELD", "EDITTABLE", "RECNAME");
                Uses("Parent record of", "PSRECDEFN", "PARENTRECNAME", "RECNAME");
                Uses("Related language record of", "PSRECDEFN", "RELLANGRECNAME", "RECNAME");
                Uses("Query security record of", "PSRECDEFN", "QRYSECRECNAME", "RECNAME");
                Uses("Audit record of", "PSRECDEFN", "AUDITRECNAME", "RECNAME");
                return found;
            }

            /// <summary>The most PSPCMPROG rows <see cref="RecordProgramKeys"/> reads (one per PROGSEQ of each program).</summary>
            public const int MaxProgramRows = 5000;

            /// <summary>
            /// The record's PeopleCode programs (PSPCMPROG keyed 1 = record), one per program (not per PROGSEQ row);
            /// <paramref name="capped"/> when the read hit <see cref="MaxProgramRows"/> (the list may be short).
            /// </summary>
            public List<ProgramKeys> RecordProgramKeys(string name, out bool capped)
            {
                var programs = new List<ProgramKeys>();
                var seen = new HashSet<string>();
                var rows = Query("PSPCMPROG", new[] { "OBJECTID1", "OBJECTVALUE1" }, new[] { "1", name }, MaxProgramRows);
                capped = rows.Count >= MaxProgramRows;
                foreach (var row in rows)
                {
                    var pairs = new List<(PSCLASSID Id, string Value)>();
                    for (int i = 1; i <= 7; i++)
                    {
                        if (!int.TryParse(Text(row, $"OBJECTID{i}"), out int id) || id == 0) break;
                        pairs.Add(((PSCLASSID)id, Text(row, $"OBJECTVALUE{i}")));
                    }
                    if (pairs.Count < 2) continue;
                    if (seen.Add(string.Join("|", pairs.Select(p => $"{(int)p.Id}={p.Value}")))) programs.Add(new ProgramKeys(pairs));
                }
                return programs;
            }

            /// <summary>
            /// Rows whose key columns really hold the values asked for: the SQL proxy can return one empty row
            /// when nothing matches, and numeric columns keep it from looking blank (as DefinitionVersions.RowExists guards).
            /// </summary>
            private List<DataRow> Query(string table, string[] columns, string[] values, int max)
            {
                var rows = dm.QueryRecordRows(table, string.Empty, columns, values, max);
                return rows.Rows.Cast<DataRow>().Where(row => columns.Select((c, i) =>
                    string.Equals(Text(row, c), values[i].Trim(), StringComparison.OrdinalIgnoreCase)).All(m => m)).ToList();
            }

            private static string Text(DataRow row, string column) =>
                row.Table.Columns.Contains(column) ? row[column]?.ToString()?.Trim() ?? "" : "";
        }
    }
}
