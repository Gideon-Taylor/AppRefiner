using AppRefiner.Database;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text;

namespace AppRefiner.CodeAssist
{
    /// <summary>The groups review lists changes in, by the type of definition, in display order.</summary>
    public enum ReviewGroup
    {
        AppClasses,
        RecordPeopleCode,
        ComponentPeopleCode,
        PagePeopleCode,
        /// <summary>Menu, component interface and message PeopleCode, and a .pcode file where sync puts none.</summary>
        OtherPeopleCode,
        Records,
        Fields,
        SqlObjects,
        /// <summary>Everything sync writes under app_engines/, the programs' PeopleCode included.</summary>
        AppEngines,
        Html,
        Pages,
        Components,
        Menus,
        /// <summary>Content references and portal folders.</summary>
        Portal,
        /// <summary>Permission lists: a group of their own, apart from roles, which often share their names.</summary>
        PermissionLists,
        Roles,
        IntegrationBroker,
        OtherDefinitions,
        /// <summary>.docs/ and anything else that isn't a definition's file.</summary>
        Notes,
    }

    /// <summary>
    /// How review's list reads: which group a changed file goes in and its readable name (the path stays in the row's
    /// tooltip), what kind of status a change has (for the row's colour and the counts), the group headers, the summary
    /// line and the Copy list text. No database, no App Designer; only <see cref="Describe(string, string, ReviewItem?)"/>
    /// without an item reads anything (the sync manifest).
    /// </summary>
    public static class ReviewNaming
    {
        // The kinds of status a row has (StatusKind for a change; Applied for a settled one from the session's history).
        public const string Ready = "ready";
        /// <summary>Ready, with warnings: counted with <see cref="Ready"/>.</summary>
        public const string Warning = "warning";
        public const string Waiting = "waiting";
        /// <summary>The agent hasn't submitted it as it is now.</summary>
        public const string Working = "working";
        /// <summary>Sent back to the agent: counted with <see cref="Working"/>.</summary>
        public const string Returned = "returned";
        /// <summary>Held by the developer (You're fixing this).</summary>
        public const string Fixing = "fixing";
        /// <summary>Put into App Designer's editor, not saved yet.</summary>
        public const string InEditor = "in editor";
        /// <summary>Settled by review this session (a history row).</summary>
        public const string Applied = "applied";
        public const string ToRead = "to read";
        /// <summary>By hand, Review, Done: in the totals only.</summary>
        public const string Other = "other";

        private const string Separator = " · ";

        public static string GroupTitle(ReviewGroup g) => g switch
        {
            ReviewGroup.AppClasses => "App Classes",
            ReviewGroup.RecordPeopleCode => "Record PeopleCode",
            ReviewGroup.ComponentPeopleCode => "Component PeopleCode",
            ReviewGroup.PagePeopleCode => "Page PeopleCode",
            ReviewGroup.OtherPeopleCode => "Other PeopleCode",
            ReviewGroup.Records => "Records",
            ReviewGroup.Fields => "Fields",
            ReviewGroup.SqlObjects => "SQL Objects",
            ReviewGroup.AppEngines => "App Engines",
            ReviewGroup.Html => "HTML",
            ReviewGroup.Pages => "Pages",
            ReviewGroup.Components => "Components",
            ReviewGroup.Menus => "Menus",
            ReviewGroup.Portal => "Portal",
            ReviewGroup.PermissionLists => "Permission Lists",
            ReviewGroup.Roles => "Roles",
            ReviewGroup.IntegrationBroker => "Integration Broker",
            ReviewGroup.OtherDefinitions => "Other Definitions",
            _ => "Notes",
        };

        /// <summary>
        /// The group and readable name of the changed file at <paramref name="path"/>. With its <paramref name="item"/>, the
        /// name is the program's or managed plan's own (a text definition's is read from the path either way); without one (a settled change from the session's
        /// history) a program is read from the path (<see cref="ProgramPaths"/>, which loads the sync manifest: pass one to
        /// the other overload when describing many).
        /// </summary>
        public static (ReviewGroup Group, string Name) Describe(string root, string path, ReviewItem? item) =>
            Describe(path, item, item == null && path.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase) ? new ProgramPaths(root) : null);

