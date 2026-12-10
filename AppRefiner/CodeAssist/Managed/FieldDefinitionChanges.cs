using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Fields from <c>fields/&lt;FIELD&gt;.yaml</c>: a new file creates the field, an edit changes its size,
    /// description or labels, a deleted file deletes it. The change is worked out as a <see cref="FieldChange"/>,
    /// so it's validated and built by <see cref="FieldChanges"/> (the verified field templates).
    /// </summary>
    public sealed class FieldDefinitionChanges : IManagedDefinition
    {
        public string Kind => "field";

        public bool Owns(string path) => NameOf(path) != null;

        public string? OpenTarget(string name) => $"FIELD.{name}";

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? ProjectItem(name) : null;

        public static LiveProjectItem ProjectItem(string name) => new()
        {
            ObjectType = ProjectObjectType.Field,
            ObjectTypeName = "Field",
            Keys = new List<LiveProjectKey> { new((int)PSCLASSID.FIELD, name) },
        };

        /// <summary>FIELD from fields/FIELD.yaml (upper case), else null.</summary>
        public static string? NameOf(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            return parts.Length == 2 && parts[0].Equals("fields", StringComparison.OrdinalIgnoreCase) &&
                   parts[1].EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && parts[1].Length > 5
                ? parts[1][..^5].Trim().ToUpperInvariant()
                : null;
        }

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a field file.");
            var plan = new ManagedPlan(this, name, context.Action);

            FieldDocument? before = null, after = null;
            if (context.Baseline != null && !TryParse(context.Baseline, out before, out string? why))
                plan.Problems.Add($"The synced {name}.yaml doesn't read ({why}). Re-sync the field.");
            if (context.Proposed != null)
            {
                if (SyncSchemas.SchemaFor(context.Path) is { } schema)
                    plan.Problems.AddRange(SyncSchemas.Check(context.Proposed, schema).Take(5).Select(p => $"{name}.yaml: {p}"));
                if (!TryParse(context.Proposed, out after, out why))
                    plan.Problems.Add($"{name}.yaml doesn't read as YAML: {why}");
            }
            if (plan.Problems.Count > 0) return plan;

            var current = FieldChanges.ReadCurrent(context.DataManager, name);
            FieldChange? change = context.Action switch
            {
                ManagedAction.Create => ToCreate(plan, name, after!),
                ManagedAction.Update => ToUpdate(plan, name, before!, after!, current),
                _ => new FieldChange { Action = FieldChange.Delete, Field = name },
            };
            if (change == null || plan.Problems.Count > 0) return plan;

            if (context.Action == ManagedAction.Update && change.Length == null && change.IntegerPositions == null &&
                change.DecimalPositions == null && change.Description == null && change.Labels.Count == 0)
                return plan; // only keys that aren't applied changed
            if (context.Action == ManagedAction.Delete && current != null && !CheckUnused(plan, name, context)) return plan;
            try
            {
                FieldChanges.Validate(change, current, null);
            }
            catch (ArgumentException ex)
            {
                plan.Problems.Add(ex.Message);
                return plan;
            }

            plan.Operations.AddRange(FieldChanges.Describe(change));
            if (context.Action == ManagedAction.Delete)
                plan.AfterApply = $"If {name} is in the App Designer project, remove it from the project there.";
            plan.Program = FieldChanges.BuildProgram(change, current);
            if (context.Action == ManagedAction.Update && (change.Length != null || change.IntegerPositions != null || change.DecimalPositions != null))
            {
                var records = FieldChanges.RecordsUsing(context.DataManager, name, 20);
                if (records.Count > 0)
                    plan.AfterApply = $"Its size changed and it's on {records.Count}{(records.Count == 20 ? "+" : "")} record(s) " +
                                      $"({string.Join(", ", records.Take(8))}{(records.Count > 8 ? ", ..." : "")}): build those (alter tables).";
            }
            return plan;
        }

        private static FieldChange? ToCreate(ManagedPlan plan, string name, FieldDocument doc)
        {
            if (doc.Field.Length > 0 && !doc.Field.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                plan.Problems.Add($"field: is {doc.Field} but the file is fields/{name}.yaml. Make them the same.");
            string type = TypeKey(doc.Type);
            var change = new FieldChange { Action = FieldChange.Create, Field = name, Type = type, Description = NullIfEmpty(doc.Description) };
            SetSize(plan, change, type, doc.Length, doc.Decimals);
            change.Labels = doc.Labels.Select(l => new FieldLabelChange { Id = l.Id, LongName = l.Long, ShortName = l.Short, Default = l.Default == true }).ToList();
            if (doc.TranslateValues.Count > 0)
                plan.Problems.Add("translate_values can't be applied yet. Create the field without them and ask for the values with request_definition_work.");
            IgnoredOnCreate(plan, doc);
            return change;
        }

        private static FieldChange? ToUpdate(ManagedPlan plan, string name, FieldDocument before, FieldDocument after, FieldChanges.CurrentField? current)
        {
            if (!after.Field.Trim().Equals(before.Field.Trim(), StringComparison.OrdinalIgnoreCase))
                plan.Problems.Add($"field: renaming ({before.Field} to {after.Field}) isn't supported. Put the name back.");
            if (!TypeKey(after.Type).Equals(TypeKey(before.Type), StringComparison.OrdinalIgnoreCase))
                plan.Problems.Add($"type: a field's type can't change ({before.Type} to {after.Type}). Put it back, or create a new field.");
            if (Yaml(before.TranslateValues) != Yaml(after.TranslateValues))
                plan.Problems.Add("translate_values can't be applied yet. Put them back and ask for the change with request_definition_work.");
            if (current == null)
            {
                plan.Problems.Add($"Field {name} isn't in the database (deleted since the sync?). Re-sync it.");
                return null;
            }
            Ignored(plan, "format", before.Format != after.Format || before.FormatLength != after.FormatLength || before.DisplayFormat != after.DisplayFormat);
            Ignored(plan, "owner_id", before.OwnerId != after.OwnerId);
            Ignored(plan, "use_edit", before.UseEdit != after.UseEdit || before.UseEdit2 != after.UseEdit2);
            if (plan.Problems.Count > 0) return null;

            var change = new FieldChange { Action = FieldChange.Update, Field = name };
            if (before.Length != after.Length || before.Decimals != after.Decimals)
                SetSize(plan, change, TypeKey(after.Type), after.Length, after.Decimals);
            string oldDescription = Normalize(before.Description), newDescription = Normalize(after.Description);
            if (oldDescription != newDescription) change.Description = newDescription;

            var old = before.Labels.ToDictionary(l => l.Id.Trim().ToUpperInvariant(), StringComparer.OrdinalIgnoreCase);
            var now = after.Labels.GroupBy(l => (l.Id ?? "").Trim().ToUpperInvariant()).Select(g => g.First()).ToList();
            foreach (var label in now)
            {
                string id = (label.Id ?? "").Trim().ToUpperInvariant();
                bool makeDefault = label.Default == true && !(old.TryGetValue(id, out var o0) && o0.Default == true);
                if (old.TryGetValue(id, out var o) && o.Long == label.Long && o.Short == label.Short && !makeDefault) continue;
                change.Labels.Add(new FieldLabelChange { Id = id, LongName = label.Long, ShortName = label.Short, Default = makeDefault });
            }
            foreach (var id in old.Keys.Where(id => !now.Any(l => l.Id.Trim().Equals(id, StringComparison.OrdinalIgnoreCase))))
            {
                if (old[id].Default == true && !now.Any(l => l.Default == true))
                    plan.Problems.Add($"labels: {id} is the default label; mark another label default: true before removing it.");
                change.Labels.Add(new FieldLabelChange { Id = id, Delete = true });
            }
            if (after.Labels.Count(l => l.Default == true) > 1) plan.Problems.Add("labels: only one label can be default: true.");
            if (after.Labels.Count == 0) plan.Problems.Add("labels: a field keeps at least one label.");
            return change;
        }

        /// <summary>
        /// A delete needs the field off every record first. Records the agent is changing to drop it make the delete
        /// wait for those to be applied; any other record refuses it.
        /// </summary>
        private static bool CheckUnused(ManagedPlan plan, string name, ManagedContext context)
        {
            var records = FieldChanges.RecordsUsing(context.DataManager, name, 50);
            if (records.Count == 0) return true;
            var blocking = new List<string>();
            foreach (string record in records)
            {
                string path = RecordSyncHandler.PathFor(record);
                string? yaml = context.ReadFile(path);
                // The agent's version takes the field off, or deletes the record (file gone).
                bool dropped = context.IsChanged(path) && (yaml == null || TryParseRecord(yaml) is { } doc &&
                               !doc.Fields.Any(f => (f.Name ?? "").Trim().Equals(name, StringComparison.OrdinalIgnoreCase)));
                if (dropped) plan.Waiting.Add(new ManagedDependency("record", record,
                    yaml == null ? $"Record {record} still has {name}: apply the deletion of {path} first."
                                 : $"Record {record} still has {name}: apply the change to {path} that removes it first.", path));
                else blocking.Add(record);
            }
            if (blocking.Count > 0)
            {
                plan.Problems.Add($"Field {name} is still on record(s) {string.Join(", ", blocking.Take(10))}{(blocking.Count > 10 ? ", ..." : "")}. " +
                                  "Remove it from them (edit their record.yaml) and submit those with the delete.");
                return false;
            }
            return true;
        }

        private static void SetSize(ManagedPlan plan, FieldChange change, string type, int? length, int? decimals)
        {
            switch (type)
            {
                case "char":
                case "long_char":
                    change.Length = length;
                    break;
                case "number":
                case "signed_number":
                    // The file has the stored length: integer + decimal positions, +1 for the point, +1 for a sign.
                    int dec = decimals ?? 0;
                    if (length == null)
                    {
                        plan.Problems.Add("length: a number field needs its length (integer digits + decimals, +1 if it has decimals, +1 if signed).");
                        return;
                    }
                    int integer = length.Value - dec - (dec > 0 ? 1 : 0) - (type == "signed_number" ? 1 : 0);
                    if (integer < 0 || dec < 0)
                        plan.Problems.Add($"length {length} with {dec} decimals leaves no room for integer digits (length counts integer digits + " +
                                          "decimals, +1 if it has decimals, +1 if signed: 7.2 signed is length 11).");
                    change.IntegerPositions = integer;
                    change.DecimalPositions = dec;
                    break;
                default:
                    if (length != null || decimals != null) plan.Warnings.Add($"A {type} field has a fixed size: length and decimals are ignored.");
                    break;
            }
        }

        /// <summary>The file's type word as <see cref="FieldChanges.Types"/> names it ("long" is long_char).</summary>
        private static string TypeKey(string? type)
        {
            string t = (type ?? "").Trim().ToLowerInvariant();
            return t == "long" ? "long_char" : t;
        }

        private static void IgnoredOnCreate(ManagedPlan plan, FieldDocument doc)
        {
            if (doc.Format != 0 || doc.FormatLength != null || doc.DisplayFormat != null)
                plan.Warnings.Add("format, format_length and display_format aren't applied: the field gets the default format.");
            if (doc.UseEdit != null || doc.UseEdit2 != null) plan.Warnings.Add("use_edit and use_edit2 aren't applied.");
            if (doc.OwnerId != null) plan.Warnings.Add("owner_id isn't applied.");
        }

        private static void Ignored(ManagedPlan plan, string key, bool changed)
        {
            if (changed) plan.Warnings.Add($"{key} changed, which isn't applied.");
        }

        private static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Trim();

        private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

        private static string Yaml(object? value) => value == null ? "" : SyncYaml.Serializer.Serialize(value);

        private static bool TryParse(string yaml, out FieldDocument? doc, out string? why)
        {
            try
            {
                doc = SyncYaml.Deserializer.Deserialize<FieldDocument>(yaml) ?? new FieldDocument();
                doc.Labels ??= new();
                doc.TranslateValues ??= new();
                doc.Field ??= string.Empty;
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

        private static RecordDocument? TryParseRecord(string yaml)
        {
            try
            {
                var doc = SyncYaml.Deserializer.Deserialize<RecordDocument>(yaml);
                if (doc != null) doc.Fields ??= new();
                return doc;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
