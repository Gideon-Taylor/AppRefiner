using System.Data;

namespace AppRefiner.Database.Models
{
    /// <summary>
    /// An Application Engine program: PSAEAPPLDEFN, its state records (PSAEAPPLSTATE), temp
    /// tables (PSAEAPPLTEMPTBL), sections (PSAESECTDEFN), steps (PSAESTEPDEFN), actions
    /// (PSAESTMTDEFN) and the keys of its PeopleCode programs (PSPCMPROG). Action SQL text is
    /// read separately (PSSQLTEXTDEFN SQLTYPE 1, by the action's SQLID).
    /// <para>
    /// Tables are read with <c>SELECT *</c>: only the columns that give the structure are named;
    /// every other column is kept in a <c>Properties</c> map by its (lowercased) column name.
    /// </para>
    /// </summary>
    public sealed class AppEngineDefinition
    {
        private static readonly string[] SectionKeys = { "AE_APPLID", "AE_SECTION", "MARKET", "DBTYPE", "EFFDT" };

        public string AeId { get; init; } = string.Empty;
        public SortedDictionary<string, string> Properties { get; init; } = new(StringComparer.Ordinal);
        public List<SortedDictionary<string, string>> StateRecords { get; } = new();
        public List<SortedDictionary<string, string>> TempTables { get; } = new();
        /// <summary>Each (section, market, dbtype), sorted; steps from their latest effective date.</summary>
        public List<AeSection> Sections { get; } = new();
        /// <summary>PSPCMPROG keys (7 pairs) of each AE PeopleCode program.</summary>
        public List<List<Tuple<int, string>>> PeopleCodePrograms { get; } = new();

        /// <summary>
        /// Null if <paramref name="defn"/> has no row. Effective dates are read from an EFFDT column
        /// wherever one comes back (sections have none; steps and actions may), never named in SQL.
        /// </summary>
        public static AppEngineDefinition? Assemble(DataTable defn, DataTable state, DataTable tempTables,
            DataTable sections, DataTable sectionDetails, DataTable steps, DataTable actions, DataTable peopleCode)
        {
            if (defn.Rows.Count == 0) return null;
            var program = new AppEngineDefinition
            {
                AeId = DbValue.Text(defn.Rows[0], "AE_APPLID"),
                Properties = DbValue.Properties(defn.Rows[0], "AE_APPLID"),
            };
            foreach (DataRow row in state.Rows) program.StateRecords.Add(DbValue.Properties(row, "AE_APPLID"));
            foreach (DataRow row in tempTables.Rows) program.TempTables.Add(DbValue.Properties(row, "AE_APPLID"));
            static string Joined(SortedDictionary<string, string> p) => string.Join("\n", p.Select(kv => kv.Key + "=" + kv.Value));
            program.StateRecords.Sort((a, b) => string.CompareOrdinal(Joined(a), Joined(b)));
            program.TempTables.Sort((a, b) => string.CompareOrdinal(Joined(a), Joined(b)));

            static string SectionKey(DataRow row) =>
                $"{DbValue.Text(row, "AE_SECTION")}\u0001{DbValue.Text(row, "MARKET")}\u0001{DbValue.Text(row, "DBTYPE")}";

            // Each step row's section; when steps are effective-dated, only the latest date of each section is kept.
            var stepRows = steps.Rows.Cast<DataRow>().ToList();
            var latestStepDate = stepRows
                .GroupBy(SectionKey)
                .ToDictionary(g => g.Key, g => g.Select(r => DbValue.Date(r, "EFFDT")).Max(StringComparer.Ordinal) ?? string.Empty, StringComparer.Ordinal);

            // PSAESECTDEFN is one row per section name (no market, platform or date); the market /
            // platform variants are in the section detail table (PSAESECTDTLDEFN, when present) and on
            // the steps. A variant's properties are the section row's plus its latest detail row's.
            var sectionRows = sections.Rows.Cast<DataRow>()
                .GroupBy(r => DbValue.Text(r, "AE_SECTION"), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var detailRows = sectionDetails.Rows.Cast<DataRow>()
                .GroupBy(SectionKey)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(r => DbValue.Date(r, "EFFDT"), StringComparer.Ordinal).First(), StringComparer.Ordinal);
            // Every effective date each variant has, in the detail rows or on its steps (only the latest is read).
            var effectiveDates = sectionDetails.Rows.Cast<DataRow>().Concat(stepRows)
                .GroupBy(SectionKey)
                .ToDictionary(g => g.Key, g => g.Select(r => DbValue.Date(r, "EFFDT")).Where(d => d.Length > 0).Distinct(StringComparer.Ordinal)
                    .OrderBy(d => d, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            var variantKeys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var key in detailRows.Keys) variantKeys.Add(key);
            foreach (var key in latestStepDate.Keys) variantKeys.Add(key);
            foreach (var (name, row) in sectionRows)
            {
                // A section with neither details nor steps still gets one (generic) variant.
                if (!variantKeys.Any(k => k.StartsWith(name + "\u0001", StringComparison.Ordinal))) variantKeys.Add(SectionKey(row));
            }

            var sectionsByKey = new Dictionary<string, AeSection>(StringComparer.Ordinal);
            foreach (string key in variantKeys)
            {
                string[] parts = key.Split('\u0001');
                var properties = new SortedDictionary<string, string>(StringComparer.Ordinal);
                if (sectionRows.TryGetValue(parts[0], out var sectionRow))
                    foreach (var (column, value) in DbValue.Properties(sectionRow, SectionKeys)) properties[column] = value;
                string effDt = string.Empty;
                if (detailRows.TryGetValue(key, out var detailRow))
                {
                    foreach (var (column, value) in DbValue.Properties(detailRow, SectionKeys)) properties[column] = value;
                    effDt = DbValue.Date(detailRow, "EFFDT");
                }
                if (effDt.Length == 0 && latestStepDate.TryGetValue(key, out var stepDate)) effDt = stepDate;

                var section = new AeSection
                {
                    Name = parts[0],
                    Market = parts[1],
                    DbType = parts[2],
                    EffDt = effDt,
                    EffectiveDateCount = effectiveDates.TryGetValue(key, out var dates) ? dates.Count : 0,
                    EffectiveDates = dates ?? new List<string>(),
                    Properties = properties,
                };
                program.Sections.Add(section);
                sectionsByKey[key] = section;
            }

            var stepsByKey = new Dictionary<string, AeStep>(StringComparer.Ordinal);
            foreach (DataRow row in stepRows)
            {
                string key = SectionKey(row);
                if (!sectionsByKey.TryGetValue(key, out var section)) continue;
                string effDt = DbValue.Date(row, "EFFDT");
                if (latestStepDate.TryGetValue(key, out var latest) && effDt != latest) continue; // older effective date
                var step = new AeStep
                {
                    Name = DbValue.Text(row, "AE_STEP"),
                    SeqNum = DbValue.Int(row, "AE_SEQ_NUM"),
                    Properties = DbValue.Properties(row, SectionKeys.Append("AE_STEP").Append("AE_SEQ_NUM").ToArray()),
                };
                section.Steps.Add(step);
                stepsByKey[key + "\u0001" + step.Name] = step;
            }
            foreach (var section in program.Sections)
                section.Steps.Sort((a, b) => a.SeqNum != b.SeqNum ? a.SeqNum.CompareTo(b.SeqNum) : string.CompareOrdinal(a.Name, b.Name));

            foreach (DataRow row in actions.Rows)
            {
                string key = SectionKey(row);
                if (!stepsByKey.TryGetValue(key + "\u0001" + DbValue.Text(row, "AE_STEP"), out var step)) continue;
                string effDt = DbValue.Date(row, "EFFDT");
                if (effDt.Length > 0 && latestStepDate.TryGetValue(key, out var latest) && latest.Length > 0 && effDt != latest) continue;
                step.Actions.Add(new AeAction
                {
                    Type = DbValue.Text(row, "AE_STMT_TYPE"),
                    SqlId = DbValue.Text(row, "SQLID"),
                    Properties = DbValue.Properties(row, SectionKeys.Append("AE_STEP").Append("AE_STMT_TYPE").Append("SQLID").ToArray()),
                });
            }
            foreach (var step in stepsByKey.Values)
                step.Actions.Sort((a, b) => AeAction.ExecutionOrder(a.Type).CompareTo(AeAction.ExecutionOrder(b.Type)));

            foreach (DataRow row in peopleCode.Rows)
            {
                var fields = new List<Tuple<int, string>>(7);
                for (int i = 1; i <= 7; i++)
                {
                    string value = DbValue.Text(row, $"OBJECTVALUE{i}");
                    fields.Add(Tuple.Create(DbValue.Int(row, $"OBJECTID{i}"), value.Length == 0 ? " " : value));
                }
                program.PeopleCodePrograms.Add(fields);
            }
            return program;
        }
    }

