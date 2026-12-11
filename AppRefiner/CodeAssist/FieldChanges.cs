using AppRefiner.Database;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using System.Data;
using System.Text;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// A field create, change or delete, worked out from the agent's fields/FIELD.yaml
    /// (<see cref="Managed.FieldDefinitionChanges"/>) and applied from review through %Metadata.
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

        /// <summary>PSDBFIELD.FORMAT (<see cref="FieldChanges.FormatNames"/>); a create without it gets 0, upper case.</summary>
        public int? Format { get; set; }

        /// <summary>PSDBFIELD.OBJECTOWNERID; "" clears it on an update.</summary>
        public string? OwnerId { get; set; }

        /// <summary>The field's translate values change (TranslateDefn), saved last.</summary>
        public Managed.TranslateChange? Translates { get; set; }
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
    /// Validating, describing and building the program for <see cref="FieldChange"/>s. The program run in App Designer is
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

        /// <summary>
        /// PSDBFIELD.FORMAT codes offered from a field file, as App Designer's Field Format list. Checked against delivered fields
        /// on EP92U058 (8.63): EMPLID 0, NAME 1, PHONE_WORK 2 (length 12), ZIP 3, SSN 4, DESCR 6, ACCESSPSWD 7, ACH_RECORD_SIZE 8,
        /// SDK_SIN 9, REMIT_PHONE 10, BILL_TO_POSTAL 11, DTTM_STAMP 12; 14 (custom, needs a display format) isn't offered. The
        /// manager stores any number (99 saved), so the file is checked here.
        /// </summary>
        public static readonly IReadOnlyDictionary<int, string> FormatNames = new Dictionary<int, string>
        {
            [0] = "upper case",
            [1] = "name",
            [2] = "phone number (North America)",
            [3] = "postal code (North America)",
            [4] = "SSN",
            [6] = "mixed case",
            [7] = "raw binary",
            [8] = "numbers",
            [9] = "SIN",
            [10] = "phone number (international)",
            [11] = "postal code (international)",
            [12] = "seconds",
            [13] = "microseconds",
        };

        /// <summary>The formats a field type (PSDBFIELD.FIELDTYPE) can have, from what delivered fields of that type use.</summary>
        public static IReadOnlyList<int> FormatsFor(int fieldType) => fieldType switch
        {
            0 => new[] { 0, 1, 2, 3, 4, 6, 7, 8, 9, 10, 11 },
            1 or 2 or 3 => new[] { 0, 7 },
            5 or 6 => new[] { 0, 12, 13 },
            _ => new[] { 0 },
        };

        /// <summary>A format for messages: "6 (mixed case)".</summary>
        public static string FormatText(int format) => FormatNames.TryGetValue(format, out var n) ? $"{format} ({n})" : format.ToString();

        /// <summary>Null if <paramref name="format"/> is offered for the type, else the problem.</summary>
        public static string? CheckFormat(int fieldType, int format)
        {
            var allowed = FormatsFor(fieldType);
            if (allowed.Contains(format)) return null;
            string typeName = Types.FirstOrDefault(t => t.Value == fieldType).Key ?? $"type {fieldType}";
            return $"format: {format} isn't offered for a {typeName} field: use {string.Join(", ", allowed.Select(FormatText))}" +
                   (format == 14 ? " (custom formats need a display format family: set those in App Designer)" : "") + ".";
        }

        /// <summary>The type words a field file uses for the types that can be created.</summary>
        private const string TypeList = "char, long, number, signed_number, date, time, datetime";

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
            if (change.Labels.Count > MaxLabels) throw new ArgumentException($"At most {MaxLabels} labels.");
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
            if (current != null) throw new ArgumentException($"Field {change.Field} already exists. Edit its fields/{change.Field}.yaml (get_definition gets it) instead.");
            change.Type = change.Type?.Trim().ToLowerInvariant();
            if (change.Type == null)
                throw new ArgumentException($"'type' is required to create a field: one of {TypeList}.");
            if (!Types.TryGetValue(change.Type, out int type))
                throw new ArgumentException($"Type '{change.Type}' can't be created here: use one of {TypeList}.");
            ValidateSize(change, type, creating: true);
            if (change.Labels.Count == 0)
                throw new ArgumentException("A new field needs at least one label (id, long, short); the field's name is the usual id.");
            if (change.Labels.Any(l => l.Delete)) throw new ArgumentException("A new field has no labels to delete.");
            if (!change.Labels.Any(l => l.Default)) change.Labels[0].Default = true;
        }

        private static void ValidateUpdate(FieldChange change, CurrentField? current, int? pendingType)
        {
            if (change.Type != null)
                throw new ArgumentException("A field's type can't be changed here. Leave 'type' out of an update.");
            int? type = current?.Type ?? pendingType;
            if (type == null)
                throw new ArgumentException($"Field {change.Field} doesn't exist.");
            ValidateSize(change, type.Value, creating: false);
            if (change.Length == null && change.IntegerPositions == null && change.DecimalPositions == null &&
                change.Description == null && change.Labels.Count == 0 && change.Format == null && change.OwnerId == null &&
                (change.Translates == null || change.Translates.Empty))
                throw new ArgumentException("Nothing to change: a size, the description, labels, format, owner id or translate values.");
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
                throw new ArgumentException($"Label {label.Id} needs a long name of 1 to {MaxLongName} characters.");
            if (string.IsNullOrEmpty(label.ShortName) || label.ShortName.Length > MaxShortName)
                throw new ArgumentException($"Label {label.Id} needs a short name of 1 to {MaxShortName} characters.");
            if (label.LongName.Any(char.IsControl) || label.ShortName.Any(char.IsControl))
                throw new ArgumentException($"Label {label.Id}'s names can't hold control characters.");
        }

        private static bool IsName(string text) =>
            text.Length > 0 && char.IsAsciiLetter(text[0]) && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        /// <summary>What Apply will do, one line each, for the developer.</summary>
        public static List<string> Describe(FieldChange change)
        {
            var lines = new List<string>();
            if (change.Action == FieldChange.Delete)
            {
                lines.Add($"Delete field {change.Field}, its labels and translate values (refused if any record uses it)");
                return lines;
            }
            if (change.Action == FieldChange.Create)
            {
                lines.Add($"Create field {change.Field}, type {change.Type}" +
                          (change.Type is "number" or "signed_number"
                              ? $", {change.IntegerPositions} integer and {change.DecimalPositions ?? 0} decimal positions"
                              : change.Length is { } l ? $", length {(l == 0 && change.Type == "long_char" ? "0 (no limit)" : l)}" : "") +
                          $", format {FormatText(change.Format ?? 0)}" + (string.IsNullOrEmpty(change.OwnerId) ? "" : $", owner id {change.OwnerId}"));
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
                if (change.Format is { } format) lines.Add($"Set {change.Field}'s format to {FormatText(format)}");
                if (change.OwnerId != null) lines.Add(change.OwnerId.Length == 0 ? $"Clear {change.Field}'s owner id" : $"Set {change.Field}'s owner id to {change.OwnerId}");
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
            if (change.Translates != null) lines.AddRange(Managed.FieldTranslates.Describe(change.Translates));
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
                    $"CreateField({name}, {type}, {length}, {decimals}, {S(change.Description)}, {S(first.Id)}, {S(first.LongName)}, {S(first.ShortName)}, " +
                    $"{change.Format ?? 0}, {S(change.OwnerId)})");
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
                if (change.Format != null) { props.Add("\"Format\""); values.Add(change.Format.Value.ToString()); }
                if (change.OwnerId != null) { props.Add("\"ObjectOwnerId\""); values.Add(S(change.OwnerId)); }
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
            string functions = "";
            // A create checks a given owner id; an update checks any owner id change, a cleared one included.
            bool checkOwner = change.Action == FieldChange.Create ? !string.IsNullOrEmpty(change.OwnerId) : change.OwnerId != null;
            if (change.Format != null || checkOwner)
            {
                functions += FieldIsFunction;
                script.Step($"check {change.Field}'s format / owner id", $"ArFieldIs({name}, {change.Format ?? -1}, {S(change.OwnerId)}, {(checkOwner ? "True" : "False")})");
            }
            script.Step($"read {change.Field}", $"GetField({name})");
            if (change.Translates is { Empty: false } translates)
            {
                // Last: an update's UpdateDefn may commit by itself, so it runs only when every step before it passed.
                functions += Managed.FieldTranslates.Function(change.Field, translates);
                script.Step($"translate values of {change.Field}", Managed.FieldTranslates.Call);
            }
            return MetadataTemplates.BuildProgram(new[] { "RecordFieldDefn", "TranslateDefn" }, templates, functions + script.Build());
        }

        /// <summary>Read-back of PSDBFIELD.FORMAT (-1: not checked) and OBJECTOWNERID (when &amp;checkOwner; "" = cleared, stored ' ').</summary>
        private const string FieldIsFunction =
            "Function ArFieldIs(&fld As string, &format As integer, &owner As string, &checkOwner As boolean) Returns string\n" +
            "   Local integer &n;\n" +
            "   If &format >= 0 Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSDBFIELD WHERE FIELDNAME = :1 AND FORMAT = :2\", &fld, &format, &n);\n" +
            "      If &n = 0 Then\n         Return \"ERR: PSDBFIELD \" | &fld | \" doesn't have format \" | &format | \" after the save\";\n      End-If;\n" +
            "   End-If;\n" +
            "   If &checkOwner And All(&owner) Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSDBFIELD WHERE FIELDNAME = :1 AND OBJECTOWNERID = :2\", &fld, &owner, &n);\n" +
            "      If &n = 0 Then\n         Return \"ERR: PSDBFIELD \" | &fld | \" doesn't have owner id \" | &owner | \" after the save\";\n      End-If;\n" +
            "   End-If;\n" +
            "   If &checkOwner And None(&owner) Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSDBFIELD WHERE FIELDNAME = :1 AND OBJECTOWNERID = ' '\", &fld, &n);\n" +
            "      If &n = 0 Then\n         Return \"ERR: PSDBFIELD \" | &fld | \" still has an owner id after clearing it\";\n      End-If;\n" +
            "      If &n = 0 Then\n         Return \"ERR: PSDBFIELD \" | &fld | \" doesn't have owner id \" | &owner | \" after the save\";\n      End-If;\n" +
            "   End-If;\n" +
            "   Return \"OK: \" | &fld | \" format and owner id as given\";\n" +
            "End-Function;\n\n";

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

        /// <summary>Records that have the field (up to <paramref name="max"/>).</summary>
        public static List<string> RecordsUsing(IDataManager dataManager, string field, int max = 50)
        {
            var rows = dataManager.QueryRecordRows("PSRECFIELD", string.Empty, new[] { "FIELDNAME" }, new[] { field }, max);
            // Only rows that really have the field: the SQL proxy can return one empty row when nothing matches.
            return rows.Rows.Cast<DataRow>()
                .Where(r => string.Equals(r["FIELDNAME"]?.ToString()?.Trim(), field, StringComparison.OrdinalIgnoreCase))
                .Select(r => r["RECNAME"]?.ToString()?.Trim() ?? string.Empty)
                .Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
