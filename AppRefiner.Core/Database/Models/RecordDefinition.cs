using System.Data;
using System.Globalization;

namespace AppRefiner.Database.Models
{
    /// <summary>
    /// A record definition as project sync writes it: PSRECDEFN, its PSRECFIELD rows (with the
    /// PSDBFIELD type of each field), indexes (PSINDEXDEFN / PSKEYDEFN) and which record field
    /// PeopleCode programs exist (PSPCMPROG). View text is read separately (PSSQLTEXTDEFN SQLTYPE 2).
    /// </summary>
    public sealed class RecordDefinition
    {
        public string RecName { get; init; } = string.Empty;
        public int RecType { get; init; }
        public int RecUse { get; init; }
        public int AuxFlagMask { get; init; }
        public string Description { get; init; } = string.Empty;
        public string LongDescription { get; init; } = string.Empty;
        public string SqlTableName { get; init; } = string.Empty;
        public string ParentRecName { get; init; } = string.Empty;
        public string RelatedLanguageRecName { get; init; } = string.Empty;
        public string QuerySecurityRecName { get; init; } = string.Empty;
        public string AuditRecName { get; init; } = string.Empty;
        /// <summary>PSRECDEFN.OPTDELRECNAME: the optimization delete record.</summary>
        public string OptDelRecName { get; init; } = string.Empty;
        public string SetControlField { get; init; } = string.Empty;
        public string ObjectOwnerId { get; init; } = string.Empty;
        public List<RecordFieldDefinition> Fields { get; } = new();
        public List<RecordIndexDefinition> Indexes { get; } = new();
        /// <summary>(field, event) of each record field PeopleCode program, sorted.</summary>
        public List<(string Field, string Event)> PeopleCode { get; } = new();