    public sealed class AeSection
    {
        public string Name { get; init; } = string.Empty;
        public string Market { get; init; } = string.Empty;
        public string DbType { get; init; } = string.Empty;
        public string EffDt { get; init; } = string.Empty;
        /// <summary>How many effective dates the database has for this section, market and platform; only <see cref="EffDt"/> (the latest) is read.</summary>
        public int EffectiveDateCount { get; init; }
        /// <summary>Those effective dates (yyyy-MM-dd), oldest first: the ones in the variant's detail rows and on its steps.</summary>
        public List<string> EffectiveDates { get; init; } = new();
        public SortedDictionary<string, string> Properties { get; init; } = new(StringComparer.Ordinal);
        public List<AeStep> Steps { get; } = new();
    }

    public sealed class AeStep
    {
        public string Name { get; init; } = string.Empty;
        public int SeqNum { get; init; }
        public SortedDictionary<string, string> Properties { get; init; } = new(StringComparer.Ordinal);
        public List<AeAction> Actions { get; } = new();
    }

    public sealed class AeAction
    {
        /// <summary>PSAESTMTDEFN.AE_STMT_TYPE.</summary>
        public string Type { get; init; } = string.Empty;
        public string SqlId { get; init; } = string.Empty;
        public SortedDictionary<string, string> Properties { get; init; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Action type code to a name: H Do When, W Do While, D Do Select, P PeopleCode, S SQL,
        /// C Call Section, X XSLT, M Log Message, N Do Until. Unknown codes are kept as <c>type_X</c>.
        /// </summary>
        public static string TypeName(string type) => type switch
        {
            "H" => "do_when",
            "W" => "do_while",
            "D" => "do_select",
            "P" => "peoplecode",
            "S" => "sql",
            "C" => "call_section",
            "X" => "xslt",
            "M" => "log_message",
            "N" => "do_until",
            _ => $"type_{type}",
        };

        /// <summary>The order App Engine runs a step's actions in.</summary>
        public static int ExecutionOrder(string type) => type switch
        {
            "H" => 0,
            "W" => 1,
            "D" => 2,
            "P" => 3,
            "S" => 4,
            "C" => 5,
            "X" => 6,
            "M" => 7,
            "N" => 8,
            _ => 9,
        };
    }
}
