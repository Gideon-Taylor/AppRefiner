using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text.RegularExpressions;

namespace AppRefiner.CodeAssist
{
    /// <summary>Something a change can be applied into: a definition App Designer shows in a text editor.</summary>
    public interface IEditorTarget
    {
        /// <summary>What App Designer's Results list opens, e.g. "RECORD.X.FIELD.Y.METHOD.Z" or "SQL.NAME.SQLTYPE.0".</summary>
        string OpenTarget { get; }

        string Display { get; }

        /// <summary>The editor window with this caption shows this definition.</summary>
        bool MatchesCaption(string caption);

        /// <summary>An open definition with these keys is this one.</summary>
        bool Matches(IReadOnlyList<LiveProjectKey> keys);
    }

    /// <summary>
    /// SQL as the developer sees it with the "Format SQL" setting on: AppRefiner formats SQL editors when
    /// they open, so review shows SQL diffs formatted and apply compares SQL ignoring formatting.
    /// </summary>
    public static class SqlDisplay
    {
        public static bool Enabled => Properties.Settings.Default.betterSQL;

        public static bool AppliesTo(IEditorTarget? target) => Enabled && target is TextDefinition { IsSql: true };

        /// <summary>Formatted, or the text as it is if the formatter can't read it.</summary>
        public static string Format(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            try
            {
                return ScintillaManager.FormatSql(text);
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't format SQL for review: {ex.Message}");
                return text;
            }
        }
    }

    public enum TextKind
    {
        /// <summary>SQL object (SQLTYPE 0): <c>sql/NAME.sql</c>.</summary>
        SqlObject,
        /// <summary>A view's SQL (SQLTYPE 2, named for its record): <c>records/REC/view.sql</c>.</summary>
        ViewSql,
        /// <summary>An App Engine action's SQL (SQLTYPE 1): <c>app_engines/AE/SECTION.STEP.Action.sql</c>.</summary>
        AppEngineSql,
        /// <summary><c>html/NAME.html</c>.</summary>
        Html,
        /// <summary>Free-form style sheet: <c>style_sheets/NAME.css</c>.</summary>
        StyleSheet,
    }

    /// <summary>
    /// One text in its own App Designer editor: SQL (object, view text or App Engine statement), HTML,
    /// or a free-form style sheet. The open targets follow what Find In writes in the Results list,
    /// e.g. "SQL.PTIAMDJOB   MAIN    Step01  S.SQLTYPE.1.MARKET.GBL.DBTYPE. .EFFDT.1900-01-01".
    /// A SQL object or view opens by name and type alone ("SQL.NAME.SQLTYPE.0"), which gives the window
    /// the same caption ("NAME.0") as opening it in App Designer; an App Engine statement needs the full key.
    /// </summary>
    public sealed class TextDefinition : IEditorTarget
    {
        private TextDefinition(TextKind kind, string name)
        {
            Kind = kind;
            Name = name;
        }

        public TextKind Kind { get; }

        /// <summary>The SQL ID (a view's is its record name; an App Engine statement's is program, section, step, type, padded), or the content name.</summary>
        public string Name { get; }

        /// <summary>App Engine statement: its program and section, and the variant key (MARKET.x.DBTYPE.x.EFFDT.x).</summary>
        public string AeId { get; private init; } = string.Empty;
        public string Section { get; private init; } = string.Empty;
        private string VariantKey { get; init; } = string.Empty;
        private string AeDisplay { get; init; } = string.Empty;

        public bool IsSql => Kind is TextKind.SqlObject or TextKind.ViewSql or TextKind.AppEngineSql;

        public string SqlType => Kind switch
        {
            TextKind.AppEngineSql => "1",
            TextKind.ViewSql => "2",
            _ => "0",
        };

        public string OpenTarget => Kind switch
        {
            TextKind.SqlObject or TextKind.ViewSql => $"SQL.{Name}.SQLTYPE.{SqlType}",
            TextKind.AppEngineSql => $"SQL.{Name}.SQLTYPE.1.{VariantKey}",
            TextKind.Html => $"HTML.{Name}",
            _ => $"STYLESHEET.{Name}",
        };

        public string Display => Kind switch
        {
            TextKind.SqlObject => $"SQL {Name}",
            TextKind.ViewSql => $"view SQL of record {Name}",
            TextKind.AppEngineSql => $"App Engine SQL {AeDisplay}",
            TextKind.Html => $"HTML {Name}",
            _ => $"style sheet {Name}",
        };

