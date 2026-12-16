using AppRefiner.Database;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync
{
    /// <summary>
    /// One file a definition is written as. <see cref="RelativePath"/> uses forward slashes. Text is
    /// written as UTF-8 with CRLF line endings; a binary file (an image) carries <see cref="Bytes"/>
    /// and is written exactly as given.
    /// </summary>
    public sealed record SyncFile(string RelativePath, string Content, byte[]? Bytes = null)
    {
        public static SyncFile Binary(string relativePath, byte[] bytes) => new(relativePath, string.Empty, bytes);

        public byte[] ToBytes() => Bytes ?? new System.Text.UTF8Encoding(false).GetBytes(SyncPaths.NormalizeLineEndings(Content));
    }

    /// <summary>
    /// Writes one kind of project item as files. Handlers are stateless; the engine owns disk
    /// writes, ownership and the manifest.
    /// </summary>
    public interface IProjectSyncHandler
    {
        /// <summary>Short kind name for reports and the item list, e.g. "PeopleCode".</summary>
        string Kind { get; }

        bool CanHandle(LiveProjectItem item);

        /// <summary>The item as <see cref="SyncFilter"/> sees it. Only called if <see cref="CanHandle"/>.</summary>
        SyncSubject Subject(LiveProjectItem item);

        /// <summary>
        /// Reads the definition and returns its files, or an empty list if it isn't in the
        /// database. Throws on query failures; the engine reports them per item.
        /// </summary>
        IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager);

        /// <summary>
        /// Notes from the last <see cref="Export"/> for the sync report (e.g. stored values the file
        /// format doesn't cover), cleared by the call.
        /// </summary>
        IReadOnlyList<string> TakeWarnings() => Array.Empty<string>();
    }
}
