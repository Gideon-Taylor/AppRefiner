using AppRefiner.Database;
using System.Data;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// A definition's VERSION in the database (App Designer raises it on every save), taken when a change
    /// is applied. App Designer also reaches an editor save point without saving (loading a program into
    /// the editor sets one), so "the database still has the baseline" means "the developer undid the change
    /// and saved" only if the version moved since the apply.
    /// </summary>
    public sealed class DefinitionStamp
    {
        public string Table { get; set; } = string.Empty;
        public List<string> Columns { get; set; } = new();
        public List<string> Key { get; set; } = new();

        /// <summary>The highest VERSION of the matching rows ("" if none).</summary>
        public string Version { get; set; } = string.Empty;

        /// <summary>The stamp of the definition an editor target shows, or null if it can't be read.</summary>
        public static DefinitionStamp? Take(IEditorTarget target, IDataManager dataManager)
        {
            var stamp = target switch
            {
                ProgramKeys program => new DefinitionStamp
                {
                    Table = "PSPCMPROG",
                    Columns = program.Pairs.SelectMany((p, i) => new[] { $"OBJECTID{i + 1}", $"OBJECTVALUE{i + 1}" }).ToList(),
                    Key = program.Pairs.SelectMany(p => new[] { ((int)p.Id).ToString(), p.Value }).ToList(),
                },
                TextDefinition { IsSql: true } sql => new DefinitionStamp
                {
                    Table = "PSSQLDEFN",
                    Columns = new() { "SQLID", "SQLTYPE" },
                    Key = new() { sql.Name, sql.SqlType },
                },
                TextDefinition content => new DefinitionStamp
                {
                    Table = "PSCONTDEFN",
                    Columns = new() { "CONTNAME" },
                    Key = new() { content.Name },
                },
                _ => null,
            };
            if (stamp == null) return null;
            try
            {
                stamp.Version = stamp.Read(dataManager);
                return stamp;
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't read the version of {target.Display}: {ex.Message}");
                return null;
            }
        }

        /// <summary>Saved since the stamp was taken. False when it can't be told (so nothing is assumed saved).</summary>
        public bool SavedSince(IDataManager dataManager)
        {
            try
            {
                return Read(dataManager) != Version;
            }
            catch (Exception ex)
            {
                Debug.Log($"CodeAssist: couldn't re-read the version in {Table}: {ex.Message}");
                return false;
            }
        }

        private string Read(IDataManager dataManager)
        {
            var rows = dataManager.QueryRecordRows(Table, string.Empty, Columns, Key, 1000).Rows.Cast<DataRow>();
            var versions = rows.Select(r => long.TryParse(r["VERSION"]?.ToString()?.Trim(), out long v) ? v : (long?)null)
                .Where(v => v != null).ToList();
            return versions.Count == 0 ? string.Empty : versions.Max()!.Value.ToString();
        }
    }
}
