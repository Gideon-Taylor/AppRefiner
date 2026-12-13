using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.ProjectSync;

namespace AppRefiner.CodeAssist
{
    /// <summary>
    /// Review's Open in App Designer and Open Containing Folder, without App Designer: what a row opens (null: nothing App
    /// Designer can open that's in the database, so the menu item is off), what an open would hold, and what Explorer is
    /// asked to show. Review opens nothing by itself: only when the developer asks.
    /// </summary>
    public static class ReviewOpen
    {
        /// <summary>
        /// What App Designer's Results list opens for a change in review (<see cref="IEditorTarget.OpenTarget"/>, or the
        /// managed type's <see cref="ManagedApplier.OpenTargetFor"/>), when it's in the database: a program or text
        /// definition that was synced (not new, not deleted) or is in the editor, or an update of an existing definition.
        /// Null for a delete, a create not applied yet, notes and scripts.
        /// </summary>
        public static string? TargetFor(ReviewItem item)
        {
            if (item.File.Change == FileChange.Deleted || item.IsReference) return null;
            if (item.Target is { } target)
                return item.Status == ReviewStatus.Applied || item.File.Change != FileChange.Added ? target.OpenTarget : null;
            if (item.Managed is { Action: ManagedAction.Update } plan) return ManagedApplier.OpenTargetFor(plan);
            return null;
        }

        /// <summary>
        /// The same for a change review settled this session (a history row), from its path: settled, it's in the database
        /// unless it was a delete. A program by <paramref name="paths"/> (the manifest, or its path), a text definition or a
        /// managed type's definition by its path. Null for anything else: a note, .refs/, an App Engine's program and SQL files,
        /// and its PeopleCode unless the manifest knows it (a synced step: its keys carry the EFFDT, which the path doesn't).
        /// </summary>
        public static string? TargetFor(string path, FileChange change, ProgramPaths? paths)
        {
            string normal = path.Replace('\\', '/');
            if (change == FileChange.Deleted || normal.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase)) return null;
            if (normal.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase))
                return paths?.Find(normal, out bool reference) is { } program && !reference ? program.OpenTarget : null;
            if (TextDefinition.FromPath(normal, out _) is { } text) return text.OpenTarget;
            // The definition's name is its first key (a component's market is left off by its OpenTarget anyway).
            if (ManagedDefinitions.For(normal) is { } type && type.ItemFor(normal) is { Keys.Count: > 0 } item && item.Keys[0].Value?.Trim() is { Length: > 0 } name)
                return type.OpenTarget(name);
            return null;
        }

        /// <summary>
        /// Why a row has nothing to open (a double-click on it says so): deleted, not in the database yet (a
        /// <paramref name="change"/> of Added to code or a definition, <paramref name="opensOnceApplied"/>), or a file
        /// App Designer has nothing for (a note, a script).
        /// </summary>
        public static string NothingToOpen(FileChange change, bool opensOnceApplied) => change switch
        {
            FileChange.Deleted => "Nothing to open in App Designer: it's deleted.",
            FileChange.Added when opensOnceApplied => "Nothing to open in App Designer yet: it isn't in the database until it's applied.",
            _ => "Nothing to open in App Designer: it isn't a definition App Designer opens (a note or a script, say).",
        };

        /// <summary>
        /// Whether opening <paramref name="target"/> (RECORD.X, PAGE.X, COMPONENT.X, MENU.X) would hold
        /// <paramref name="program"/>: the program goes into that definition (<see cref="OpenEditors.IsOpenIn"/>), so while
        /// it's open the program waits on the editor.
        /// </summary>
        public static bool Holds(string target, ProgramKeys program)
        {
            int dot = target.IndexOf('.');
            if (dot <= 0 || dot == target.Length - 1) return false;
            PSCLASSID? id = target[..dot].ToUpperInvariant() switch
            {
                "RECORD" => PSCLASSID.RECORD,
                "PAGE" => PSCLASSID.PAGE,
                "COMPONENT" => PSCLASSID.COMPONENT,
                "MENU" => PSCLASSID.MENU,
                _ => null,
            };
            if (id == null) return false;
            var opened = new OpenDefinition { Keys = new[] { new LiveProjectKey((int)id.Value, target[(dot + 1)..]) } };
            return OpenEditors.IsOpenIn(program, new[] { opened });
        }

        /// <summary>
        /// Explorer's arguments for Open Containing Folder: <c>/select,"file"</c> for a file that's there; for one that isn't
        /// (a delete) its nearest folder that is, opened. Never outside <paramref name="root"/>: a path that leaves it (..)
        /// opens the root, and the walk up stops there (the root itself, even if it's gone).
        /// </summary>
        public static string ExplorerArguments(string root, string path)
        {
            string top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            string full = Path.GetFullPath(SyncPaths.Absolute(top, path.Replace('\\', '/')));
            if (!full.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) full = top;
            if (full != top && File.Exists(full)) return $"/select,\"{full}\"";
            string folder = full == top ? top : Path.GetDirectoryName(full)!;
            while (folder.Length > top.Length && !Directory.Exists(folder)) folder = Path.GetDirectoryName(folder)!;
            return $"\"{folder}\"";
        }
    }
}
