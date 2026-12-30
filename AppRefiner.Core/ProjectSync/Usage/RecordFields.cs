using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.ProjectSync.Handlers;

namespace AppRefiner.ProjectSync.Usage
{
    /// <summary>
    /// One row of a record, as record.yaml has it. <paramref name="Type"/> is spelled as there (<c>char(10)</c>); a subrecord is
    /// one row, <c>subrecord</c>, and its fields are that record's own; "" when the field has no definition.
    /// </summary>
    public sealed record RecordFieldInfoRow(string Field, string Type, bool Key, bool Search, bool List);

    /// <summary>A record's fields with their types, which belong to the field definitions.</summary>
    public static class RecordFields
    {
        /// <summary>
        /// The record's rows in order, read from the database; null when there's no such record. Throws when it can't be read.
        /// The SQL proxy's row for no match (zeros and blanks) is neither a record nor a field: it has no name.
        /// </summary>
        /// <remarks>
        /// Through the SQL proxy it is three queries (the record, its fields, their types); a direct connection reads the
        /// whole definition. No query is sent after <paramref name="cancellation"/> (OperationCanceledException).
        /// </remarks>
        public static IReadOnlyList<RecordFieldInfoRow>? Read(IDataManager dataManager, string record, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = dataManager is SqlProxyDataManager proxy ? proxy.GetRecordFields(record, cancellation) : dataManager.GetRecordDefinition(record);
            cancellation.ThrowIfCancellationRequested();
            return Rows(read);
        }

        private static IReadOnlyList<RecordFieldInfoRow>? Rows(RecordDefinition? read) =>
            read is not { RecName.Length: > 0 } definition ? null
            : definition.Fields.Where(f => f.FieldName.Length > 0).Select(f => new RecordFieldInfoRow(
                f.FieldName,
                f.IsSubrecord ? "subrecord" : TypeText(f) ?? string.Empty,
                (f.UseEdit & RecordSyncHandler.UseEdit.Key) != 0,
                (f.UseEdit & RecordSyncHandler.UseEdit.SearchKey) != 0,
                (f.UseEdit & RecordSyncHandler.UseEdit.ListBoxItem) != 0)).ToList();

        /// <summary>record.yaml's <c>type</c>; null for a subrecord or a field with no definition.</summary>
        internal static string? TypeText(RecordFieldDefinition f) =>
            f.IsSubrecord || f.FieldType == null ? null : FieldSyncHandler.TypeText(f.FieldType.Value, f.Length, f.DecimalPos);
    }
}
