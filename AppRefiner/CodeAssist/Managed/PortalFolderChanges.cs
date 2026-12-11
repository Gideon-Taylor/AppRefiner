using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Data;
using System.Text;
using static AppRefiner.CodeAssist.Managed.ContentReferenceChanges;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Portal registry folders from <c>portal_registry/&lt;PORTAL&gt;/&lt;FOLDER&gt;/.../&lt;FOLDER&gt;/_folder.yaml</c> (PortalRegStructDefn,
    /// <c>Key(98, portal, 100, "F", 101, name)</c>): create (under an existing folder, or one the agent's own <c>_folder.yaml</c>
    /// creates: it waits for that file), delete (only once nothing is left in the folder: children the agent deletes or moves
    /// out are waited for, others refuse it), and changes to the label, description, sequence, public, hidden, security
    /// (<c>Permission</c> rows) and attributes, with the content reference rules (<see cref="ContentReferenceChanges"/>).
    /// A folder doesn't move: its directory holds its children's files, so a parent change is refused. The root folder isn't
    /// changed. Like a content reference, the save commits the open transaction (probed on EP92U058, 2026-12-11), so each
    /// program runs its checks before its one save and reads back after it.
    /// </summary>
    public sealed class PortalFolderChanges : IManagedDefinition
    {
        /// <summary>The portal's root folder: folders right under <c>portal_registry/&lt;PORTAL&gt;</c> are its children.</summary>
        public const string RootFolder = "PORTAL_ROOT_OBJECT";

        public string Kind => "portal folder";

        /// <summary>A folder save commits the open transaction (as a content reference's does).</summary>
        public bool SelfCommits => true;

        public bool Owns(string path) => Parse(path) != null;

        public LiveProjectItem? ItemFor(string path) => Parse(path) is { } p ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.PortalRegistry,
            ObjectTypeName = "Portal Registry Entry",
            Keys = new List<LiveProjectKey>
            {
                new((int)Database.PSCLASSID.PORTALDEFINITIONNAME, p.Portal),
                new((int)Database.PSCLASSID.PORTALREFTYPE, "F"),
                new((int)Database.PSCLASSID.PORTALOBJNAME, p.Name),
            },
        } : null;

        /// <summary>The file of folder <paramref name="folder"/> whose parent chain below the root folder is <paramref name="parents"/> (as <see cref="PortalRegistryLayout"/>).</summary>
        public static string PathFor(string portal, IReadOnlyList<string> parents, string folder)
        {
            var segments = new List<string> { Root, portal };
            segments.AddRange(parents);
            segments.Add(folder);
            segments.Add(PortalRegistryLayout.FolderFileName);
            return SyncPaths.Relative(segments.ToArray());
        }

        /// <summary>The <c>_folder.yaml</c> of the folder whose directory holds <paramref name="path"/> (a content reference or a child folder's directory).</summary>
        public static string FileIn(string path)
        {
            string p = path.Replace('\\', '/');
            int slash = p.LastIndexOf('/');
            return (slash < 0 ? "" : p[..(slash + 1)]) + PortalRegistryLayout.FolderFileName;
        }

        /// <summary>Portal, parent folders below the root, and the folder's name (upper case) of a <c>_folder.yaml</c>, else null.</summary>
        public static (string Portal, List<string> Parents, string Name)? Parse(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            if (parts.Length < 4 || !parts[0].Equals(Root, StringComparison.OrdinalIgnoreCase)
                || !parts[^1].Equals(PortalRegistryLayout.FolderFileName, StringComparison.OrdinalIgnoreCase)) return null;
            if (parts.Skip(1).Take(parts.Length - 2).Any(f => f.Trim().Length == 0)) return null;
            return (parts[1].Trim().ToUpperInvariant(), parts.Skip(2).Take(parts.Length - 4).Select(f => f.Trim().ToUpperInvariant()).ToList(),
                parts[^2].Trim().ToUpperInvariant());
        }

        public ManagedPlan Plan(ManagedContext context)
        {
            var parsed = Parse(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a portal folder file.");
            var (portal, parents, name) = parsed;
            string display = $"{portal}/{name}";
            var plan = new ManagedPlan(this, display, context.Action);
            foreach (var (what, value) in new[] { ("Portal", portal), ("Folder", name) }.Concat(parents.Select(f => ("Folder", f))))
                if (BadName(value)) return ManagedPlan.Refused(this, display, context.Action, $"{what} name {value} may only use A-Z, 0-9 and _.");
            if (!ManagedSql.ParseBoth(plan, context, PortalRegistryLayout.FolderFileName, out PortalFolderDocument? beforeDoc, out PortalFolderDocument? afterDoc)) return plan;
            var dm = context.DataManager;
            var dbRow = EntryRow(dm, portal, "F", name);
            string? dbPath = dbRow == null ? null : PathFor(portal, Chain(dm, portal, ManagedSql.Text(dbRow, "PORTAL_PRNTOBJNAME"), name), name);
            if (dbRow != null && ManagedSql.Text(dbRow, "PORTAL_PRNTOBJNAME").Trim().Length == 0)
                return ManagedPlan.Refused(this, display, context.Action, $"{name} is the portal's root folder; it isn't changed from files. Put {context.Path} back.");

            if (context.Action == ManagedAction.Delete)
            {
                if (dbRow == null) return plan;
                if (!SamePath(dbPath!, context.Path))
                {
                    plan.Warnings.Add($"Folder {display} is now at {dbPath} in the database, not here: nothing is deleted for this file.");
                    return plan;
                }
                if (MovedTo(context, portal, name) is { } moved)
                    return ManagedPlan.Refused(this, display, context.Action,
                        $"Folder {display} moved to {moved}: folders aren't moved from files. Put {context.Path} back (and its directory's files); move its content references one at a time instead.");
                // A file the agent adds (or edits) in the folder's directory would be left without its folder.
                var adding = context.ListFiles(Up(context.Path))
                    .Where(f => !SamePath(f, context.Path) && context.IsChanged(f) && context.ReadFile(f) != null).ToList();
                if (adding.Count > 0)
                    plan.Problems.Add($"Folder {display} is deleted, but your changes add or edit {string.Join(", ", adding.Take(5))}{(adding.Count > 5 ? $" and {adding.Count - 5} more" : "")} in it. " +
                                      "Move those files to another folder's directory, or keep the folder.");
                CheckChildren(plan, context, portal, name);
                if (plan.Problems.Count > 0) return plan;
                plan.Operations.Add($"Delete portal folder {display}");
                if (plan.Waiting.Count > 0) return plan;
                plan.AfterApply = $"If {display} is in the App Designer project, remove it from the project there.";
                plan.Program = DeleteProgram(portal, name);
                return plan;
            }

            bool isNew = context.Action == ManagedAction.Create;
            if (isNew && dbRow != null)
            {
                if (SamePath(dbPath!, context.Path))
                    return ManagedPlan.Refused(this, display, context.Action, $"Folder {display} already exists. Get it (it syncs to {dbPath}) and edit that instead.");
                if (context.IsChanged(dbPath!) && context.ReadFile(dbPath!) == null)
                    return ManagedPlan.Refused(this, display, context.Action,
                        $"Folder {display} is at {dbPath}: folders aren't moved from files. Put {dbPath} back (and its directory's files); move its content references one at a time instead.");
                return ManagedPlan.Refused(this, display, context.Action, $"Folder {display} already exists, at {dbPath}. Edit that file, or give the new folder another name.");
            }
            if (!isNew)
            {
                if (dbRow == null)
                    return ManagedPlan.Refused(this, display, context.Action, $"Folder {display} isn't in the database (deleted since the sync?). Re-sync it.");
                if (!SamePath(dbPath!, context.Path))
                    return ManagedPlan.Refused(this, display, context.Action, $"Folder {display} is at {dbPath} in the database now (moved since the sync?). Re-sync it.");
            }
            var old = beforeDoc?.AsEntry() ?? new ContentReferenceDocument();
            var oldFolder = beforeDoc ?? new PortalFolderDocument();
            var after = afterDoc!.AsEntry();

            // Name, portal, parent folder.
            if (afterDoc.Folder.Trim().Length > 0 && !Same(afterDoc.Folder, name))
                plan.Problems.Add($"folder: is {afterDoc.Folder} but the file is {context.Path}. Make them the same.");
            if (!string.IsNullOrWhiteSpace(after.Portal) && !Same(after.Portal, portal))
                plan.Problems.Add($"portal: is {after.Portal} but the file is under {Root}/{portal}. Make them the same.");
            if (name.Length > MaxName) plan.Problems.Add($"Folder name {name} is {name.Length} characters; at most {MaxName}.");
            string parent = parents.Count > 0 ? parents[^1] : RootFolder;
            DataRow? parentRow = null;
            if (isNew)
            {
                if (!string.IsNullOrWhiteSpace(after.Parent) && !Same(after.Parent, parent))
                    plan.Problems.Add($"parent: is {U(after.Parent)} but the file is in folder {parent}'s directory. Put the folder's directory in its parent's, or fix parent:.");
                else if (EntryRow(dm, portal, "C", name) != null)
                    plan.Problems.Add($"Portal {portal} has a content reference named {name}; give the folder another name.");
                else if ((parentRow = EntryRow(dm, portal, "F", parent)) == null)
                {
                    string parentFile = parents.Count > 0 ? PathFor(portal, parents.Take(parents.Count - 1).ToList(), parent) : "";
                    if (parentFile.Length > 0 && context.IsChanged(parentFile) && context.ReadFile(parentFile) != null)
                        AddWaiting(plan, new ManagedDependency("portal folder", $"{portal}.{parent}", $"Folder {parent} doesn't exist yet: apply {parentFile} first.", parentFile));
                    else if (parentFile.Length == 0)
                        plan.Problems.Add($"Portal {portal} has no {RootFolder} folder: put the folder in an existing folder's directory.");
                    else
                        plan.Problems.Add($"Folder {parent} doesn't exist in portal {portal}. Create it ({parentFile}) in the same changes, or put this folder in an existing folder's directory.");
                }
                else
                {
                    string expected = PathFor(portal, Chain(dm, portal, parent, name), name);
                    if (!SamePath(expected, context.Path))
                        plan.Problems.Add($"Folder {parent}'s directory is {Up(Up(expected))}: put the file there ({expected}).");
                }
            }
            else if (U(after.Parent) != U(old.Parent))
                plan.Problems.Add("parent: folders aren't moved from files (their directory holds their content references). Put parent: back.");
            if (plan.Problems.Count > 0) return plan;

            // Read-only keys.
            if (isNew)
            {
                foreach (var (key, given) in new (string, bool)[]
                         {
                             ("tile", after.Tile != null), ("fluid_mode_code", after.FluidModeCode != null), ("link_to", after.LinkTo != null),
                             ("owner_id", !string.IsNullOrWhiteSpace(after.OwnerId)), ("effective_date", !string.IsNullOrWhiteSpace(after.EffectiveDate)),
                             ("expires", !string.IsNullOrWhiteSpace(after.Expires)), ("template_name", !string.IsNullOrWhiteSpace(after.TemplateName)),
                             ("usage", !string.IsNullOrWhiteSpace(afterDoc.Usage)), ("security: cascade", after.Security?.Cascade == true),
                         })
                    if (given) plan.Warnings.Add($"{key} isn't applied to a new folder.");
            }
            else
            {
                ReadOnly(plan, "tile", old.Tile, after.Tile);
                ReadOnly(plan, "fluid_mode_code", old.FluidModeCode, after.FluidModeCode);
                ReadOnly(plan, "link_to", old.LinkTo, after.LinkTo);
                ReadOnly(plan, "owner_id", N(old.OwnerId), N(after.OwnerId));
                ReadOnly(plan, "effective_date", N(old.EffectiveDate), N(after.EffectiveDate));
                ReadOnly(plan, "expires", N(old.Expires), N(after.Expires));
                ReadOnly(plan, "product", N(old.Product), N(after.Product));
                ReadOnly(plan, "template_name", N(old.TemplateName), N(after.TemplateName));
                ReadOnly(plan, "usage", N(oldFolder.Usage), N(afterDoc.Usage));
                // Cascade is per row; the file shows one flag (any row). With no rows left there's nothing to cascade.
                if (Perms(after, null).Count > 0) ReadOnly(plan, "security: cascade", old.Security?.Cascade, after.Security?.Cascade);
            }

            // Plain keys.
            string label = ManagedSql.Normalize(after.Label), description = ManagedSql.Normalize(after.Description);
            ManagedSql.CheckLength(plan, "label", after.Label, MaxLabel);
            ManagedSql.CheckLength(plan, "description", after.Description, MaxDescription);
            if (label.Length == 0) plan.Problems.Add(isNew ? "label: a new folder needs a label." : "label: can't be blank. Give it a label.");
            bool labelChanged = isNew || label != ManagedSql.Normalize(old.Label);
            bool descriptionChanged = isNew || description != ManagedSql.Normalize(old.Description);
            if (isNew && description.Length == 0) description = label;
            bool seqChanged = !isNew && after.Sequence != null && after.Sequence != old.Sequence;
            int? seq = isNew ? after.Sequence ?? NextSequence(dm, portal, parent) : seqChanged ? after.Sequence : null;
            bool isPublic = after.Public == true, publicChanged = isNew || isPublic != (old.Public == true);
            if (!isNew && publicChanged && OddPublic(dbRow!) is { } code) plan.Problems.Add(OddPublicProblem(code));

            // Security: a folder nobody is given isn't shown to its content's users (seen only as VP1, an administrator, who sees it anyway).
            var oldPerms = Perms(old, null);
            var newPerms = Perms(after, plan.Problems);
            var addPerms = newPerms.Where(p => !oldPerms.Any(o => o.Key == p.Key)).ToList();
            var removePerms = oldPerms.Where(o => !newPerms.Any(p => p.Key == o.Key)).ToList();
            if (newPerms.Count == 0 && !isPublic && (isNew || publicChanged || removePerms.Count > 0))
                plan.Problems.Add("security: give at least one permission list or role (permission_lists: / roles:), or public: true: navigation shows a folder only to " +
                                  "users it gives access to. Give it the permission lists of the content references in it.");
            foreach (var p in addPerms) RequirePerm(plan, context, p);
            if (!isNew && old.Security?.Cascade == true && addPerms.Count + removePerms.Count > 0)
                plan.Warnings.Add($"security: this folder's security cascades (IsCascade) to what's in it. {string.Join(", ", addPerms.Select(p => p.Display).Concat(removePerms.Select(p => p.Display)))} " +
                                  "changes without cascade: added rows don't cascade and removed rows stop cascading. Check the security of what's in it.");

            // Attributes, with hidden as the PORTAL_HIDE_FROM_NAV system attribute.
            var oldAttrs = Attrs(old, null);
            var newAttrs = Attrs(after, plan.Problems);
            bool oldHidden = Hidden(oldAttrs), newHidden = Hidden(newAttrs);
            var sysNames = isNew ? new HashSet<string>() : AttrNames(dm, "PSPRSMSYSATTRVL", portal, name, "F");
            var userNames = isNew ? new HashSet<string>() : AttrNames(dm, "PSPRSMATTRVAL", portal, name, "F");
            bool IsSystem(string attr) => sysNames.Contains(attr) || !userNames.Contains(attr) &&
                (attr == HideAttribute || ManagedSql.Exists(dm, "PSPRSMSYSATTR", new[] { "PORTAL_ATTR_NAM" }, attr));
            var removeAttrs = new List<Attr>();
            var addAttrs = new List<Attr>();
            foreach (var (key, (value, attrLabel)) in oldAttrs)
                if (!newAttrs.TryGetValue(key, out var now) || now.Value != value || now.Label != attrLabel)
                    removeAttrs.Add(new Attr(key, value, attrLabel, IsSystem(key)));
            foreach (var (key, (value, attrLabel)) in newAttrs)
                if (!oldAttrs.TryGetValue(key, out var was) || was.Value != value || was.Label != attrLabel)
                    addAttrs.Add(new Attr(key, value, attrLabel, IsSystem(key)));
            foreach (var a in addAttrs.Where(a => BadName(a.Name)))
                plan.Problems.Add($"attributes: name {a.Name} may only use A-Z, 0-9 and _.");
            removeAttrs = removeAttrs.Where(a => sysNames.Contains(a.Name) || userNames.Contains(a.Name)).ToList();
            if (plan.Problems.Count > 0) return plan;

            bool anything = isNew || labelChanged || descriptionChanged || seqChanged || publicChanged
                            || addPerms.Count + removePerms.Count + addAttrs.Count + removeAttrs.Count > 0;
            if (!anything) return plan;

            string product = ManagedSql.Normalize(after.Product).ToUpperInvariant();
            if (isNew && product.Length == 0) product = parentRow == null ? "" : ManagedSql.Text(parentRow, "PORTAL_PRODUCT").Trim().ToUpperInvariant();
            if (isNew && product.Length == 0) product = "PT";
            if (isNew && (product.Length > 10 || BadName(product))) plan.Problems.Add($"product: {product} isn't a product code (A-Z, 0-9 and _, at most 10 characters).");
            if (plan.Problems.Count > 0) return plan;
            // Navigation reaches it only through the folders above it: they must give its lists too (or be public).
            if (!isPublic && (isNew || addPerms.Count > 0))
                CheckChainSecurity(plan, context, portal, parents, isNew ? newPerms : addPerms, $"folder {name}");

            if (isNew) plan.Operations.Add($"Create portal folder {display} in folder {parent} (product {product})");
            if (labelChanged) plan.Operations.Add($"Label: {label}");
            if (descriptionChanged && !isNew) plan.Operations.Add($"Description: {(description.Length > 0 ? description : "(blank)")}");
            if (seqChanged || isNew && after.Sequence != null) plan.Operations.Add($"Sequence: {seq}");
            if (publicChanged && !isNew || isNew && isPublic) plan.Operations.Add($"Public: {(isPublic ? "yes" : "no")}");
            if (oldHidden != newHidden || isNew && newHidden) plan.Operations.Add($"Hidden from navigation: {(newHidden ? "yes" : "no")}");
            foreach (var p in addPerms) plan.Operations.Add($"Security: add {p.Display}");
            foreach (var p in removePerms) plan.Operations.Add($"Security: remove {p.Display}");
            foreach (var a in removeAttrs.Where(a => a.Name != HideAttribute && !addAttrs.Any(n => n.Name == a.Name))) plan.Operations.Add($"Remove attribute {a.Name}");
            foreach (var a in addAttrs.Where(a => a.Name != HideAttribute)) plan.Operations.Add($"Attribute {a.Name}: {Short(a.Value)}");
            if (plan.Waiting.Count > 0) return plan;

            plan.Program = SaveProgram(new FolderChange(isNew, portal, name, isNew ? parent : null, labelChanged ? label : null,
                descriptionChanged ? description : null, seq, publicChanged ? isPublic : null, isNew ? product : null,
                addPerms, removePerms, removeAttrs, addAttrs, oldHidden != newHidden || isNew ? !newHidden : null));
            return plan;
        }

        /// <summary>What a save program sets; null = unchanged.</summary>
        private sealed record FolderChange(bool IsNew, string Portal, string Name, string? Parent, string? Label, string? Description, int? Sequence,
            bool? Public, string? Product, List<Perm> AddPerms, List<Perm> RemovePerms, List<Attr> RemoveAttrs, List<Attr> AddAttrs, bool? Visible);

        // ------------------------------------------------------------------ checks

        /// <summary>
        /// PORTAL_ISPUBLIC when it's neither 0 nor 1 (2 on most delivered entries: 1,646 EMPLOYEE folders and 12,236 content
        /// references; no translate values on EP92U058), else null. The file's <c>public</c> can't say it, so it isn't changed.
        /// </summary>
        internal static string? OddPublic(DataRow row) => ManagedSql.Text(row, "PORTAL_ISPUBLIC").Trim() is var code && code.Length > 0 && code != "0" && code != "1" ? code : null;

        internal static string OddPublicProblem(string code) =>
            $"public: PORTAL_ISPUBLIC is {code} here (not 0 or 1; 2 is what most delivered entries have), so public: isn't changed from files. Put it back; change it in PIA if needed.";

        /// <summary>Whether PORTAL_ISPUBLIC marks the entry public (1, or the public bit of an odd value).</summary>
        private static bool IsPublicCode(DataRow row) => int.TryParse(ManagedSql.Text(row, "PORTAL_ISPUBLIC").Trim(), out int v) && (v & 1) == 1;

        /// <summary>
        /// Warns, per folder of <paramref name="folders"/> (the chain below the root, from the top down to the entry's parent), for the
        /// lists and roles of <paramref name="perms"/> that folder neither gives nor makes moot by being public: navigation reaches the
        /// entry only through every folder above it. The agent's changed <c>_folder.yaml</c> counts over the database; a folder being
        /// deleted or not found is left to its own plan.
        /// </summary>
        internal static void CheckChainSecurity(ManagedPlan plan, ManagedContext context, string portal, IReadOnlyList<string> folders,
            IReadOnlyList<Perm> perms, string what)
        {
            if (perms.Count == 0) return;
            var dm = context.DataManager;
            for (int i = folders.Count - 1; i >= 0; i--)
            {
                string folder = folders[i];
                string file = PathFor(portal, folders.Take(i).ToList(), folder);
                bool isPublic;
                HashSet<string> keys;
                if (context.IsChanged(file))
                {
                    if (context.ReadFile(file) is not { } yaml || !ManagedSql.TryParse(yaml, out PortalFolderDocument? doc, out _)) continue;
                    var entry = doc!.AsEntry();
                    isPublic = entry.Public == true;
                    keys = Perms(entry, null).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    var row = EntryRow(dm, portal, "F", folder);
                    if (row == null) continue;
                    isPublic = IsPublicCode(row);
                    keys = ManagedSql.Rows(dm, "PSPRSMPERM", new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" }, new[] { portal, "F", folder }, 2000)
                        .Select(r => $"{ManagedSql.Text(r, "PORTAL_PERMTYPE").Trim()}.{ManagedSql.Text(r, "PORTAL_PERMNAME").Trim()}").ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
                if (isPublic) continue;
                var missing = perms.Where(p => !keys.Contains(p.Key)).Select(p => p.Display).ToList();
                if (missing.Count > 0)
                    plan.Warnings.Add($"Folder {folder} doesn't give {string.Join(", ", missing)}: users who reach {what} only through {(missing.Count == 1 ? "it" : "them")} " +
                                      $"won't see it in navigation. Add {(missing.Count == 1 ? "it" : "them")} to {file} (security:), or make that folder public.");
            }
        }

        /// <summary>The directory a project path is in.</summary>
        private static string Up(string path)
        {
            int slash = path.LastIndexOf('/');
            return slash < 0 ? "" : path[..slash];
        }

        /// <summary>Another changed, present <c>_folder.yaml</c> of the same folder name in the portal (where a moved directory went), or null.</summary>
        private static string? MovedTo(ManagedContext context, string portal, string name)
        {
            string suffix = "/" + name + "/" + PortalRegistryLayout.FolderFileName;
            return context.ListFiles(SyncPaths.Relative(Root, portal))
                .FirstOrDefault(f => f.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && !SamePath(f, context.Path)
                                     && context.IsChanged(f) && context.ReadFile(f) != null);
        }

        /// <summary>
        /// Every folder and content reference still in the folder: one the agent deletes (or moves out: a content reference's
        /// file added in another folder) waits for that file; any other refuses the delete.
        /// </summary>
        private static void CheckChildren(ManagedPlan plan, ManagedContext context, string portal, string name)
        {
            var dm = context.DataManager;
            var children = ManagedSql.Rows(dm, "PSPRSMDEFN", new[] { "PORTAL_NAME", "PORTAL_PRNTOBJNAME" }, new[] { portal, name }, 2000);
            if (children.Count == 0) return;
            var chain = Chain(dm, portal, name, "");
            var crefFiles = context.ListFiles(SyncPaths.Relative(Root, portal));
            var blocking = new List<string>();
            foreach (var row in children)
            {
                string child = ManagedSql.Text(row, "PORTAL_OBJNAME").Trim().ToUpperInvariant();
                bool isFolder = ManagedSql.Text(row, "PORTAL_REFTYPE").Trim() == "F";
                string childPath = isFolder ? PathFor(portal, chain, child) : ContentReferenceChanges.PathFor(portal, chain, child);
                if (!(context.IsChanged(childPath) && context.ReadFile(childPath) == null))
                {
                    blocking.Add($"{(isFolder ? "folder" : "content reference")} {child}");
                    continue;
                }
                // A content reference moved to another folder: the added file applies the move.
                string fileName = "/" + child + ".yaml";
                string? movedTo = isFolder ? null : crefFiles.FirstOrDefault(f => f.EndsWith(fileName, StringComparison.OrdinalIgnoreCase)
                    && !SamePath(f, childPath) && context.IsChanged(f) && context.ReadFile(f) != null);
                string by = movedTo ?? childPath;
                AddWaiting(plan, new ManagedDependency(isFolder ? "portal folder" : "content reference", $"{portal}.{child}",
                    $"{(isFolder ? "Folder" : "Content reference")} {child} is still in folder {name}: apply {by} first.", by));
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"Folder {portal}/{name} still holds {string.Join(", ", blocking.Take(10))}{(blocking.Count > 10 ? $" and {blocking.Count - 10} more" : "")}. " +
                                  "Delete them (or move the content references to another folder) in the same changes, or keep the folder.");
        }

        // ------------------------------------------------------------------ programs

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string Key(string portal, string name) => $"create %metadata:Key(98, {S(portal)}, 100, \"F\", 101, {S(name)})";

        /// <summary>Row counts for the checks and the read-back.</summary>
        private const string Functions =
            // PSPRSMDEFN rows for the folder plus an extra condition: with &val, &extra uses :3 for it.
            "Function ArFolderCount(&portal As string, &name As string, &extra As string, &val As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   If All(&val) Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'F' AND PORTAL_OBJNAME = :2\" | &extra, &portal, &name, &val, &n);\n" +
            "   Else\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'F' AND PORTAL_OBJNAME = :2\" | &extra, &portal, &name, &n);\n" +
            "   End-If;\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArFolderChildren(&portal As string, &name As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_PRNTOBJNAME = :2\", &portal, &name, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArFolderPermCount(&portal As string, &name As string, &perm As string, &ptype As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM PSPRSMPERM WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'F' AND PORTAL_OBJNAME = :2 AND PORTAL_PERMNAME = :3 AND PORTAL_PERMTYPE = :4\", &portal, &name, &perm, &ptype, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArFolderAttrCount(&table As string, &portal As string, &name As string, &attr As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM \" | &table | \" WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'F' AND PORTAL_OBJNAME = :2 AND PORTAL_ATTR_NAM = :3\", &portal, &name, &attr, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArFolderAttrValue(&table As string, &portal As string, &name As string, &attr As string) Returns string\n" +
            "   Local string &v;\n" +
            "   SQLExec(\"SELECT PORTAL_ATTR_VAL FROM \" | &table | \" WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'F' AND PORTAL_OBJNAME = :2 AND PORTAL_ATTR_NAM = :3\", &portal, &name, &attr, &v);\n" +
            "   Return RTrim(&v);\n" +
            "End-Function;\n\n";

        private static string SaveProgram(FolderChange c)
        {
            string P = S(c.Portal), N = S(c.Name), display = $"{c.Portal}/{c.Name}";
            var f = new StringBuilder(Functions);
            f.Append("Function ArSaveFolder() Returns string\n");
            f.Append("   Local %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager &m = create %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager();\n");
            f.Append("   Local %metadata:PortalRegStructDefn:PortalRegStructDefn &d;\n");
            f.Append("   Local object &row, &val;\n   Local integer &i;\n   Local integer &found = 0;\n   Local string &key;\n   Local boolean &saved = False;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            // Every check comes before the save: it commits, and the manager's errors are popups.
            f.Append(c.IsNew
                ? $"      If ArFolderCount({P}, {N}, \"\", \"\") > 0 Then\n         Return \"ERR: folder {display} already exists (nothing was saved)\";\n      End-If;\n" +
                  $"      If SecCount2(\"PSPRSMDEFN\", \"PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2\", {P}, {N}) > 0 Then\n" +
                  $"         Return \"ERR: portal {c.Portal} has a content reference named {c.Name} (nothing was saved)\";\n      End-If;\n"
                : $"      If ArFolderCount({P}, {N}, \"\", \"\") = 0 Then\n         Return \"ERR: folder {display} isn't in PSPRSMDEFN (nothing was saved)\";\n      End-If;\n");
            if (c.Parent != null)
                f.Append($"      If ArFolderCount({P}, {S(c.Parent)}, \"\", \"\") = 0 Then\n         Return \"ERR: folder {c.Parent} isn't in portal {c.Portal} (nothing was saved)\";\n      End-If;\n");
            foreach (var p in c.AddPerms)
                f.Append(p.Type == "R"
                    ? $"      If SecCount1(\"PSROLEDEFN\", \"ROLENAME = :1\", {S(p.Name)}) = 0 Then\n         Return \"ERR: role {p.Name.Replace("\"", "")} doesn't exist (nothing was saved)\";\n      End-If;\n"
                    : $"      If SecCount1(\"PSCLASSDEFN\", \"CLASSID = :1\", {S(p.Name)}) = 0 Then\n         Return \"ERR: permission list {p.Name.Replace("\"", "")} doesn't exist (nothing was saved)\";\n      End-If;\n");

            if (c.IsNew)
            {
                // The set the probe's folder saved and showed in PIA with (no content reference fields: a folder has no target).
                f.Append("      &d = &m.CreateDefn();\n");
                f.Append($"      SecSet(&d, \"PortalName\", {P});\n");
                f.Append("      SecSet(&d, \"RefType\", \"F\");\n");
                f.Append($"      SecSet(&d, \"ObjName\", {N});\n");
                f.Append("      SecSet(&d, \"LanguageCd\", \"ENG\");\n");
                f.Append($"      SecSet(&d, \"PrntObjName\", {S(c.Parent!)});\n");
                f.Append($"      SecSet(&d, \"SeqNum\", {c.Sequence ?? 1});\n");
                f.Append($"      SecSet(&d, \"LabelName\", {S(c.Label!)});\n");
                f.Append($"      SecSet(&d, \"Descr\", {S(c.Description ?? c.Label!)});\n");
                f.Append("      SecSet(&d, \"EffectiveDate\", %Date);\n");
                f.Append("      SecSet(&d, \"CreationDate\", %Date);\n");
                f.Append("      SecSet(&d, \"OperID\", %OperatorId);\n");
                f.Append($"      SecSet(&d, \"Product\", {S(c.Product!)});\n");
                f.Append($"      SecSet(&d, \"IsPublic\", {(c.Public == true ? 1 : 0)});\n");
                f.Append($"      SecSet(&d, \"IsVisible\", {((c.Visible ?? true) ? "True" : "False")});\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate({Key(c.Portal, c.Name)});\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (folder {display}) returned nothing (nothing was saved)\";\n      End-If;\n");
                if (c.Label != null) f.Append($"      SecSet(&d, \"LabelName\", {S(c.Label)});\n");
                if (c.Description != null) f.Append($"      SecSet(&d, \"Descr\", {S(c.Description)});\n");
                if (c.Sequence != null) f.Append($"      SecSet(&d, \"SeqNum\", {c.Sequence});\n");
                if (c.Public != null) f.Append($"      SecSet(&d, \"IsPublic\", {(c.Public.Value ? 1 : 0)});\n");
                if (c.Visible != null) f.Append($"      SecSet(&d, \"IsVisible\", {(c.Visible.Value ? "True" : "False")});\n");
            }
            AppendRows(f, c.AddPerms, c.RemovePerms, c.RemoveAttrs, c.AddAttrs);
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr | \" (nothing was saved)\";\n      End-If;\n");
            // The one save. It commits the open transaction.
            f.Append(c.IsNew
                ? $"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (folder {display}) returned False\";\n      End-If;\n"
                : $"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (folder {display}) returned False\";\n      End-If;\n");
            f.Append("      &saved = True;\n");

            // Read-back (the save already committed: a mismatch says so). Blank text is stored as one space.
            const string Saved = ManagedApplier.SavedMarker;
            void DefnIs(string column, string? value)
            {
                if (value == null) return;
                f.Append(value.Length == 0
                    ? $"      If ArFolderCount({P}, {N}, \" AND {column} = ' '\", \"\") = 0 Then\n"
                    : $"      If ArFolderCount({P}, {N}, \" AND {column} = :3\", {S(value)}) = 0 Then\n");
                f.Append($"         Return \"ERR: {Saved} PSPRSMDEFN.{column} isn't what was written\";\n      End-If;\n");
            }
            void DefnNumber(string column, int? value)
            {
                if (value == null) return;
                f.Append($"      If ArFolderCount({P}, {N}, \" AND {column} = {value}\", \"\") = 0 Then\n" +
                         $"         Return \"ERR: {Saved} PSPRSMDEFN.{column} isn't {value}\";\n      End-If;\n");
            }
            f.Append($"      If ArFolderCount({P}, {N}, \"\", \"\") = 0 Then\n         Return \"ERR: {Saved} folder {display} isn't in PSPRSMDEFN after the save\";\n      End-If;\n");
            DefnIs("PORTAL_PRNTOBJNAME", c.Parent);
            DefnIs("PORTAL_LABEL", c.Label);
            DefnIs("DESCR254", c.IsNew ? c.Description ?? c.Label : c.Description);
            DefnNumber("PORTAL_SEQ_NUM", c.Sequence);
            DefnNumber("PORTAL_ISPUBLIC", c.Public == null ? null : c.Public.Value ? 1 : 0);
            foreach (var p in c.AddPerms)
                f.Append($"      If ArFolderPermCount({P}, {N}, {S(p.Name)}, {S(p.Type)}) = 0 Then\n         Return \"ERR: {Saved} PSPRSMPERM has no row for {p.Display.Replace("\"", "")}\";\n      End-If;\n");
            foreach (var p in c.RemovePerms)
                f.Append($"      If ArFolderPermCount({P}, {N}, {S(p.Name)}, {S(p.Type)}) > 0 Then\n         Return \"ERR: {Saved} PSPRSMPERM still has {p.Display.Replace("\"", "")}\";\n      End-If;\n");
            foreach (var a in c.RemoveAttrs.Where(r => !c.AddAttrs.Any(n => n.Name == r.Name)))
                f.Append($"      If ArFolderAttrCount(\"{a.Table}\", {P}, {N}, {S(a.Name)}) > 0 Then\n         Return \"ERR: {Saved} {a.Table} still has \" | {S(a.Name)};\n      End-If;\n");
            foreach (var a in c.AddAttrs)
                f.Append($"      If ArFolderAttrValue(\"{a.Table}\", {P}, {N}, {S(a.Name)}) <> RTrim({S(a.Value)}) Then\n         Return \"ERR: {Saved} {a.Table}.\" | {S(a.Name)} | \" isn't what was written\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved portal folder {display}\";\n");
            f.Append(SavedCatch);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(c.IsNew ? "create" : "update")} portal folder {display}", "ArSaveFolder()");
            return MetadataTemplates.BuildProgram(new[] { "PortalRegStructDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        private static string DeleteProgram(string portal, string name)
        {
            string P = S(portal), N = S(name), display = $"{portal}/{name}";
            var f = new StringBuilder(Functions);
            f.Append("Function ArDeleteFolder() Returns string\n");
            f.Append("   Local %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager &m = create %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager();\n");
            f.Append("   Local boolean &saved = False;\n");
            f.Append("   try\n");
            f.Append($"      If ArFolderCount({P}, {N}, \"\", \"\") = 0 Then\n         Return \"ERR: folder {display} isn't in PSPRSMDEFN (nothing was deleted)\";\n      End-If;\n");
            // Checked here too, before anything is destroyed: the folder must be empty.
            f.Append($"      If ArFolderChildren({P}, {N}) > 0 Then\n         Return \"ERR: folder {display} still holds \" | ArFolderChildren({P}, {N}) | \" folders or content references (nothing was deleted)\";\n      End-If;\n");
            f.Append($"      If Not &m.DeleteDefn({Key(portal, name)}) Then\n         Return \"ERR: DeleteDefn (folder {display}) returned False\";\n      End-If;\n");
            f.Append("      &saved = True;\n");
            f.Append($"      If ArFolderCount({P}, {N}, \"\", \"\") > 0 Then\n         Return \"ERR: {ManagedApplier.SavedMarker} folder {display} is still in PSPRSMDEFN\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSPRSMPERM\", \"PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'F' AND PORTAL_OBJNAME = :2\", {P}, {N}) > 0 Then\n" +
                     $"         Return \"ERR: {ManagedApplier.SavedMarker} PSPRSMPERM still has rows for folder {display}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted portal folder {display}\";\n");
            f.Append(SavedCatch);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete portal folder {display}", "ArDeleteFolder()");
            return MetadataTemplates.BuildProgram(new[] { "PortalRegStructDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
