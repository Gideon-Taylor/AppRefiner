using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// SQL objects (SQLTYPE 0) from <c>sql/&lt;NAME&gt;[.&lt;MKT&gt;][.&lt;PLATFORM&gt;].sql</c> through SqlRepositoryDefn. Every
    /// <c>sql/*.sql</c> file is this type's: the base file (GBL, generic platform) creates, updates or deletes the object,
    /// a variant file adds, updates or removes its statement row (<c>StmtT</c>: Market, DbType, EffDt, SqlText). The text is
    /// saved as the agent wrote it (trimmed). Probe results (EP92U058, 8.63): StmtT.DbType is the character code of
    /// PSSQLTEXTDEFN.DBTYPE (32 = generic " ", 50 = ORACLE "2"), PSSQLTEXTDEFN holds the text in one CLOB row (SEQNUM 0), the
    /// save doesn't commit by itself, and stored PeopleCode that uses <c>SQL.NAME</c> has a PSPCMNAME row with RECNAME "SQL"
    /// and REFNAME NAME.
    /// </summary>
    public sealed class SqlObjectChanges : IManagedDefinition
    {
        public const string SqlObjectType = "0";

        public const string DefaultMarket = "GBL";

        /// <summary>StmtT.DbType of the statement used on every platform (PSSQLTEXTDEFN.DBTYPE " ").</summary>
        public const int GenericDbType = 32;

        /// <summary>PSSQLDEFN.SQLID length.</summary>
        public const int MaxName = 30;

        private static readonly Regex NamePattern = new("^[A-Z0-9_]+$");
        private static readonly Regex MarketPattern = new("^[A-Z0-9]{1,3}$");

        public string Kind => "SQL object";

        public bool Owns(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            return parts.Length == 2 && parts[0].Equals("sql", StringComparison.OrdinalIgnoreCase)
                   && parts[1].EndsWith(".sql", StringComparison.OrdinalIgnoreCase) && parts[1].Length > 4;
        }

        public LiveProjectItem? ItemFor(string path) => Owns(path) && NameOf(path) is { Length: > 0 } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Sql,
            ObjectTypeName = "SQL",
            Keys = new List<LiveProjectKey> { new((int)Database.PSCLASSID.SQL, name), new((int)Database.PSCLASSID.SQLTYPE, SqlObjectType) },
        } : null;

        /// <summary>As App Designer's Results list opens a SQL object (and the SQL editor target did).</summary>
        public string? OpenTarget(string name) => $"SQL.{name}.SQLTYPE.{SqlObjectType}";

        public static string PathFor(string name) => SyncPaths.Relative("sql", name + ".sql");

        /// <summary>The SQL ID part of sql/NAME[...].sql, upper case.</summary>
        private static string NameOf(string path)
        {
            string file = path.Replace('\\', '/').Split('/')[^1];
            string stem = file[..^4];
            int dot = stem.IndexOf('.');
            return (dot >= 0 ? stem[..dot] : stem).Trim().ToUpperInvariant();
        }

        /// <summary>One statement row a file stands for: market, platform name (null = generic) and the manager's DbType.</summary>
        public sealed record Variant(string Name, string Market, string? Platform, int DbType)
        {
            public bool IsBase => Market == DefaultMarket && Platform == null;

            /// <summary>PSSQLTEXTDEFN.DBTYPE ("" for generic).</summary>
            public string DbTypeColumn => Platform == null ? "" : ((char)DbType).ToString();

            /// <summary>"ORACLE", "CAN", "CAN ORACLE".</summary>
            public string Label => string.Join(" ", new[] { Market == DefaultMarket ? null : Market, Platform }.Where(p => p != null));

            /// <summary>"GBL generic", "CAN ORACLE".</summary>
            public string Describe => $"{Market} {Platform ?? "generic"}";

            public string FilePath => SyncPaths.Relative("sql",
                Name + (Market == DefaultMarket ? "" : "." + Market) + (Platform == null ? "" : "." + Platform) + ".sql");
        }

        /// <summary>Platform names as sync writes them (<see cref="SqlSyncHandler.PlatformName"/>), to the manager's DbType.</summary>
        private static readonly Dictionary<string, int> Platforms = Enumerable.Range(0, 9)
            .ToDictionary(n => SqlSyncHandler.PlatformName(n.ToString()), n => '0' + n, StringComparer.OrdinalIgnoreCase);

        /// <summary>Reads sql/NAME[.MKT][.PLATFORM].sql; null with <paramref name="why"/> if the name doesn't follow the sync's naming.</summary>
        public static Variant? Parse(string path, out string? why)
        {
            why = null;
            string file = path.Replace('\\', '/').Split('/')[^1];
            var parts = file[..^4].Split('.').Select(p => p.Trim().ToUpperInvariant()).ToArray();
            string name = parts[0];
            if (name.Length == 0 || !NamePattern.IsMatch(name))
            {
                why = $"SQL object name {name} may only use A-Z, 0-9 and _ (the file name is sql/NAME[.MARKET][.PLATFORM].sql).";
                return null;
            }
            if (name.Length > MaxName)
            {
                why = $"SQL object name {name} is {name.Length} characters; SQL object names can have at most {MaxName}.";
                return null;
            }
            if (parts.Length > 3)
            {
                why = $"{file}: a SQL object file is NAME.sql, NAME.MARKET.sql, NAME.PLATFORM.sql or NAME.MARKET.PLATFORM.sql.";
                return null;
            }
            string market = DefaultMarket;
            string? platform = null;
            if (parts.Length == 3)
            {
                market = parts[1];
                platform = parts[2];
            }
            else if (parts.Length == 2)
            {
                if (Platforms.ContainsKey(parts[1])) platform = parts[1];
                else market = parts[1];
            }
            if (platform != null && !Platforms.ContainsKey(platform))
            {
                why = $"{file}: {platform} isn't a platform. Use one of {string.Join(", ", Platforms.Keys)}.";
                return null;
            }
            if (!MarketPattern.IsMatch(market))
            {
                why = $"{file}: market {market} must be 1 to 3 letters or digits.";
                return null;
            }
            if (parts.Length > 1 && market == DefaultMarket && (parts.Length == 3 || platform == null))
            {
                why = $"{file}: GBL is the default market and isn't written. Name the file sql/{name}{(platform == null ? "" : "." + platform)}.sql.";
                return null;
            }
            return new Variant(name, market, platform, platform == null ? GenericDbType : Platforms[platform]);
        }

        public ManagedPlan Plan(ManagedContext context)
        {
            var variant = Parse(context.Path, out string? why);
            string name = variant?.Name ?? NameOf(context.Path);
            if (variant == null) return ManagedPlan.Refused(this, name, context.Action, why!);
            var plan = new ManagedPlan(this, name, context.Action);
            var dm = context.DataManager;
            bool exists = ManagedSql.Exists(dm, "PSSQLDEFN", new[] { "SQLID", "SQLTYPE" }, name, SqlObjectType);
            // Filtered here, not bound: a generic row's DBTYPE is one space.
            var rows = exists
                ? ManagedSql.Rows(dm, "PSSQLTEXTDEFN", new[] { "SQLID", "SQLTYPE" }, new[] { name, SqlObjectType }, 1000)
                    .Select(r => (Market: ManagedSql.Text(r, "MARKET").ToUpperInvariant(), DbType: ManagedSql.Text(r, "DBTYPE"))).Distinct().ToList()
                : new List<(string Market, string DbType)>();
            bool rowExists = rows.Contains((variant.Market, variant.DbTypeColumn));
            string what = variant.IsBase ? $"SQL object {name}" : $"{variant.Label} variant of {name}";

            if (context.Action == ManagedAction.Delete)
            {
                if (variant.IsBase)
                {
                    if (!exists) return plan;
                    CheckNoVariantFilesLeft(plan, context, variant);
                    CheckUnreferenced(plan, context, name);
                    if (plan.Problems.Count > 0) return plan;
                    plan.Operations.Add($"Delete SQL object {name} (all its variants)");
                    plan.Warnings.Add($"App Engine SQL and other SQL text that use %SQL({name}) aren't checked: search for it before applying.");
                    if (plan.Waiting.Count > 0) return plan;
                    plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there.";
                    plan.Program = DeleteProgram(name);
                    return plan;
                }
                if (!rowExists) return plan;
                if (rows.Count == 1)
                {
                    plan.Problems.Add(rows.Contains((DefaultMarket, ""))
                        ? $"The {variant.Label} variant is SQL object {name}'s only statement. Delete {PathFor(name)} to delete the object, or keep the file."
                        : $"The {variant.Label} variant is SQL object {name}'s only statement, and a SQL object can't be left without one. " +
                          "Keep the file, or ask the developer to delete the object in App Designer.");
                    return plan;
                }
                plan.Operations.Add($"Remove {variant.Label} variant");
                plan.Program = RemoveVariantProgram(variant);
                return plan;
            }

            string text = ManagedSql.Normalize(context.Proposed);
            if (text.Length == 0)
            {
                plan.Problems.Add($"{variant.FilePath} is empty. Write the SQL, or delete the file to {(variant.IsBase ? "delete the SQL object" : "remove the variant")}.");
                return plan;
            }

            if (context.Action == ManagedAction.Update)
            {
                if (SameSql(text, context.Baseline ?? "")) return plan; // the synced text is formatted: layout alone isn't a change
                if (!rowExists)
                {
                    plan.Problems.Add($"The {what} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
                plan.Operations.Add(variant.IsBase ? $"Update SQL object {name}" : $"Update {variant.Label} variant");
                plan.Program = SaveProgram(variant, text, isNew: false);
                return plan;
            }

            // Create.
            if (rowExists)
            {
                plan.Problems.Add(variant.IsBase
                    ? $"SQL object {name} already exists. Get it (get_definition sql:{name}) and edit that instead."
                    : $"SQL object {name} already has a {variant.Label} variant. Re-sync it and edit {variant.FilePath} instead.");
                return plan;
            }
            if (!exists && !variant.IsBase)
            {
                string basePath = PathFor(name);
                if (context.IsChanged(basePath) && context.ReadFile(basePath) != null)
                    plan.Waiting.Add(new ManagedDependency("SQL object", name, $"SQL object {name} doesn't exist yet: apply {basePath} first.", basePath));
                else
                    plan.Problems.Add($"SQL object {name} doesn't exist. Create it ({basePath}) in the same changes, or fix the name.");
                return plan;
            }
            plan.AddsToProject = !exists;
            plan.Operations.Add(!exists ? $"Create SQL object {name}" : variant.IsBase ? $"Add the GBL generic statement to SQL object {name}" : $"Add {variant.Label} variant");
            plan.Program = exists ? SaveProgram(variant, text, isNew: true) : CreateProgram(variant, text);
            return plan;
        }

        /// <summary>Deleting the base file deletes every variant: none of their files may be left behind.</summary>
        private static void CheckNoVariantFilesLeft(ManagedPlan plan, ManagedContext context, Variant baseFile)
        {
            var left = new List<string>();
            foreach (string file in context.ListFiles("sql"))
            {
                if (!file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)) continue;
                var other = Parse(file, out _);
                if (other == null || other.Name != baseFile.Name || other.IsBase) continue;
                if (context.ReadFile(file) != null) left.Add(file);
            }
            if (left.Count > 0)
                plan.Problems.Add($"Deleting {PathFor(baseFile.Name)} deletes SQL object {baseFile.Name} with all its variants, but {string.Join(", ", left)} " +
                                  $"{(left.Count == 1 ? "is" : "are")} still there. Delete {(left.Count == 1 ? "it" : "them")} too, or keep the base file.");
        }

        /// <summary>
        /// Stored PeopleCode that uses SQL.NAME (PSPCMNAME RECNAME "SQL"): each program must be in the agent's changes with a version
        /// that no longer names it (then this waits for it); any other refuses.
        /// </summary>
        private static void CheckUnreferenced(ManagedPlan plan, ManagedContext context, string name)
        {
            var rows = ManagedSql.Rows(context.DataManager, "PSPCMNAME", new[] { "RECNAME", "REFNAME" }, new[] { "SQL", name }, 500);
            var use = new Regex($@"\bSQL\s*\.\s*{Regex.Escape(name)}\b", RegexOptions.IgnoreCase);
            var blocking = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var fields = new List<Tuple<int, string>>();
                for (int i = 1; i <= 7; i++)
                {
                    if (!int.TryParse(ManagedSql.Text(row, $"OBJECTID{i}"), out int id) || id == 0) break;
                    fields.Add(Tuple.Create(id, ManagedSql.Text(row, $"OBJECTVALUE{i}")));
                }
                if (fields.Count == 0) continue;
                string display = string.Join(".", fields.Select(f => f.Item2));
                if (!seen.Add(display)) continue;
                string? path;
                try { path = PeopleCodeSyncHandler.PathFor(fields); }
                catch (Exception) { path = null; }
                if (path != null && context.IsChanged(path) && (context.ReadFile(path) is not { } yours || !use.IsMatch(yours)))
                {
                    if (!plan.Waiting.Any(w => w.SatisfiedBy == path))
                        plan.Waiting.Add(new ManagedDependency("PeopleCode", display, $"{display} still uses SQL.{name}: apply {path} first.", path));
                }
                else blocking.Add(display);
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"PeopleCode {string.Join(", ", blocking.Take(10))}{(blocking.Count > 10 ? ", ..." : "")} uses SQL.{name} (PSPCMNAME). " +
                                  "Change that code in the same changes so it no longer uses it, or keep the SQL object.");
        }

        /// <summary>
        /// The same SQL once both are laid out the way sync writes it (<see cref="Shared.SQL.SqlTextFormatter.TryFormat"/>), line
        /// endings and trailing spaces aside.
        /// </summary>
        public static bool SameSql(string a, string b) =>
            Canonical(a) == Canonical(b) || Canonical(Shared.SQL.SqlTextFormatter.TryFormat(Canonical(a))) == Canonical(Shared.SQL.SqlTextFormatter.TryFormat(Canonical(b)));

        private static string Canonical(string text) =>
            string.Join("\n", text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd())).Trim();

        private static string S(string value) => MetadataTemplates.Str(value);

        /// <summary>The text exactly (tabs kept), as a PeopleCode expression.</summary>
        private static string T(string value) => MetadataTemplates.StrExact(value);

        /// <summary>Read-back helpers: PSSQLTEXTDEFN rows of one variant, and its text (latest EFFDT, chunks in SEQNUM order) compared ignoring whitespace.</summary>
        private const string ReadBackFunctions =
            "Function ArSqlRows(&id As string, &mkt As string, &db As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   If None(&db) Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSSQLTEXTDEFN WHERE SQLID = :1 AND SQLTYPE = '0' AND MARKET = :2 AND DBTYPE = ' '\", &id, &mkt, &n);\n" +
            "   Else\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSSQLTEXTDEFN WHERE SQLID = :1 AND SQLTYPE = '0' AND MARKET = :2 AND DBTYPE = :3\", &id, &mkt, &db, &n);\n" +
            "   End-If;\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArSqlSquash(&s As string) Returns string\n" +
            "   Return Substitute(Substitute(Substitute(Substitute(&s, \" \", \"\"), Char(9), \"\"), Char(10), \"\"), Char(13), \"\");\n" +
            "End-Function;\n\n" +
            "Function ArSqlStored(&id As string, &mkt As string, &db As string) Returns string\n" +
            "   Local SQL &q;\n" +
            "   Local string &chunk, &all;\n" +
            "   Local string &dbv = &db;\n" +
            "   If None(&dbv) Then\n" +
            "      &dbv = \" \";\n" +
            "   End-If;\n" +
            "   &q = CreateSQL(\"SELECT SQLTEXT FROM PSSQLTEXTDEFN A WHERE A.SQLID = :1 AND A.SQLTYPE = '0' AND A.MARKET = :2 AND A.DBTYPE = :3 \" | " +
            "\"AND A.EFFDT = (SELECT MAX(B.EFFDT) FROM PSSQLTEXTDEFN B WHERE B.SQLID = A.SQLID AND B.SQLTYPE = A.SQLTYPE AND B.MARKET = A.MARKET AND B.DBTYPE = A.DBTYPE) \" | " +
            "\"ORDER BY A.SEQNUM\", &id, &mkt, &dbv);\n" +
            "   While &q.Fetch(&chunk)\n" +
            "      &all = &all | &chunk;\n" +
            "   End-While;\n" +
            "   &q.Close();\n" +
            "   Return &all;\n" +
            "End-Function;\n\n";

        /// <summary>The StmtT row (1-based) for a market and DbType, the one with the latest effective date; 0 if none.</summary>
        private const string FindRowFunction =
            "Function ArFindStmt(&d As %metadata:SqlRepositoryDefn:SqlRepositoryDefn, &mkt As string, &db As integer) Returns integer\n" +
            "   Local integer &i, &best;\n" +
            "   Local object &row;\n" +
            "   Local date &dt, &bestDt;\n" +
            "   For &i = 1 To &d.Count_StmtT\n" +
            "      &row = &d.Get_StmtT(&i);\n" +
            "      If Upper(SecGet(&row, \"Market\")) = &mkt And SecGet(&row, \"DbType\") = String(&db) Then\n" +
            "         &dt = &row.GetFieldValue(&row.GetFieldIndex(\"EffDt\"));\n" +
            "         If &best = 0 Or &dt > &bestDt Then\n" +
            "            &best = &i;\n" +
            "            &bestDt = &dt;\n" +
            "         End-If;\n" +
            "      End-If;\n" +
            "   End-For;\n" +
            "   Return &best;\n" +
            "End-Function;\n\n";

        /// <summary>The variant's row is there and its stored text is the saved text (whitespace aside: the editor's layout may differ).</summary>
        private static void ReadBack(StringBuilder f, Variant v)
        {
            f.Append($"      If ArSqlRows({S(v.Name)}, {S(v.Market)}, {S(v.DbTypeColumn)}) = 0 Then\n" +
                     $"         Return \"ERR: PSSQLTEXTDEFN has no {v.Describe} row for {v.Name} after the save\";\n      End-If;\n");
            f.Append($"      If ArSqlSquash(ArSqlStored({S(v.Name)}, {S(v.Market)}, {S(v.DbTypeColumn)})) <> ArSqlSquash(&text) Then\n" +
                     $"         Return \"ERR: the stored text of {v.Name} ({v.Describe}) isn't what was saved\";\n      End-If;\n");
        }

        private static string Build(string functions, string label, string call)
        {
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step(label, call);
            return MetadataTemplates.BuildProgram(new[] { "SqlRepositoryDefn" }, new[] { MetadataTemplates.SecurityHelpers }, functions + script.Build());
        }

        private static void AppendRow(StringBuilder f, Variant v, string after)
        {
            f.Append($"      &st = &d.Append_StmtT({after});\n");
            f.Append($"      SecSet(&st, \"Market\", {S(v.Market)});\n");
            f.Append($"      SecSet(&st, \"DbType\", {v.DbType});\n");
            f.Append("      SecSet(&st, \"EffDt\", Date3(1900, 1, 1));\n");
            f.Append("      SecSet(&st, \"SqlText\", &text);\n");
        }

        private static void Header(StringBuilder f, string function, string text, string locals)
        {
            f.Append($"Function {function}() Returns string\n");
            f.Append("   Local %metadata:SqlRepositoryDefn:SqlRepositoryDefn_Manager &m = create %metadata:SqlRepositoryDefn:SqlRepositoryDefn_Manager();\n");
            f.Append("   Local %metadata:SqlRepositoryDefn:SqlRepositoryDefn &d;\n").Append(locals);
            if (text.Length > 0) f.Append($"   Local string &text = {T(text)};\n");
            f.Append("   try\n      &secErr = \"\";\n");
        }

        private static void Footer(StringBuilder f) =>
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");

        private static string Key(string name) => $"create %metadata:Key(Key:Class_Sql, {S(name)}, Key:Class_SqlType, \"{SqlObjectType}\")";

        /// <summary>A new SQL object with its base statement (GBL, generic).</summary>
        private static string CreateProgram(Variant v, string text)
        {
            var f = new StringBuilder(ReadBackFunctions);
            Header(f, "ArCreateSql", text, "   Local object &st;\n");
            f.Append($"      If SecCount1(\"PSSQLDEFN\", \"SQLID = :1 AND SQLTYPE = '0'\", {S(v.Name)}) > 0 Then\n         Return \"ERR: SQL object {v.Name} already exists\";\n      End-If;\n");
            f.Append("      &d = &m.CreateDefn();\n");
            f.Append($"      SecSet(&d, \"SqlId\", {S(v.Name)});\n");
            f.Append($"      SecSet(&d, \"SqlType\", \"{SqlObjectType}\");\n");
            AppendRow(f, v, "0");
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append($"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (SQL object {v.Name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSSQLDEFN\", \"SQLID = :1 AND SQLTYPE = '0'\", {S(v.Name)}) = 0 Then\n         Return \"ERR: SQL object {v.Name} isn't in PSSQLDEFN after the save\";\n      End-If;\n");
            ReadBack(f, v);
            f.Append($"      Return \"OK: created SQL object {v.Name}\";\n");
            Footer(f);
            return Build(f.ToString(), $"create SQL object {v.Name}", "ArCreateSql()");
        }

        /// <summary>
        /// A statement row of an existing object: <paramref name="isNew"/> appends it (a new variant), otherwise sets the text of the
        /// stored row (its latest effective date).
        /// </summary>
        private static string SaveProgram(Variant v, string text, bool isNew)
        {
            var f = new StringBuilder(ReadBackFunctions).Append(FindRowFunction);
            Header(f, "ArSaveSql", text, "   Local object &st;\n   Local integer &i;\n");
            f.Append($"      &d = &m.GetDefnToUpdate({Key(v.Name)});\n");
            f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (SQL object {v.Name}) returned nothing\";\n      End-If;\n");
            f.Append($"      &i = ArFindStmt(&d, {S(v.Market)}, {v.DbType});\n");
            if (isNew)
            {
                f.Append($"      If &i > 0 Then\n         Return \"ERR: SQL object {v.Name} already has a {v.Describe} statement (re-sync it)\";\n      End-If;\n");
                AppendRow(f, v, "&d.Count_StmtT");
            }
            else
            {
                f.Append($"      If &i = 0 Then\n         Return \"ERR: SQL object {v.Name} has no {v.Describe} statement (re-sync it)\";\n      End-If;\n");
                f.Append("      &st = &d.Get_StmtT(&i);\n");
                f.Append("      SecSet(&st, \"SqlText\", &text);\n");
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append($"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (SQL object {v.Name}) returned False\";\n      End-If;\n");
            ReadBack(f, v);
            f.Append($"      Return \"OK: saved SQL object {v.Name} ({v.Describe})\";\n");
            Footer(f);
            string label = isNew ? $"add the {v.Describe} statement to SQL object {v.Name}" : $"update SQL object {v.Name} ({v.Describe})";
            return Build(f.ToString(), label, "ArSaveSql()");
        }

        /// <summary>Removes every StmtT row of one variant (all effective dates).</summary>
        private static string RemoveVariantProgram(Variant v)
        {
            var f = new StringBuilder(ReadBackFunctions);
            Header(f, "ArRemoveSqlVariant", "", "   Local object &row;\n   Local integer &i;\n   Local integer &found = 0;\n");
            f.Append($"      &d = &m.GetDefnToUpdate({Key(v.Name)});\n");
            f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (SQL object {v.Name}) returned nothing\";\n      End-If;\n");
            f.Append("      For &i = &d.Count_StmtT To 1 Step - 1\n");
            f.Append("         &row = &d.Get_StmtT(&i);\n");
            f.Append($"         If Upper(SecGet(&row, \"Market\")) = {S(v.Market)} And SecGet(&row, \"DbType\") = \"{v.DbType}\" Then\n");
            f.Append("            &d.Delete_StmtT(&i);\n            &found = &found + 1;\n         End-If;\n");
            f.Append("      End-For;\n");
            f.Append($"      If &found = 0 Then\n         Return \"ERR: SQL object {v.Name} has no {v.Describe} statement (re-sync it)\";\n      End-If;\n");
            f.Append("      If &d.Count_StmtT = 0 Then\n         Return \"ERR: that was the object's only statement; nothing was changed\";\n      End-If;\n");
            f.Append($"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (SQL object {v.Name}) returned False\";\n      End-If;\n");
            f.Append($"      If ArSqlRows({S(v.Name)}, {S(v.Market)}, {S(v.DbTypeColumn)}) > 0 Then\n         Return \"ERR: PSSQLTEXTDEFN still has the {v.Describe} statement\";\n      End-If;\n");
            f.Append($"      Return \"OK: removed the {v.Describe} statement of {v.Name}\";\n");
            Footer(f);
            return Build(f.ToString(), $"remove the {v.Describe} statement of SQL object {v.Name}", "ArRemoveSqlVariant()");
        }

        /// <summary>Checks first (no stored PeopleCode uses it), then deletes the object and every statement.</summary>
        private static string DeleteProgram(string name)
        {
            var f = new StringBuilder();
            f.Append("Function ArDeleteSql() Returns string\n");
            f.Append("   Local %metadata:SqlRepositoryDefn:SqlRepositoryDefn_Manager &m = create %metadata:SqlRepositoryDefn:SqlRepositoryDefn_Manager();\n");
            f.Append("   Local integer &refs;\n");
            f.Append("   try\n");
            f.Append($"      &refs = SecCount2(\"PSPCMNAME\", \"RECNAME = :1 AND REFNAME = :2\", \"SQL\", {S(name)});\n");
            f.Append($"      If &refs > 0 Then\n         Return \"ERR: stored PeopleCode still uses SQL.{name} (\" | &refs | \" PSPCMNAME rows); nothing was deleted\";\n      End-If;\n");
            f.Append($"      If Not &m.DeleteDefn({Key(name)}) Then\n         Return \"ERR: DeleteDefn (SQL object {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSSQLDEFN\", \"SQLID = :1 AND SQLTYPE = '0'\", {S(name)}) > 0 Then\n         Return \"ERR: SQL object {name} is still in PSSQLDEFN\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSSQLTEXTDEFN\", \"SQLID = :1 AND SQLTYPE = '0'\", {S(name)}) > 0 Then\n         Return \"ERR: PSSQLTEXTDEFN still has statements of {name}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted SQL object {name}\";\n");
            Footer(f);
            return Build(f.ToString(), $"delete SQL object {name}", "ArDeleteSql()");
        }
    }
}