        /// <summary>
        /// Builds the definition from query results; null if <paramref name="defn"/> has no row.
        /// Column sets are the ones the data managers select (see GetRecordDefinition).
        /// </summary>
        public static RecordDefinition? Assemble(DataTable defn, DataTable fields, DataTable fieldTypes, DataTable indexes, DataTable keys, DataTable peopleCode)
        {
            if (defn.Rows.Count == 0) return null;
            DataRow r = defn.Rows[0];
            var record = new RecordDefinition
            {
                RecName = DbValue.Text(r, "RECNAME"),
                RecType = DbValue.Int(r, "RECTYPE"),
                RecUse = DbValue.Int(r, "RECUSE"),
                AuxFlagMask = DbValue.Int(r, "AUXFLAGMASK"),
                Description = DbValue.Text(r, "RECDESCR"),
                LongDescription = DbValue.LongText(r, "DESCRLONG"),
                SqlTableName = DbValue.Text(r, "SQLTABLENAME"),
                ParentRecName = DbValue.Text(r, "PARENTRECNAME"),
                RelatedLanguageRecName = DbValue.Text(r, "RELLANGRECNAME"),
                QuerySecurityRecName = DbValue.Text(r, "QRYSECRECNAME"),
                AuditRecName = DbValue.Text(r, "AUDITRECNAME"),
                OptDelRecName = DbValue.Text(r, "OPTDELRECNAME"),
                SetControlField = DbValue.Text(r, "SETCNTRLFLD"),
                ObjectOwnerId = DbValue.Text(r, "OBJECTOWNERID"),
            };

            // PSDBFIELD type of each plain field (subrecord rows have none).
            var types = fieldTypes.Rows.Cast<DataRow>()
                .GroupBy(r => DbValue.Text(r, "FIELDNAME"), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (DataRow row in fields.Rows)
            {
                bool isSubrecord = DbValue.Text(row, "SUBRECORD").Equals("Y", StringComparison.OrdinalIgnoreCase);
                DataRow? type = !isSubrecord && types.TryGetValue(DbValue.Text(row, "FIELDNAME"), out var t) ? t : null;
                record.Fields.Add(new RecordFieldDefinition
                {
                    FieldName = DbValue.Text(row, "FIELDNAME"),
                    FieldNum = DbValue.Int(row, "FIELDNUM"),
                    UseEdit = DbValue.Int(row, "USEEDIT"),
                    UseEdit2 = DbValue.Int(row, "USEEDIT2"),
                    EditTable = DbValue.Text(row, "EDITTABLE"),
                    DefaultRecName = DbValue.Text(row, "DEFRECNAME"),
                    DefaultFieldName = DbValue.Text(row, "DEFFIELDNAME"),
                    SetControlField = DbValue.Text(row, "SETCNTRLFLD"),
                    CurCtlFieldName = DbValue.Text(row, "CURCTLFIELDNAME"),
                    CurrCtlUse = DbValue.Int(row, "CURRCTLUSE"),
                    LabelId = DbValue.Text(row, "LABEL_ID"),
                    IsSubrecord = isSubrecord,
                    FieldType = type == null ? null : DbValue.NullableInt(type, "FIELDTYPE"),
                    Length = type == null ? 0 : DbValue.Int(type, "LENGTH"),
                    DecimalPos = type == null ? 0 : DbValue.Int(type, "DECIMALPOS"),
                });
            }
            record.Fields.Sort((a, b) => a.FieldNum.CompareTo(b.FieldNum));

            var keysByIndex = keys.Rows.Cast<DataRow>()
                .GroupBy(k => DbValue.Text(k, "INDEXID"))
                .ToDictionary(g => g.Key, g => g.OrderBy(k => DbValue.Int(k, "KEYPOSN")).ToList());
            foreach (DataRow row in indexes.Rows)
            {
                string id = DbValue.Text(row, "INDEXID");
                var index = new RecordIndexDefinition
                {
                    IndexId = id,
                    IndexType = DbValue.Int(row, "INDEXTYPE"),
                    Unique = DbValue.Int(row, "UNIQUEFLAG") == 1,
                    Active = DbValue.Int(row, "ACTIVEFLAG") == 1,
                    Clustered = DbValue.Int(row, "CLUSTERFLAG") == 1,
                    CustKeyOrder = DbValue.Int(row, "CUSTKEYORDER") == 1,
                };
                if (keysByIndex.TryGetValue(id, out var indexKeys))
                    foreach (var k in indexKeys)
                        index.Keys.Add((DbValue.Text(k, "FIELDNAME"), DbValue.Int(k, "ASCDESC") != 0));
                record.Indexes.Add(index);
            }
            record.Indexes.Sort((a, b) => string.CompareOrdinal(a.IndexId, b.IndexId));

            foreach (DataRow row in peopleCode.Rows)
            {
                var entry = (DbValue.Text(row, "FIELDNAME"), DbValue.Text(row, "EVENT"));
                if (!record.PeopleCode.Contains(entry)) record.PeopleCode.Add(entry);
            }
            record.PeopleCode.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.Field, b.Field);
                return c != 0 ? c : string.CompareOrdinal(a.Event, b.Event);
            });
            return record;
        }
    }

    /// <summary>One PSRECFIELD row. A subrecord row names the subrecord in <see cref="FieldName"/>.</summary>
    public sealed class RecordFieldDefinition
    {
        public string FieldName { get; init; } = string.Empty;
        public int FieldNum { get; init; }
        public int UseEdit { get; init; }
        public int UseEdit2 { get; init; }
        public string EditTable { get; init; } = string.Empty;
        public string DefaultRecName { get; init; } = string.Empty;
        public string DefaultFieldName { get; init; } = string.Empty;
        public string SetControlField { get; init; } = string.Empty;
        /// <summary>PSRECFIELD.CURCTLFIELDNAME: the field holding this amount's currency code.</summary>
        public string CurCtlFieldName { get; init; } = string.Empty;
        /// <summary>PSRECFIELD.CURRCTLUSE: 1 an amount with a currency control field, 2 a currency code another field names, 0 neither.</summary>
        public int CurrCtlUse { get; init; }
        public string LabelId { get; init; } = string.Empty;
        public bool IsSubrecord { get; init; }
        /// <summary>PSDBFIELD.FIELDTYPE; null for a subrecord (no PSDBFIELD row).</summary>
        public int? FieldType { get; init; }
        public int Length { get; init; }
        public int DecimalPos { get; init; }
    }

    public sealed class RecordIndexDefinition
    {
        public string IndexId { get; init; } = string.Empty;
        public int IndexType { get; init; }
        public bool Unique { get; init; }
        public bool Active { get; init; }
        public bool Clustered { get; init; }
        /// <summary>PSINDEXDEFN.CUSTKEYORDER: the key order was set by hand (Change Record Indexes, Custom Order).</summary>
        public bool CustKeyOrder { get; init; }
        /// <summary>Key fields in KEYPOSN order; Ascending from PSKEYDEFN.ASCDESC (1 = ascending).</summary>
        public List<(string Field, bool Ascending)> Keys { get; } = new();
    }

    /// <summary>A field definition: PSDBFIELD, its labels (PSDBFLDLABL) and translate values (PSXLATITEM).</summary>
    public sealed class FieldDefinition
    {
        public string FieldName { get; init; } = string.Empty;
        public int FieldType { get; init; }
        public int Length { get; init; }
        public int DecimalPos { get; init; }
        public int Format { get; init; }
        public int FormatLength { get; init; }
        public string DisplayFormat { get; init; } = string.Empty;
        /// <summary>PSDBFIELD.FORMATFAMILY: the field format family of a custom-format field (blank for the others).</summary>
        public string FormatFamily { get; init; } = string.Empty;
        /// <summary>PSDBFIELD.IMAGE_FMT: an image field's format (0 on every other type); 16 marks an attachment field.</summary>
        public int ImageFormat { get; init; }
        public int UseEdit { get; init; }
        public int UseEdit2 { get; init; }
        public string ObjectOwnerId { get; init; } = string.Empty;
        public string LongDescription { get; init; } = string.Empty;
        public List<FieldLabel> Labels { get; } = new();
        public List<TranslateValue> TranslateValues { get; } = new();

        /// <summary>Null if <paramref name="defn"/> has no row.</summary>
        public static FieldDefinition? Assemble(DataTable defn, DataTable labels, DataTable translates)
        {
            if (defn.Rows.Count == 0) return null;
            DataRow r = defn.Rows[0];
            var field = new FieldDefinition
            {
                FieldName = DbValue.Text(r, "FIELDNAME"),
                FieldType = DbValue.Int(r, "FIELDTYPE"),
                Length = DbValue.Int(r, "LENGTH"),
                DecimalPos = DbValue.Int(r, "DECIMALPOS"),
                Format = DbValue.Int(r, "FORMAT"),
                FormatLength = DbValue.Int(r, "FORMATLENGTH"),
                DisplayFormat = DbValue.Text(r, "DISPFMTNAME"),
                FormatFamily = DbValue.Text(r, "FORMATFAMILY"),
                ImageFormat = DbValue.Int(r, "IMAGE_FMT"),
                UseEdit = DbValue.Int(r, "USEEDIT"),
                UseEdit2 = DbValue.Int(r, "USEEDIT2"),
                ObjectOwnerId = DbValue.Text(r, "OBJECTOWNERID"),
                LongDescription = DbValue.LongText(r, "DESCRLONG"),
            };

            foreach (DataRow row in labels.Rows)
            {
                field.Labels.Add(new FieldLabel(
                    DbValue.Text(row, "LABEL_ID"),
                    DbValue.Text(row, "LONGNAME"),
                    DbValue.Text(row, "SHORTNAME"),
                    DbValue.Int(row, "DEFAULT_LABEL") == 1));
            }
            field.Labels.Sort((a, b) => string.CompareOrdinal(a.LabelId, b.LabelId));

            foreach (DataRow row in translates.Rows)
            {
                field.TranslateValues.Add(new TranslateValue(
                    DbValue.Text(row, "FIELDVALUE"),
                    DbValue.Text(row, "EFFDT_TEXT"),
                    DbValue.Text(row, "EFF_STATUS"),
                    DbValue.Text(row, "XLATLONGNAME"),
                    DbValue.Text(row, "XLATSHORTNAME")));
            }
            field.TranslateValues.Sort((a, b) =>
            {
                int c = string.CompareOrdinal(a.Value, b.Value);
                return c != 0 ? c : string.CompareOrdinal(a.EffDt, b.EffDt);
            });
            return field;
        }
    }

    public sealed record FieldLabel(string LabelId, string LongName, string ShortName, bool IsDefault);

    /// <summary>One PSXLATITEM row; <see cref="EffDt"/> is YYYY-MM-DD text.</summary>
    public sealed record TranslateValue(string Value, string EffDt, string EffStatus, string LongName, string ShortName);

    /// <summary>
    /// Column reads that behave the same for every data manager: DBNull, a missing column and
    /// the SQL proxy's empty-string NULLs all read as blank / 0; numbers may arrive as text.
    /// </summary>
    public static class DbValue
    {
        public static string Text(DataRow row, string column) => Raw(row, column).Trim();

        /// <summary>Long text: line endings normalized to \n, trailing whitespace trimmed, leading kept.</summary>
        public static string LongText(DataRow row, string column) =>
            Raw(row, column).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();

        public static int Int(DataRow row, string column) => NullableInt(row, column) ?? 0;

        /// <summary>
        /// A date column as YYYY-MM-DD, whether it arrives as a DateTime (Oracle, SQL Server) or
        /// text (SQL proxy); blank if the column is missing or empty.
        /// </summary>
        public static string Date(DataRow row, string column)
        {
            if (!row.Table.Columns.Contains(column)) return string.Empty;
            object value = row[column];
            if (value is DateTime dt) return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string text = Raw(row, column).Trim();
            if (text.Length == 0) return string.Empty;
            if (text.Length >= 10 && text[4] == '-' && text[7] == '-') return text.Substring(0, 10);
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : text;
        }

        public static int? NullableInt(DataRow row, string column)
        {
            string text = Text(row, column);
            if (text.Length == 0) return null;
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value)
                ? (int)value
                : null;
        }

        /// <summary>Columns that change on every save and say nothing about the definition.</summary>
        private static readonly HashSet<string> VolatileColumns = new(StringComparer.OrdinalIgnoreCase)
        {
            "VERSION", "LASTUPDDTTM", "LASTUPDOPRID", "EFFDT", "EFFDT_TEXT",
        };

        /// <summary>
        /// Every column of a <c>SELECT *</c> row except <paramref name="exclude"/> and the volatile
        /// ones, keyed by lowercased column name; blank values are left out. Dates read as YYYY-MM-DD
        /// (plus time when there is one).
        /// </summary>
        public static SortedDictionary<string, string> Properties(DataRow row, params string[] exclude)
        {
            var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (DataColumn column in row.Table.Columns)
            {
                if (VolatileColumns.Contains(column.ColumnName)
                    || exclude.Contains(column.ColumnName, StringComparer.OrdinalIgnoreCase))
                    continue;
                object value = row[column];
                string text = value switch
                {
                    DBNull or null => string.Empty,
                    DateTime dt when dt.TimeOfDay == TimeSpan.Zero => dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    decimal d => d.ToString("0.############", CultureInfo.InvariantCulture),
                    byte[] bytes => StoredText.FromBytes(bytes),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                };
                text = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
                if (text.Trim().Length == 0) continue;
                result[column.ColumnName.ToLowerInvariant()] = text.Contains('\n') ? text : text.Trim();
            }
            return result;
        }

        public static string Raw(DataRow row, string column)
        {
            if (!row.Table.Columns.Contains(column)) return string.Empty;
            object value = row[column];
            return value is DBNull or null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }
}