        /// <summary><see cref="Describe(string, string, ReviewItem?)"/> with the program lookup to use when there's no item (null: none).</summary>
        public static (ReviewGroup Group, string Name) Describe(string path, ReviewItem? item, ProgramPaths? paths)
        {
            string normal = path.Replace('\\', '/');
            bool reference = normal.StartsWith(SyncPaths.ReferencesDir + "/", StringComparison.OrdinalIgnoreCase);
            string relative = reference ? normal[(SyncPaths.ReferencesDir.Length + 1)..] : normal;
            var segments = relative.Split('/');
            bool pcode = relative.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase);
            var group = GroupOf(segments, pcode);
            // App Engine PeopleCode is named from its path, like the rest of the program's files (its keys carry the EFFDT).
            var program = group == ReviewGroup.AppEngines ? null : item != null ? item.Program : pcode ? paths?.Find(normal, out _) : null;
            string name = program != null ? ProgramName(program)
                : group == ReviewGroup.Notes ? NoteName(relative)
                // From the path, with or without the item, so a change and its later Applied row read the same. (An App
                // Engine statement's TextDefinition needs the database: PathName reads its name from the path both times.)
                : TextDefinition.FromPath(relative, out _) is { Kind: not TextKind.ViewSql } text ? text.Display
                : item?.Managed is { } plan ? plan.Name
                : PathName(group, segments);
            return (group, reference ? name + "  (.refs)" : name);
        }

        /// <summary>
        /// By the path's top folder, as sync (<c>ProjectSync/Handlers</c>) and the managed types write them. A folder
        /// that isn't listed is a definition of some other type; a file at the root, or under a dot folder, is a note.
        /// </summary>
        private static ReviewGroup GroupOf(string[] segments, bool pcode)
        {
            if (segments.Length < 2 || segments[0].StartsWith('.')) return ReviewGroup.Notes;
            switch (segments[0].ToLowerInvariant())
            {
                case "app_packages": return ReviewGroup.AppClasses;
                case "records": return pcode ? ReviewGroup.RecordPeopleCode : ReviewGroup.Records;
                case "components": return pcode ? ReviewGroup.ComponentPeopleCode : ReviewGroup.Components;
                case "pages": return pcode ? ReviewGroup.PagePeopleCode : ReviewGroup.Pages;
                case "menus": return pcode ? ReviewGroup.OtherPeopleCode : ReviewGroup.Menus;
                case "fields": return ReviewGroup.Fields;
                case "sql": return ReviewGroup.SqlObjects;
                case "html": return ReviewGroup.Html;
                case "app_engines": return ReviewGroup.AppEngines;
                case "portal_registry": return ReviewGroup.Portal;
                case "permission_lists": return ReviewGroup.PermissionLists;
                case "roles": return ReviewGroup.Roles;
                case "integration_broker": return pcode ? ReviewGroup.OtherPeopleCode : ReviewGroup.IntegrationBroker;
                default: return pcode ? ReviewGroup.OtherPeopleCode : ReviewGroup.OtherDefinitions;
            }
        }

        /// <summary>"PKG:SUB:Class" for an app class; else the keys, then the event after two spaces ("REC.FIELD  FieldChange").</summary>
        private static string ProgramName(ProgramKeys program)
        {
            if (program.Root == PSCLASSID.APPLICATION_PACKAGE) return program.Display;
            string keys = string.Join(".", program.Pairs.Where(p => p.Id != PSCLASSID.METHOD).Select(p => p.Value));
            string evt = program.Value(PSCLASSID.METHOD);
            return keys.Length == 0 || evt.Length == 0 ? program.Display : $"{keys}  {evt}";
        }

        private static string NoteName(string relative) =>
            relative.StartsWith(SyncPaths.NotesDir + "/", StringComparison.OrdinalIgnoreCase) ? relative[(SyncPaths.NotesDir.Length + 1)..] : relative;

        /// <summary>The definition's name from where its file is: the folder that holds its files, or the file's name.</summary>
        private static string PathName(ReviewGroup group, string[] segments)
        {
            string file = segments[^1];
            string stem = WithoutExtension(file);
            switch (group)
            {
                case ReviewGroup.Portal:
                    // portal_registry/PORTAL/folders.../NAME.yaml, or .../FOLDER/_folder.yaml: as the plans name them.
                    if (segments.Length < 3) return stem;
                    return file.Equals("_folder.yaml", StringComparison.OrdinalIgnoreCase) && segments.Length >= 4
                        ? $"{segments[1]}/{segments[^2]}"
                        : $"{segments[1]}/{stem}";

                case ReviewGroup.IntegrationBroker:
                    // integration_broker/<kind>/NAME.yaml, documents/PACKAGE/NAME.VERSION.yaml
                    return segments.Length < 3 ? stem : string.Join("/", segments.Skip(2).SkipLast(1).Append(stem));

                case ReviewGroup.Records:
                case ReviewGroup.Pages:
                case ReviewGroup.Components:
                case ReviewGroup.Menus:
                    if (segments.Length < 3) return stem;
                    // The definition's own file names it; another file under it says which.
                    if (stem.Equals(group switch { ReviewGroup.Records => "record", ReviewGroup.Pages => "page", ReviewGroup.Components => "component", _ => "menu" },
                            StringComparison.OrdinalIgnoreCase) && file.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
                        return segments[1];
                    string rest = file.Equals("view.sql", StringComparison.OrdinalIgnoreCase) && segments.Length == 3
                        ? "view SQL"
                        : string.Join("/", segments.Skip(2));
                    return $"{segments[1]}  {rest}";

                case ReviewGroup.AppEngines:
                    return AppEngineName(segments);

                case ReviewGroup.Fields:
                case ReviewGroup.SqlObjects:
                case ReviewGroup.Html:
                case ReviewGroup.PermissionLists:
                case ReviewGroup.Roles:
                    return string.Join("/", segments.Skip(1).SkipLast(1).Append(stem));

                case ReviewGroup.OtherDefinitions:
                    // The group doesn't say the type: the folder does.
                    return string.Join("/", segments.SkipLast(1).Append(stem));

                default:
                    // A .pcode file that isn't a program sync knows: its path below the type's folder.
                    return string.Join("/", (IsTypeFolder(segments[0]) ? segments.Skip(1) : segments).SkipLast(1).Append(stem));
            }
        }

        /// <summary>The SQL action names in sync's file names (<see cref="AppEngineLayout.SqlActionName"/>).</summary>
        private static readonly string[] AeSqlActions = { "SQL", "DoSelect", "DoWhen", "DoWhile", "DoUntil" };

        /// <summary>
        /// As <see cref="AppEngineLayout"/> names the files: <c>AE/program.yaml</c> is the program ("AE");
        /// <c>AE/SECTION[.MKT][.PLATFORM].STEP.Action[.MKT][.PLATFORM].sql</c> an action's SQL ("AE.SECTION.STEP (Action)",
        /// the way <see cref="TextDefinition"/> names it from the database); <c>AE/SECTION[.MKT][.PLATFORM].STEP.pcode</c> a
        /// step's PeopleCode ("AE.SECTION.STEP (PeopleCode)", <see cref="AppEngineLayout.PeopleCodePath"/>); anything else its
        /// path below app_engines/.
        /// </summary>
        private static string AppEngineName(string[] segments)
        {
            string below = string.Join("/", segments.Skip(1));
            if (segments.Length != 3) return below;
            string ae = segments[1], file = segments[2];
            if (file.Equals(AppEngineLayout.ProgramFileName, StringComparison.OrdinalIgnoreCase)) return ae;
            if (file.EndsWith(".pcode", StringComparison.OrdinalIgnoreCase))
            {
                // The section, its market and platform if any, then the step: the step is last.
                var parts = WithoutExtension(file).Split('.');
                return parts.Length >= 2 ? $"{ae}.{parts[0]}.{parts[^1]} (PeopleCode)" : below;
            }
            if (file.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                var parts = WithoutExtension(file).Split('.');
                // The action after the section and step: the section's own suffixes are a market and a platform, never an action.
                for (int i = 2; i < parts.Length; i++)
                {
                    string? action = AeSqlActions.FirstOrDefault(a => a.Equals(parts[i], StringComparison.OrdinalIgnoreCase));
                    if (action != null) return $"{ae}.{parts[0]}.{parts[i - 1]} ({action})";
                }
            }
            return below;
        }

        private static bool IsTypeFolder(string folder) => folder.ToLowerInvariant() is "app_packages" or "records" or "components" or "pages"
            or "menus" or "app_engines" or "component_interfaces" or "messages" or "peoplecode";

        private static string WithoutExtension(string file)
        {
            int dot = file.LastIndexOf('.');
            return dot > 0 ? file[..dot] : file;
        }

        /// <summary>The kind of status <paramref name="item"/> has: what its row is coloured by and counted as.</summary>
        public static string StatusKind(ReviewItem item)
        {
            if (item.Status == ReviewStatus.Applied) return InEditor;
            if (item.Status == ReviewStatus.Done) return Other;
            if (item.IsToRead) return ToRead;
            return item.Submission switch
            {
                // On Submission, not on Hold: a hold is stamped on a file that changed since it was submitted too.
                Submission.Held => Fixing,
                Submission.Returned => Returned,
                Submission.NotSubmitted or Submission.ChangedSinceSubmit => Working,
                _ when item.PlanStale && item.WaitsOnUnsubmitted == null && item.Readiness is Readiness.Ready or Readiness.ReadyWithWarnings => Waiting,
                _ when item.WaitsOnUnsubmitted != null && item.Readiness is not (Readiness.Review or Readiness.Manual) => Waiting,
                _ => item.Readiness switch
                {
                    Readiness.Ready => Ready,
                    Readiness.ReadyWithWarnings => Warning,
                    Readiness.Waiting => Waiting,
                    _ => Other,
                },
            };
        }

        /// <summary>
        /// What Apply All Ready takes (and counts on its button): every change that can be applied and isn't in the editor
        /// yet, except one the developer is fixing (<see cref="Submission.Held"/>: applied on its own, with Apply on its
        /// row) and a cycle that has one (<see cref="ApplyOrder.HeldOut"/>). The summary counts a held one as yours to fix.
        /// </summary>
        public static List<ReviewItem> ApplyAllReady(IEnumerable<ReviewItem> items)
        {
            var list = items as IReadOnlyList<ReviewItem> ?? items.ToList();
            var heldOut = ApplyOrder.HeldOut(list);
            return list.Where(i => i.CanApply && i.Status == ReviewStatus.Pending && !heldOut.Contains(i.Path)).ToList();
        }

        /// <summary>The counts by kind, in the order they're shown: (ready, waiting, working, fixing, in editor, applied, to read).</summary>
        private static int[] Count(IReadOnlyCollection<string> kinds) => new[]
        {
            kinds.Count(k => k is Ready or Warning),
            kinds.Count(k => k == Waiting),
            kinds.Count(k => k is Working or Returned),
            kinds.Count(k => k == Fixing),
            kinds.Count(k => k == InEditor),
            kinds.Count(k => k == Applied),
            kinds.Count(k => k == ToRead),
        };

        private static string Counted(string lead, IReadOnlyCollection<string> kinds, string[] labels)
        {
            var text = new StringBuilder(lead);
            var counts = Count(kinds);
            for (int i = 0; i < counts.Length; i++)
                if (counts[i] > 0) text.Append(Separator).Append(counts[i]).Append(' ').Append(labels[i]);
            return text.ToString();
        }

        /// <summary>
        /// "App Classes · 24 · 6 ready · 3 waiting · 14 working · 1 applied": the group's title, how many rows it has, then
        /// each kind's count (a zero is left out; warnings count as ready, sent back as working).
        /// </summary>
        public static string GroupHeader(ReviewGroup g, IEnumerable<string> statusKinds)
        {
            var kinds = statusKinds.ToList();
            return Counted($"{GroupTitle(g)}{Separator}{kinds.Count}", kinds,
                new[] { "ready", "waiting", "working", "fixing", "in editor", "applied", "to read" });
        }

        /// <summary>"50 changes · 14 ready to apply · 5 waiting · 29 the agent is still working on · 2 applied" (zero parts left out).</summary>
        public static string Summary(IEnumerable<string> statusKinds)
        {
            var kinds = statusKinds.ToList();
            if (kinds.Count == 0) return "No changes to review. The agent's changes show up here as it makes them.";
            return Counted($"{kinds.Count} change{(kinds.Count == 1 ? "" : "s")}", kinds,
                new[] { "ready to apply", "waiting", "the agent is still working on", "yours to fix", "in the editor, unsaved", "applied", "to read" });
        }

        /// <summary>
        /// A list for a confirmation: a "\n  - entry" line for each of the first <paramref name="most"/> entries, then
        /// "\n  …and N more" for the rest. Empty for none.
        /// </summary>
        public static string Bullets(IReadOnlyCollection<string> entries, int most = 12)
        {
            var text = new StringBuilder();
            foreach (string entry in entries.Take(most)) text.Append("\n  - ").Append(entry);
            if (entries.Count > most) text.Append("\n  …and ").Append(entries.Count - most).Append(" more");
            return text.ToString();
        }

        /// <summary>
        /// The changed objects as plain text: a block per group (in display order, a blank line between), its title, then
        /// a "  new|changed|deleted  Name" line per row in the order given. Empty for no rows.
        /// </summary>
        public static string CopyList(IEnumerable<(ReviewGroup Group, string Name, FileChange Change)> rows)
        {
            var text = new StringBuilder();
            foreach (var group in rows.GroupBy(r => r.Group).OrderBy(g => g.Key))
            {
                if (text.Length > 0) text.Append("\r\n");
                text.Append(GroupTitle(group.Key)).Append("\r\n");
                foreach (var row in group)
                    text.Append("  ").Append(row.Change switch { FileChange.Added => "new", FileChange.Deleted => "deleted", _ => "changed" })
                        .Append("  ").Append(row.Name).Append("\r\n");
            }
            return text.ToString();
        }
    }
}
