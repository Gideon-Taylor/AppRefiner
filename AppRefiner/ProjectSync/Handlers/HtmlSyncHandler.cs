using AppRefiner.Database;
using AppRefiner.Database.Models;
using AppRefiner.LiveProject;

namespace AppRefiner.ProjectSync.Handlers
{
    /// <summary>HTML definitions as <c>html/&lt;NAME&gt;.html</c>, content exactly as stored.</summary>
    public sealed class HtmlSyncHandler : IProjectSyncHandler
    {
        public string Kind => "HTML";

        public bool CanHandle(LiveProjectItem item) => item.ObjectType == ProjectObjectType.Html && Name(item).Length > 0;

        public SyncSubject Subject(LiveProjectItem item) =>
            SyncSubject.Definition(DefinitionOwnerType.Html, Name(item), PrefixRule.Html);

        public IReadOnlyList<SyncFile> Export(LiveProjectItem item, IDataManager dataManager) =>
            ExportHtml(Name(item), dataManager);

        /// <summary>An HTML definition's file by name; empty if it doesn't exist.</summary>
        internal static IReadOnlyList<SyncFile> ExportHtml(string name, IDataManager dataManager)
        {
            var definition = dataManager.GetHtmlDefinition(name);
            // GetHtmlDefinition returns empty content when there are no rows. PSCONTENT holds UTF-16 text
            // with a terminating null, which isn't part of the HTML.
            string content = definition.Content.TrimEnd('\0');
            if (content.Length == 0) return Array.Empty<SyncFile>();
            return new[] { new SyncFile(SyncPaths.Relative("html", name + ".html"), content) };
        }

        /// <summary>The HTML key (class 90), or the first key if App Designer uses another class.</summary>
        private static string Name(LiveProjectItem item)
        {
            var key = item.Keys.FirstOrDefault(k => k.ClassId == (int)PSCLASSID.HTML);
            if (key.ClassId == 0 && item.Keys.Count > 0) key = item.Keys[0];
            return key.Value?.Trim() ?? string.Empty;
        }
    }
}