        /// <summary>The project item type whose sync writes the file (SavedDefinition uses the same).</summary>
        public int ObjectType => Kind switch
        {
            TextKind.SqlObject => ProjectObjectType.Sql,
            TextKind.ViewSql => ProjectObjectType.Record,
            TextKind.AppEngineSql => ProjectObjectType.AppEngineSection,
            TextKind.Html => ProjectObjectType.Html,
            _ => ProjectObjectType.StyleSheet,
        };

        public bool MatchesCaption(string caption)
        {
            int open = caption.LastIndexOf('(');
            int close = caption.LastIndexOf(')');
            if (open < 0 || close < open) return false;
            string type = caption.Substring(open + 1, close - open - 1).Trim();
            string name = caption[..open];
            if (IsSql)
            {
                if (type != "SQL Definition") return false;
                var (sqlName, sqlType) = SavedDefinition.SplitSqlCaption(name);
                return sqlType == SqlType && SameName(sqlName, Name);
            }
            return SavedDefinition.FromCaption(caption, out _) is { } saved && saved.ObjectType == ObjectType && SameName(saved.Name, Name);
        }

        public bool Matches(IReadOnlyList<LiveProjectKey> keys)
        {
            var keyClass = Kind switch
            {
                TextKind.Html => PSCLASSID.HTML,
                TextKind.StyleSheet => PSCLASSID.STYLESHEET,
                _ => PSCLASSID.SQL,
            };
            return keys.Any(k => k.ClassId == (int)keyClass && SameName(k.Value ?? string.Empty, Name));
        }

        /// <summary>The project item sync exports the file from (for an App Engine statement, its section).</summary>
        public LiveProjectItem ToItem() => new()
        {
            ObjectType = ObjectType,
            Keys = Kind switch
            {
                TextKind.SqlObject => new List<LiveProjectKey> { new((int)PSCLASSID.SQL, Name), new((int)PSCLASSID.SQLTYPE, "0") },
                TextKind.ViewSql => new List<LiveProjectKey> { new((int)PSCLASSID.RECORD, Name) },
                TextKind.AppEngineSql => new List<LiveProjectKey> { new((int)PSCLASSID.AEAPPLICATIONID, AeId), new((int)PSCLASSID.AESECTION, Section) },
                TextKind.Html => new List<LiveProjectKey> { new((int)PSCLASSID.HTML, Name) },
                _ => new List<LiveProjectKey> { new((int)PSCLASSID.STYLESHEET, Name) },
            },
        };

        /// <summary>Why it can't be opened yet (it doesn't exist, or a SQL has no generic version), or null.</summary>
        public string? Missing(IDataManager dataManager)
        {
            switch (Kind)
            {
                case TextKind.SqlObject:
                case TextKind.ViewSql:
                {
                    var variants = dataManager.GetSqlDefinitionVariants(Name, SqlType);
                    if (variants.Any(IsGenericGbl)) return null;
                    if (variants.Count > 0)
                        return $"The {Display} has no generic GBL version (only platform or market variants), so AppRefiner can't open it. " +
                               "Copy the change in by hand, then mark it done.";
                    return Kind == TextKind.ViewSql
                        ? $"Record {Name} has no view SQL yet. Create the record as a view in App Designer (and save it), then check again."
                        : $"{Display} doesn't exist yet. Create it in App Designer (an empty one is enough) and save it, then check again.";
                }
                case TextKind.AppEngineSql:
                    return null; // found in the database by FromAppEnginePath
                default:
                    return DefinitionVersions.RowExists(dataManager, "PSCONTDEFN", new[] { "CONTNAME" }, new[] { Name })
                        ? null
                        : $"{Display} doesn't exist yet. Create it in App Designer (an empty one is enough) and save it, then check again.";
            }
        }

        private static bool IsGenericGbl(SqlDefinitionVariant v) =>
            v.IsGenericPlatform && v.Market.Trim().Equals("GBL", StringComparison.OrdinalIgnoreCase);

