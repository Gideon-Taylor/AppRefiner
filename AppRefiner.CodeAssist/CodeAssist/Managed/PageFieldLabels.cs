using System.Data;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// The label a bound page control shows when its file gives no <c>label:</c>: the one lookup Apply (<see cref="PageChanges"/>)
    /// and the layout tools (layout_page, preview_page) share. The record field's label id (the agent's
    /// <c>records/REC/record.yaml</c> <c>label_id</c> when it gives one, else PSRECFIELD / PSRECFIELDDB.LABEL_ID) picks among the field's labels;
    /// without one, the field's default label. The labels are the agent's <c>fields/FIELD.yaml</c> when there is one (a new field
    /// isn't in the database yet, and a changed one is about to be) when it has a long label, else PSDBFLDLABL. The long name is the label; null when
    /// nothing reads. Each answer is cached for the life of the instance.
    /// </summary>
    public sealed class PageFieldLabels
    {
        private readonly Func<string, string?> agentFile;
        private readonly Database.IDataManager? dataManager;
        private readonly Dictionary<string, string?> cache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> agentFilesUsed = new(StringComparer.Ordinal);
        private List<string>? reading;

        /// <param name="agentFile">The agent's text of a session file by relative path, or null when it has none.</param>
        /// <param name="dataManager">The database, or null when there's no connection.</param>
        public PageFieldLabels(Func<string, string?> agentFile, Database.IDataManager? dataManager)
        {
            this.agentFile = agentFile;
            this.dataManager = dataManager;
        }

        public string? DefaultLabel(string rec, string fld)
        {
            rec = (rec ?? "").Trim().ToUpperInvariant();
            fld = (fld ?? "").Trim().ToUpperInvariant();
            if (fld.Length == 0) return null;
            string key = $"{rec}|{fld}";
            if (cache.TryGetValue(key, out var known)) return known;
            string? label = null;
            reading = new List<string>();
            try { label = Read(rec, fld); }
            catch (Exception ex) { Debug.Log($"Page labels: {rec}.{fld} failed: {ex.Message}"); }
            agentFilesUsed[key] = reading;
            reading = null;
            cache[key] = label;
            return label;
        }

        /// <summary>
        /// The agent's files <see cref="DefaultLabel"/> took its answer from, rather than the database: the field file that gave
        /// the label, the record file that gave the label id. Empty when the answer is the database's. What uses the label for
        /// something it saves must have these submitted (<see cref="ManagedPlan.ContentFiles"/>).
        /// </summary>
        public IReadOnlyList<string> AgentFilesFor(string rec, string fld)
        {
            DefaultLabel(rec, fld);
            string key = $"{(rec ?? "").Trim().ToUpperInvariant()}|{(fld ?? "").Trim().ToUpperInvariant()}";
            return agentFilesUsed.TryGetValue(key, out var files) ? files : Array.Empty<string>();
        }

        private string? Read(string rec, string fld)
        {
            string labelId = LabelId(rec, fld);
            if (Agent<FieldDocument>(FieldSyncHandler.PathFor(fld)) is { } field)
            {
                var labels = field.Labels.Where(l => l != null && (l.Long ?? "").Trim().Length > 0).ToList();
                var pick = (labelId.Length > 0 ? labels.FirstOrDefault(l => Same(l.Id, labelId)) : null)
                           ?? labels.FirstOrDefault(l => l.Default == true) ?? labels.FirstOrDefault();
                if (pick != null)
                {
                    reading?.Add(FieldSyncHandler.PathFor(fld));
                    return pick.Long.Trim();
                }
                // No usable long label in the file: the database's, if it has the field.
            }
            var row = (labelId.Length > 0 ? Row("PSDBFLDLABL", new[] { "FIELDNAME", "LABEL_ID" }, new[] { fld, labelId }) : null)
                      ?? Row("PSDBFLDLABL", new[] { "FIELDNAME", "DEFAULT_LABEL" }, new[] { fld, "1" });
            return row != null && ManagedSql.Text(row, "LONGNAME") is { Length: > 0 } name ? name : null;
        }

        /// <summary>The record field's label id: the agent's record file's, else the database's; "" for the default label.</summary>
        private string LabelId(string rec, string fld)
        {
            if (rec.Length == 0) return "";
            // The agent's record file's label_id when it gives one; else the database's (a file without label_id says nothing).
            if (Agent<RecordDocument>(RecordSyncHandler.PathFor(rec)) is { } record
                && (record.Fields.FirstOrDefault(f => f != null && Same(f.Name, fld))?.LabelId ?? "").Trim() is { Length: > 0 } fileId)
            {
                reading?.Add(RecordSyncHandler.PathFor(rec));
                return fileId.ToUpperInvariant();
            }
            var rf = Row("PSRECFIELD", new[] { "RECNAME", "FIELDNAME" }, new[] { rec, fld })
                     ?? Row("PSRECFIELDDB", new[] { "RECNAME", "FIELDNAME" }, new[] { rec, fld });
            return rf == null ? "" : ManagedSql.Text(rf, "LABEL_ID").Trim().ToUpperInvariant();
        }

        private T? Agent<T>(string path) where T : class, new() =>
            agentFile(path) is { Length: > 0 } yaml && ManagedSql.TryParse(yaml, out T? doc, out _) ? doc : null;

        private DataRow? Row(string table, string[] columns, string[] values) =>
            dataManager == null ? null : ManagedSql.Rows(dataManager, table, columns, values, 1).FirstOrDefault();

        private static bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
