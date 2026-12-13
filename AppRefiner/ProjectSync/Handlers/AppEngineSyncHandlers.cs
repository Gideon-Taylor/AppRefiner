using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>
    /// File layout of an Application Engine program, all under <c>app_engines/&lt;AE&gt;/</c>:
    /// <code>
    /// program.yaml                                  program properties, state records, temp tables, section list
    /// &lt;SECTION&gt;[.&lt;MKT&gt;][.&lt;PLATFORM&gt;].section.yaml    one section: its steps and actions
    /// &lt;SECTION&gt;[...].&lt;STEP&gt;.&lt;Action&gt;[.&lt;PLATFORM&gt;].sql  SQL of a SQL / Do Select / Do When / Do While / Do Until action
    /// &lt;SECTION&gt;[...].&lt;STEP&gt;.pcode                PeopleCode action (written by <see cref="PeopleCodeSyncHandler"/>)
    /// </code>
    /// The market suffix is left out for GBL and the platform suffix for "all platforms".
    /// </summary>
    public static class AppEngineLayout
    {
        public const string ProgramFileName = "program.yaml";

        public static string ProgramPath(string aeId) => SyncPaths.Relative("app_engines", aeId, ProgramFileName);

        /// <summary>
        /// Platform name of a DBTYPE, or null for "all platforms": blank in the AE tables, "default"
        /// in PSPCMPROG and project keys.
        /// </summary>
        public static string? Platform(string dbType)
        {
            string value = dbType.Trim();
            return value.Length == 0 || value.Equals("default", StringComparison.OrdinalIgnoreCase) ? null : SqlSyncHandler.PlatformName(value);
        }

        /// <summary><c>SECTION[.MKT][.PLATFORM]</c></summary>
        public static string SectionStem(string section, string market, string dbType)
        {
            string stem = section.Trim();
            market = market.Trim();
            if (market.Length > 0 && !market.Equals("GBL", StringComparison.OrdinalIgnoreCase)) stem += "." + market;
            if (Platform(dbType) is string platform) stem += "." + platform;
            return stem;
        }

        public static string SectionPath(string aeId, AeSection section) =>
            SyncPaths.Relative("app_engines", aeId, SectionStem(section.Name, section.Market, section.DbType) + ".section.yaml");

        public static string PeopleCodePath(string aeId, string section, string market, string dbType, string step) =>
            SyncPaths.Relative("app_engines", aeId, $"{SectionStem(section, market, dbType)}.{step.Trim()}.pcode");

        /// <summary><c>app_engines/AE/SECTION[...].STEP.Action[.MKT][.PLATFORM].sql</c>: one variant of an action's SQL.</summary>
        public static string SqlPath(string aeId, string sectionStem, string step, string actionName, SqlDefinitionVariant variant) =>
            SyncPaths.Relative("app_engines", aeId, SqlSyncHandler.VariantFileName($"{sectionStem}.{step}.{actionName}", variant));

        /// <summary>File name part for an action's SQL; null for actions without SQL.</summary>
        public static string? SqlActionName(string type) => type switch
        {
            "S" => "SQL",
            "D" => "DoSelect",
            "H" => "DoWhen",
            "N" => "DoWhile",
            "U" => "DoUntil",
            _ => null,
        };

        /// <summary>
        /// The program, briefly cached: syncing a project reads one program for each of its
        /// sections, so consecutive reads of the same program within a few seconds share one fetch.
        /// </summary>
        public static AppEngineDefinition? Load(string aeId, IDataManager dataManager)
        {
            lock (CacheLock)
            {
                if (cached != null && ReferenceEquals(cached.Value.DataManager, dataManager)
                    && cached.Value.AeId.Equals(aeId, StringComparison.OrdinalIgnoreCase)
                    && DateTime.UtcNow - cached.Value.At < TimeSpan.FromSeconds(30))
                    return cached.Value.Definition;
            }
            var definition = dataManager.GetAppEngineDefinition(aeId);
            lock (CacheLock) cached = (dataManager, aeId, DateTime.UtcNow, definition);
            return definition;
        }

        private static readonly object CacheLock = new();
        private static (IDataManager DataManager, string AeId, DateTime At, AppEngineDefinition? Definition)? cached;

        /// <summary>Drops the briefly cached program: something was just saved, so the next read is the database's.</summary>
        internal static void ForgetCached()
        {
            lock (CacheLock) cached = null;
        }

        public static string AeId(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.AEAPPLICATIONID);
            if (key.ClassId == 0 && item.Keys.Count > 0) key = item.Keys[0];
            return key.Value?.Trim() ?? string.Empty;
        }

        public static SyncSubject Subject(string aeId) => SyncSubject.Definition(DefinitionOwnerType.AppEngine, aeId);

        /// <summary>All of a program's files: program, every section with its SQL, every PeopleCode action.</summary>
        public static IReadOnlyList<SyncFile> ExportAll(string aeId, IDataManager dataManager)
        {
            var program = Load(aeId, dataManager);
            if (program == null) return Array.Empty<SyncFile>();
            var files = new List<SyncFile>(AppEngineProgramSyncHandler.ExportProgram(program, new List<string>()));
            foreach (var section in program.Sections)
                files.AddRange(AppEngineSectionSyncHandler.ExportSection(program, section, dataManager));
            foreach (var fields in program.PeopleCodePrograms)
                files.AddRange(PeopleCodeSyncHandler.ExportProgram(fields, dataManager));
            return files;
        }
    }

    /// <summary>App Engine programs (project type 33) as <c>app_engines/&lt;AE&gt;/program.yaml</c>; see <see cref="AppEngineLayout"/>.</summary>
    public sealed class AppEngineProgramSyncHandler : IProjectSyncHandler
    {
        public string Kind => "App Engine";

        public bool CanHandle(LiveProjectItem item) =>
            item.ObjectType == ProjectObjectType.AppEngineProgram && AppEngineLayout.AeId(item).Length > 0;

        public SyncSubject Subject(LiveProjectItem item) => AppEngineLayout.Subject(AppEngineLayout.AeId(item));

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            var program = AppEngineLayout.Load(AppEngineLayout.AeId(item), dataManager);
            return program == null ? Array.Empty<SyncFile>() : ExportProgram(program);
        }

        private readonly List<string> warnings = new();

        public IReadOnlyList<string> TakeWarnings()
        {
            var taken = warnings.ToList();
            warnings.Clear();
            return taken;
        }

        internal IReadOnlyList<SyncFile> ExportProgram(AppEngineDefinition program)
        {
            warnings.Clear();
            var files = ExportProgram(program, warnings);
            return files;
        }

        internal static IReadOnlyList<SyncFile> ExportProgram(AppEngineDefinition program, List<string> warnings)
        {
            var p = new RowView("PSAEAPPLDEFN", program.Properties);
            var state = program.StateRecords.Select(r => new RowView("PSAEAPPLSTATE", r)).ToList();
            var temp = program.TempTables.Select(r => new RowView("PSAEAPPLTEMPTBL", r)).ToList();

            var doc = new YamlMap()
                .Set("app_engine", program.AeId)
                .Set("description", p.Text("descr"))
                .Set("long_description", p.Text("descrlong"))
                .Set("type", AppEngineFormats.ProgramType(p.Text("aeprogtype")))
                .Set("library", p.FlagIfSet("ae_appllibrary"))
                .Set("disable_restart", p.FlagIfSet("ae_disable_restart"))
                .Set("as_of_date_override", p.FlagIfSet("ae_date_override"))
                .Set("as_of_date", p.Text("asof_dt") is string asOf && asOf != "1900-01-01" ? asOf : null)
                .Set("temp_table_instances", p.Int("temptblinstances"))
                .Set("message_set", p.Int("message_set_nbr") is > 0 and var set ? set : null)
                .Set("owner_id", p.Text("objectownerid"))
                .Set("state_records", state.Select(s => new YamlMap()
                    .Set("record", s.Text("ae_state_recname"))
                    .Set("default", s.FlagIfSet("ae_default_state"))).ToList())
                .Set("temp_tables", temp.Select(t => new YamlMap()
                    .Set("record", t.Text("recname") ?? t.Text("ae_temptbl_recname"))).ToList())
                .Set("sections", program.Sections.Select(s => new YamlMap()
                    .Set("name", s.Name)
                    .Set("market", s.Market)
                    .Set("platform", AppEngineLayout.Platform(s.DbType))
                    .Set("effective_date", s.EffDt)
                    .Set("file", AppEngineLayout.SectionPath(program.AeId, s))).ToList())
                .Set("peoplecode", program.PeopleCodePrograms.Select(PeopleCodeSyncHandler.PathFor).ToList());
            // License hash and record use flags: derived / not meaningful to edit.
            p.Skip("license_code", "recuse");

            warnings.AddRange(AppEngineFormats.Unused(new[] { p }.Concat(state).Concat(temp)));
            string yaml =
                "# Generated by AppRefiner project sync from the App Engine program definition.\n" +
                "# Each section is its own file. Codes not decoded yet are kept as stored.\n" +
                SyncYaml.Serializer.Serialize(doc);
            return new[] { new SyncFile(AppEngineLayout.ProgramPath(program.AeId), yaml) };
        }
    }

    /// <summary>
    /// App Engine sections (project type 34) as <c>&lt;SECTION&gt;[...].section.yaml</c> plus the SQL
    /// of their actions; see <see cref="AppEngineLayout"/>. PeopleCode actions are their own
    /// project items, written by <see cref="PeopleCodeSyncHandler"/>.
    /// </summary>
    public sealed class AppEngineSectionSyncHandler : IProjectSyncHandler
    {
        private readonly List<string> warnings = new();

        public string Kind => "App Engine Section";

        public bool CanHandle(LiveProjectItem item) =>
            item.ObjectType == ProjectObjectType.AppEngineSection && AppEngineLayout.AeId(item).Length > 0 && SectionKey(item).Name.Length > 0;

        public SyncSubject Subject(LiveProjectItem item) => AppEngineLayout.Subject(AppEngineLayout.AeId(item));

        public IReadOnlyList<string> TakeWarnings()
        {
            var taken = warnings.ToList();
            warnings.Clear();
            return taken;
        }

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager)
        {
            warnings.Clear();
            var program = AppEngineLayout.Load(AppEngineLayout.AeId(item), dataManager);
            if (program == null) return Array.Empty<SyncFile>();

            var (name, market, dbType) = SectionKey(item);
            var files = new List<SyncFile>();
            foreach (var section in program.Sections.Where(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                         && (market == null || s.Market.Equals(market, StringComparison.OrdinalIgnoreCase))
                         && (dbType == null || AppEngineLayout.Platform(s.DbType) == AppEngineLayout.Platform(dbType))))
                files.AddRange(ExportSection(program, section, dataManager, warnings));
            return files;
        }

        /// <summary>
        /// The section key. Project items carry it as one composite value (section in 8 chars,
        /// market in 3, DBTYPE in 9, then EFFDT, as for AE PeopleCode); a bare name matches every
        /// market and platform variant (null market / dbType).
        /// </summary>
        private static (string Name, string? Market, string? DbType) SectionKey(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.AESECTION);
            if (key.ClassId == 0 && item.Keys.Count > 1) key = item.Keys[1];
            string value = key.Value ?? string.Empty;
            if (value.TrimEnd().Length <= 8) return (value.Trim(), null, null);
            string name = value.Substring(0, 8).Trim();
            string market = value.Length > 8 ? value.Substring(8, Math.Min(3, value.Length - 8)).Trim() : string.Empty;
            string dbType = value.Length > 11 ? value.Substring(11, Math.Min(9, value.Length - 11)).Trim() : string.Empty;
            return (name, market.Length > 0 ? market : null, dbType);
        }

        internal static IReadOnlyList<SyncFile> ExportSection(AppEngineDefinition program, AeSection section, IDataManager dataManager,
            List<string>? warnings = null)
        {
            var files = new List<SyncFile>();
            var views = new List<RowView>();
            string stem = AppEngineLayout.SectionStem(section.Name, section.Market, section.DbType);
            var s = new RowView("PSAESECTDEFN", section.Properties);
            views.Add(s);

            var steps = new List<YamlMap>();
            foreach (var step in section.Steps)
            {
                var st = new RowView("PSAESTEPDEFN", step.Properties);
                views.Add(st);
                var actions = new List<YamlMap>();
                foreach (var action in step.Actions)
                {
                    var a = new RowView("PSAESTMTDEFN", action.Properties);
                    views.Add(a);
                    var map = new YamlMap()
                        .Set("type", AeAction.TypeName(action.Type))
                        .Set("description", a.Text("descr"));

                    if (action.Type == "P")
                    {
                        map.Set("file", AppEngineLayout.PeopleCodePath(program.AeId, section.Name, section.Market, section.DbType, step.Name));
                        map.Set("on_return", AppEngineFormats.OnReturn(st.Text("ae_pc_on_false")));
                    }
                    else if (AppEngineLayout.SqlActionName(action.Type) is string actionName && action.SqlId.Length > 0)
                    {
                        var sqlFiles = new List<string>();
                        foreach (var variant in dataManager.GetSqlDefinitionVariants(action.SqlId, "1"))
                        {
                            string path = AppEngineLayout.SqlPath(program.AeId, stem, step.Name, actionName, variant);
                            files.Add(new SyncFile(path, Shared.SQL.SqlTextFormatter.TryFormat(variant.Text)));
                            sqlFiles.Add(path);
                        }
                        map.Set(sqlFiles.Count == 1 ? "file" : "files", sqlFiles.Count == 1 ? sqlFiles[0] : sqlFiles);
                        if (action.Type == "D") map.Set("select_type", AppEngineFormats.DoSelectType(a.Text("ae_do_select_type")));
                        if (action.Type == "S") map.Set("on_no_rows", AppEngineFormats.OnNoRows(st.Text("ae_on_norows")));
                    }
                    else if (action.Type == "C")
                    {
                        // Stored on the step row (PSAESTEPDEFN) on the releases seen; the action row is the fallback.
                        string? calledProgram = st.Text("ae_do_appl_id") ?? a.Text("ae_do_appl_id");
                        map.Set("call_section", st.Text("ae_do_section") ?? a.Text("ae_do_section"))
                           .Set("call_program", calledProgram is string cp && !cp.Equals(program.AeId, StringComparison.OrdinalIgnoreCase) ? cp : null)
                           .Set("dynamic", st.FlagIfSet("ae_dynamic_do"));
                    }
                    else if (action.Type == "M")
                    {
                        map.Set("message_set", st.Int("message_set_nbr") ?? a.Int("message_set_nbr"))
                           .Set("message_number", st.Int("message_nbr") ?? a.Int("message_nbr"));
                    }
                    map.Set("reuse_statement", a.FlagIfSet("ae_reuse_stmt"));
                    if (action.Type != "D") a.Skip("ae_do_select_type"); // stored on every action, meaningful on Do Select only
                    actions.Add(map);
                }

                steps.Add(new YamlMap()
                    .Set("name", step.Name)
                    .Set("description", st.Text("descr"))
                    .Set("active", st.Text("ae_active_status") is string active ? active == "A" : null)
                    .Set("on_error", AppEngineFormats.OnError(st.Text("ae_abend_action")))
                    .Set("commit", AppEngineFormats.CommitAfter(st.Text("ae_commit_after")))
                    .Set("commit_frequency", st.Int("ae_commit_freq") is > 0 and var freq ? freq : null)
                    .Set("log_sql", st.FlagIfSet("ptae_logging_sql"))
                    .Set("actions", actions));
                // Read for the action they apply to (SQL / PeopleCode / Call Section / Log Message).
                st.Skip("ae_on_norows", "ae_pc_on_false", "ae_dynamic_do", "message_set_nbr", "message_nbr");
            }

            var doc = new YamlMap()
                .Set("app_engine", program.AeId)
                .Set("section", section.Name)
                .Set("market", section.Market)
                .Set("platform", AppEngineLayout.Platform(section.DbType))
                .Set("effective_date", section.EffDt)
                .Set("description", s.Text("descr"))
                .Set("active", s.Text("eff_status") is string status ? status == "A" : null)
                .Set("public", s.Flag("ae_public_sw"))
                .Set("section_type", AppEngineFormats.SectionType(s.Text("ae_section_type")))
                .Set("auto_commit", s.FlagIfSet("ae_auto_commit"))
                .Set("owner_id", s.Text("objectownerid"))
                .Set("steps", steps);

            warnings?.AddRange(AppEngineFormats.Unused(views));
            string yaml =
                "# Generated by AppRefiner project sync from the App Engine section. Steps are in run order and\n" +
                "# actions in the order App Engine runs them; SQL and PeopleCode live in the files listed.\n" +
                SyncYaml.Serializer.Serialize(doc);
            files.Insert(0, new SyncFile(AppEngineLayout.SectionPath(program.AeId, section), yaml));
            return files;
        }
    }

    /// <summary>App Engine code decoding. Unknown codes are written as stored.</summary>
    internal static class AppEngineFormats
    {
        /// <summary>AEPROGTYPE: 0 standard, 1 upgrade only, 2 import only, 3 daemon, 4 transform.</summary>
        public static string? ProgramType(string? code) => code switch
        {
            null => null,
            "0" => "standard",
            "1" => "upgrade_only",
            "2" => "import_only",
            "3" => "daemon",
            "4" => "transform",
            var other => other,
        };

        /// <summary>AE_SECTION_TYPE: P prepare only, C critical updates.</summary>
        public static string? SectionType(string? code) => code switch
        {
            null => null,
            "P" => "prepare_only",
            "C" => "critical_updates",
            var other => other,
        };

        /// <summary>AE_ABEND_ACTION (step On Error): A abort, I ignore, S suppress.</summary>
        public static string? OnError(string? code) => code switch
        {
            null => null,
            "A" => "abort",
            "I" => "ignore",
            "S" => "suppress",
            var other => other,
        };

        /// <summary>AE_COMMIT_AFTER: D default, L later, A after step.</summary>
        public static string? CommitAfter(string? code) => code switch
        {
            null => null,
            "D" => "default",
            "L" => "later",
            "A" => "after_step",
            var other => other,
        };

        /// <summary>AE_ON_NOROWS (SQL action No Rows): A abort, C continue, S skip step.</summary>
        public static string? OnNoRows(string? code) => code switch
        {
            null => null,
            "A" => "abort",
            "C" => "continue",
            "S" => "skip_step",
            var other => other,
        };

        /// <summary>AE_PC_ON_FALSE (PeopleCode On Return): A abort, B break, S skip step.</summary>
        public static string? OnReturn(string? code) => code switch
        {
            null => null,
            "A" => "abort",
            "B" => "break",
            "S" => "skip_step",
            var other => other,
        };

        /// <summary>AE_DO_SELECT_TYPE: F select/fetch, R reselect, S restartable.</summary>
        public static string? DoSelectType(string? code) => code switch
        {
            null => null,
            "F" => "select_fetch",
            "R" => "reselect",
            "S" => "restartable",
            var other => other,
        };

        public static IEnumerable<string> Unused(IEnumerable<RowView> views) =>
            views.GroupBy(v => v.Table, StringComparer.OrdinalIgnoreCase)
                .Select(g => (g.Key, Columns: g.SelectMany(v => v.UnreadValues()).Select(kv => kv.Key)
                    .Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList()))
                .Where(x => x.Columns.Count > 0)
                .Select(x => $"{x.Key}: {string.Join(", ", x.Columns)} not in the file");
    }
}