        /// <summary>Case-insensitive, any run of spaces equal (App Engine SQL IDs are space-padded).</summary>
        private static bool SameName(string a, string b) =>
            string.Equals(Regex.Replace(a.Trim(), @"\s+", " "), Regex.Replace(b.Trim(), @"\s+", " "), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A SQL object, view SQL, HTML or style sheet file in the session folder, from its path alone; null
        /// if it isn't one (App Engine SQL needs the database: <see cref="FromAppEnginePath"/>).
        /// <paramref name="manual"/> says why one can't be applied (a platform or market variant).
        /// </summary>
        public static TextDefinition? FromPath(string relativePath, out string? manual)
        {
            manual = null;
            var parts = relativePath.Replace('\\', '/').Split('/');
            string Variant(string what) =>
                $"This is a platform or market variant of the {what}, which can't be applied automatically. " +
                "Open it in App Designer, pick that variant and copy the change in by hand, then mark it done.";

            // records/REC/view[.MKT][.PLATFORM].sql
            if (parts.Length == 3 && parts[0].Equals("records", StringComparison.OrdinalIgnoreCase) &&
                parts[2].StartsWith("view", StringComparison.OrdinalIgnoreCase) && parts[2].EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                var view = new TextDefinition(TextKind.ViewSql, parts[1]);
                if (!parts[2].Equals("view.sql", StringComparison.OrdinalIgnoreCase)) manual = Variant(view.Display);
                return view;
            }
            if (parts.Length != 2) return null;
            string file = parts[1];
            string Stem(string extension) => file[..^extension.Length];

            switch (parts[0].ToLowerInvariant())
            {
                case "sql" when file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase):
                {
                    string stem = Stem(".sql");
                    int dot = stem.IndexOf('.');
                    var sql = new TextDefinition(TextKind.SqlObject, dot > 0 ? stem[..dot] : stem);
                    if (sql.Name.Length == 0) return null;
                    if (dot > 0) manual = Variant(sql.Display); // NAME.MKT / NAME.PLATFORM
                    return sql;
                }
                case "html" when file.EndsWith(".html", StringComparison.OrdinalIgnoreCase):
                    return Stem(".html") is { Length: > 0 } html ? new TextDefinition(TextKind.Html, html) : null;
                case "style_sheets" when file.EndsWith(".css", StringComparison.OrdinalIgnoreCase):
                    return Stem(".css") is { Length: > 0 } css ? new TextDefinition(TextKind.StyleSheet, css) : null;
                default:
                    return null;
            }
        }

        /// <summary>Whether the path is an App Engine action's SQL file (<c>app_engines/AE/....sql</c>).</summary>
        public static bool IsAppEngineSqlPath(string relativePath, out string aeId)
        {
            var parts = relativePath.Replace('\\', '/').Split('/');
            bool match = parts.Length == 3 && parts[0].Equals("app_engines", StringComparison.OrdinalIgnoreCase) &&
                         parts[2].EndsWith(".sql", StringComparison.OrdinalIgnoreCase);
            aeId = match ? parts[1] : string.Empty;
            return match;
        }

        /// <summary>
        /// The App Engine statement an <c>app_engines/AE/SECTION[...].STEP.Action[...].sql</c> file holds, found
        /// the way sync names it (program, section, step and action from the database, then each SQL variant);
        /// null with <paramref name="why"/> if the database has no such statement.
        /// </summary>
        public static TextDefinition? FromAppEnginePath(string relativePath, IDataManager dataManager, out string? why)
        {
            why = null;
            if (!IsAppEngineSqlPath(relativePath, out string aeId)) return null;
            string path = relativePath.Replace('\\', '/');
            var program = AppEngineLayout.Load(aeId, dataManager);
            if (program == null)
            {
                why = $"App Engine program {aeId} doesn't exist yet. Create it in App Designer, then check again.";
                return null;
            }
            string fileName = path.Split('/')[2];
            foreach (var section in program.Sections)
            {
                string stem = AppEngineLayout.SectionStem(section.Name, section.Market, section.DbType);
                foreach (var step in section.Steps)
                {
                    if (!fileName.StartsWith($"{stem}.{step.Name}.", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var action in step.Actions)
                    {
                        if (AppEngineLayout.SqlActionName(action.Type) is not string actionName || action.SqlId.Length == 0) continue;
                        if (!fileName.StartsWith($"{stem}.{step.Name}.{actionName}.", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var variant in dataManager.GetSqlDefinitionVariants(action.SqlId, "1"))
                        {
                            string variantPath = SyncPaths.Relative("app_engines", program.AeId, SqlSyncHandler.VariantFileName($"{stem}.{step.Name}.{actionName}", variant));
                            if (!string.Equals(variantPath, path, StringComparison.OrdinalIgnoreCase)) continue;
                            string dbType = variant.DbType.Trim();
                            return new TextDefinition(TextKind.AppEngineSql, action.SqlId)
                            {
                                AeId = program.AeId,
                                Section = section.Name,
                                VariantKey = $"MARKET.{variant.Market.Trim()}.DBTYPE.{(dbType.Length == 0 ? " " : dbType)}.EFFDT.{variant.EffDt.Trim()}",
                                AeDisplay = $"{program.AeId}.{section.Name}.{step.Name} ({actionName})",
                            };
                        }
                    }
                }
            }
            why = "App Designer has no App Engine step and action for this file yet (the agent added it). Add the step and action " +
                  "in App Designer and save, then check again, or copy the SQL in by hand and mark it done.";
            return null;
        }
    }
}
