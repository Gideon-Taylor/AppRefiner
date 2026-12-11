using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Data;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// Content references from <c>portal_registry/&lt;PORTAL&gt;/&lt;FOLDER&gt;/.../&lt;CREF&gt;.yaml</c> (PortalRegStructDefn,
    /// <c>Key(98, portal, 100, "C", 101, name)</c>): create (component and iScript targets), delete, and changes to the label,
    /// description, sequence, public, hidden, security (<c>Permission</c> rows), attributes (<c>SysAttr</c> / <c>Attr</c> rows)
    /// and the target (a component, URL type UPGE, <c>c/MENU.COMP.MKT</c>; or an iScript, USCR, <c>s/REC.FIELD.EVENT.FUNCTION</c>,
    /// see <see cref="WebLibraries"/>; one can be switched to the other). URL and other target types stay as they are. A file moved to another folder (deleted in one, added in the other) is one update of
    /// <c>PrntObjName</c>, applied by the added file. The manager's save commits the whole open transaction and its errors
    /// are modal popups (spike, 8.63), so planning checks everything it can, and each program runs its own checks and
    /// lookups before its one save and reads back after it.
    /// </summary>
    public sealed class ContentReferenceChanges : IManagedDefinition
    {
        public const string DefaultMarket = "GBL";

        /// <summary>The system attribute behind "Hide from portal navigation" (IsVisible False on the definition).</summary>
        public const string HideAttribute = "PORTAL_HIDE_FROM_NAV";

        /// <summary>PORTAL_LABEL / DESCR254 lengths (PSDBFIELD, EP92U058).</summary>
        public const int MaxLabel = 30, MaxDescription = 254, MaxName = 30;

        internal const string Root = "portal_registry";

        private static readonly System.Text.RegularExpressions.Regex NamePattern = new("^[A-Z0-9_]+$");

        /// <summary>Names go into generated PeopleCode, SQL and paths: only A-Z, 0-9 and _.</summary>
        internal static bool BadName(string upper) => upper.Length > 0 && !NamePattern.IsMatch(upper);

        public string Kind => "content reference";

        /// <summary>A content reference save commits the open transaction.</summary>
        public bool SelfCommits => true;

        public bool Owns(string path) => Parse(path) != null;

        public LiveProjectItem? ItemFor(string path) => Parse(path) is { } p ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.PortalRegistry,
            ObjectTypeName = "Portal Registry Entry",
            Keys = new List<LiveProjectKey>
            {
                new((int)Database.PSCLASSID.PORTALDEFINITIONNAME, p.Portal),
                new((int)Database.PSCLASSID.PORTALREFTYPE, "C"),
                new((int)Database.PSCLASSID.PORTALOBJNAME, p.Name),
            },
        } : null;

        /// <summary>The file of a content reference whose parent chain below the root folder is <paramref name="folders"/> (as <see cref="PortalRegistryLayout"/>).</summary>
        public static string PathFor(string portal, IReadOnlyList<string> folders, string cref)
        {
            var segments = new List<string> { Root, portal };
            segments.AddRange(folders);
            segments.Add(cref + ".yaml");
            return SyncPaths.Relative(segments.ToArray());
        }

        /// <summary>Portal, folders and object name (upper case) of a content reference file, else null (folders' _folder.yaml aren't this type's).</summary>
        public static (string Portal, List<string> Folders, string Name)? Parse(string path)
        {
            var parts = path.Replace('\\', '/').Split('/');
            if (parts.Length < 3 || !parts[0].Equals(Root, StringComparison.OrdinalIgnoreCase)) return null;
            string file = parts[^1];
            if (!file.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || file.Equals(PortalRegistryLayout.FolderFileName, StringComparison.OrdinalIgnoreCase)) return null;
            string name = file[..^5].Trim().ToUpperInvariant();
            if (name.Length == 0 || parts[1].Trim().Length == 0 || parts.Skip(2).Take(parts.Length - 3).Any(f => f.Trim().Length == 0)) return null;
            return (parts[1].Trim().ToUpperInvariant(), parts.Skip(2).Take(parts.Length - 3).Select(f => f.Trim().ToUpperInvariant()).ToList(), name);
        }

        /// <summary>A permission list (P) or role (R) row of the content reference's security.</summary>
        public sealed record Perm(string Name, string Type)
        {
            public string Key => $"{Type}.{Name}";
            public string Display => $"{(Type == "R" ? "role" : "permission list")} {Name}";
        }

        /// <summary>An attribute row: <see cref="System"/> rows are <c>SysAttr</c> (PSPRSMSYSATTRVL), others <c>Attr</c> (PSPRSMATTRVAL).</summary>
        public sealed record Attr(string Name, string Value, string Label, bool System)
        {
            public string Table => System ? "PSPRSMSYSATTRVL" : "PSPRSMATTRVAL";
        }

        public sealed record Target(string Menu, string Component, string Market)
        {
            public string Url => $"c/{Menu}.{Component}.{Market}";
        }

        /// <summary>PSPRSMDEFN.PORTAL_CREF_URLT of a component and an iScript target.</summary>
        public const string ComponentUrlType = "UPGE", IScriptUrlType = "USCR";

        public ManagedPlan Plan(ManagedContext context)
        {
            var parsed = Parse(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a content reference file.");
            var (portal, folders, name) = parsed;
            string display = $"{portal}/{name}";
            var plan = new ManagedPlan(this, display, context.Action);
            foreach (var (what, value) in new[] { ("Portal", portal), ("Object", name) }.Concat(folders.Select(f => ("Folder", f))))
                if (BadName(value)) return ManagedPlan.Refused(this, display, context.Action, $"{what} name {value} may only use A-Z, 0-9 and _.");
            if (!ManagedSql.ParseBoth(plan, context, Path.GetFileName(context.Path), out ContentReferenceDocument? before, out ContentReferenceDocument? after)) return plan;
            var dm = context.DataManager;
            var dbRow = EntryRow(dm, portal, "C", name);
            string? dbPath = dbRow == null ? null : PathFor(portal, Chain(dm, portal, ManagedSql.Text(dbRow, "PORTAL_PRNTOBJNAME"), name), name);

            if (context.Action == ManagedAction.Delete)
            {
                if (dbRow == null) return plan;
                if (!SamePath(dbPath!, context.Path))
                {
                    plan.Warnings.Add($"{display} is now at {dbPath} in the database, not here: nothing is deleted for this file.");
                    return plan;
                }
                string? twin = Twins(context, portal, name).FirstOrDefault(f => context.IsChanged(f) && context.ReadFile(f) != null);
                if (twin != null)
                {
                    plan.Warnings.Add($"Content reference {display} moved to {twin}: that file's change moves it. Nothing to do here.");
                    return plan;
                }
                CheckLinks(plan, context, portal, name);
                if (plan.Problems.Count > 0) return plan;
                plan.Operations.Add($"Delete content reference {display}");
                if (plan.Waiting.Count > 0) return plan;
                plan.AfterApply = $"If {display} is in the App Designer project, remove it from the project there.";
                plan.Program = DeleteProgram(portal, name);
                return plan;
            }

            bool isNew = context.Action == ManagedAction.Create, isMove = false;
            if (isNew && dbRow != null)
            {
                if (SamePath(dbPath!, context.Path))
                    return ManagedPlan.Refused(this, display, context.Action, $"Content reference {display} already exists. Get it (it syncs to {dbPath}) and edit that instead.");
                if (!(context.IsChanged(dbPath!) && context.ReadFile(dbPath!) == null))
                    return ManagedPlan.Refused(this, display, context.Action,
                        $"Content reference {display} already exists, at {dbPath}. Edit that file, or move it: delete {dbPath} and add this one in the same changes.");
                // A move: the old file is deleted in the same changes. Compare the file with the database, as there's no baseline here.
                isMove = true;
                isNew = false;
                plan = new ManagedPlan(this, display, ManagedAction.Update);
                before = FromDatabase(dm, dbRow);
            }
            else if (!isNew)
            {
                if (dbRow == null)
                    return ManagedPlan.Refused(this, display, context.Action, $"Content reference {display} isn't in the database (deleted since the sync?). Re-sync it.");
                if (!SamePath(dbPath!, context.Path))
                    return ManagedPlan.Refused(this, display, context.Action, $"Content reference {display} is at {dbPath} in the database now (moved since the sync?). Re-sync it.");
            }
            var old = before ?? new ContentReferenceDocument();
            after!.Target ??= new ContentReferenceTargetDocument();

            // Name, portal, parent folder.
            if (after.ContentReference.Trim().Length > 0 && !Same(after.ContentReference, name))
                plan.Problems.Add($"content_reference: is {after.ContentReference} but the file is {context.Path}. Make them the same.");
            if (!string.IsNullOrWhiteSpace(after.Portal) && !Same(after.Portal, portal))
                plan.Problems.Add($"portal: is {after.Portal} but the file is under {Root}/{portal}. Make them the same.");
            if (name.Length > MaxName) plan.Problems.Add($"Content reference name {name} is {name.Length} characters; at most {MaxName}.");
            string parent = folders.Count > 0 ? folders[^1] : U(after.Parent);
            DataRow? folderRow = null;
            if (isNew || isMove)
            {
                if (!string.IsNullOrWhiteSpace(after.Parent) && !Same(after.Parent, parent))
                    plan.Problems.Add($"parent: is {U(after.Parent)} but the file is in folder {parent}. Put the file in that folder's directory, or fix parent:.");
                if (parent.Length == 0)
                    plan.Problems.Add($"Put the file in its folder's directory ({Root}/{portal}/<FOLDER>/.../{name}.yaml).");
                else if (BadName(parent))
                    plan.Problems.Add($"parent: {parent} may only use A-Z, 0-9 and _.");
                else if ((folderRow = EntryRow(dm, portal, "F", parent)) == null)
                {
                    // The agent's own new folder (its _folder.yaml in this directory): wait for it.
                    string folderFile = PortalFolderChanges.FileIn(context.Path);
                    if (context.IsChanged(folderFile) && context.ReadFile(folderFile) != null)
                        AddWaiting(plan, new ManagedDependency("portal folder", $"{portal}.{parent}",
                            $"Folder {parent} doesn't exist yet: apply {folderFile} first.", folderFile));
                    else
                        plan.Problems.Add($"Folder {parent} doesn't exist in portal {portal}. Create it ({folderFile}) in the same changes, " +
                                          "or put the content reference in an existing folder's directory.");
                }
                else
                {
                    string expected = PathFor(portal, Chain(dm, portal, parent, name), name);
                    if (!SamePath(expected, context.Path))
                        plan.Problems.Add($"Folder {parent} is at {Path.GetDirectoryName(expected)!.Replace('\\', '/')}: put the file there ({expected}).");
                }
            }
            else if (U(after.Parent) != U(old.Parent))
                plan.Problems.Add("parent: to move the content reference, move its file to the other folder's directory (delete it here, add it there). Put parent: back.");
            if (plan.Problems.Count > 0) return plan;

            // Read-only keys.
            if (isNew)
            {
                foreach (var (key, given) in new (string, bool)[]
                         {
                             ("tile", after.Tile != null), ("fluid_mode_code", after.FluidModeCode != null), ("link_to", after.LinkTo != null),
                             ("owner_id", !string.IsNullOrWhiteSpace(after.OwnerId)), ("effective_date", !string.IsNullOrWhiteSpace(after.EffectiveDate)),
                             ("expires", !string.IsNullOrWhiteSpace(after.Expires)),
                         })
                    if (given) plan.Warnings.Add($"{key} isn't applied to a new content reference.");
                if (after.Security?.Cascade == true) plan.Warnings.Add("security: cascade applies to folders; it isn't applied to a content reference.");
            }
            else if (!isMove)
            {
                ReadOnly(plan, "tile", old.Tile, after.Tile);
                ReadOnly(plan, "fluid_mode_code", old.FluidModeCode, after.FluidModeCode);
                ReadOnly(plan, "link_to", old.LinkTo, after.LinkTo);
                ReadOnly(plan, "owner_id", N(old.OwnerId), N(after.OwnerId));
                ReadOnly(plan, "effective_date", N(old.EffectiveDate), N(after.EffectiveDate));
                ReadOnly(plan, "expires", N(old.Expires), N(after.Expires));
                ReadOnly(plan, "product", N(old.Product), N(after.Product));
                ReadOnly(plan, "template_name", N(old.TemplateName), N(after.TemplateName));
                ReadOnly(plan, "security: cascade", old.Security?.Cascade, after.Security?.Cascade);
                var ot = old.Target ?? new ContentReferenceTargetDocument();
                var nt = after.Target;
                ReadOnly(plan, "target: url", N(ot.Url), N(nt.Url));
                ReadOnly(plan, "target: node", N(ot.Node), N(nt.Node));
                ReadOnly(plan, "target: template", N(ot.Template), N(nt.Template));
                ReadOnly(plan, "target: usage", N(ot.Usage), N(nt.Usage));
                ReadOnly(plan, "target: storage", N(ot.Storage), N(nt.Storage));
                ReadOnly(plan, "target: parameters", N(ot.Parameters), N(nt.Parameters));
            }

            // Target: a component (UPGE) or an iScript (USCR); other types (URLs, homepages) stay as they are.
            var t = after.Target;
            string oldKind = KindOf(isNew ? null : old.Target), newKind = KindOf(t);
            Target? oldTarget = TargetOf(old), newTarget = null;
            WebLibraries.IScript? oldScript = ScriptOf(old), newScript = null;
            const string Supported = "only component targets (type: component, with menu, component and market) and iScript targets " +
                                     "(type: iscript, iscript: RECORD.FIELD.EVENT.FUNCTION)";
            if (isNew)
            {
                if (newKind == "other")
                    plan.Problems.Add($"target: {Supported} are created from a file.");
                else if (newKind == "component" && (U(t.Menu).Length == 0 || U(t.Component).Length == 0))
                    plan.Problems.Add("target: a new content reference needs menu: and component: (market: defaults to GBL).");
                if (!string.IsNullOrWhiteSpace(t.Parameters)) plan.Problems.Add("target: parameters aren't supported on a new content reference. Leave them out.");
                foreach (var (key, value, standard) in new[] { ("node", t.Node, "LOCAL_NODE"), ("template", t.Template, "HTML"), ("usage", t.Usage, "TARG"), ("storage", t.Storage, "RMTE") })
                    if (!string.IsNullOrWhiteSpace(value) && !Same(value, standard))
                        plan.Warnings.Add($"target: {key} {value.Trim()} isn't applied: a new content reference gets {standard}.");
            }
            else if ((oldKind == "other" || newKind == "other") && !SameTarget(old.Target ?? new ContentReferenceTargetDocument(), t))
                plan.Problems.Add($"target: {Supported} can be changed from a file. Put the target back.");
            if (newKind == "component" && (!string.IsNullOrWhiteSpace(t.Iscript) || !string.IsNullOrWhiteSpace(t.Url)))
                plan.Problems.Add("target: a component target has menu:, component: and market: only. Leave out iscript: and url: (or make it type: iscript).");
            if (newKind == "iscript" && (U(t.Menu).Length > 0 || U(t.Component).Length > 0 || !string.IsNullOrWhiteSpace(t.Market) || !string.IsNullOrWhiteSpace(t.Url)))
                plan.Problems.Add("target: an iScript target has iscript: only. Leave out menu:, component:, market: and url:.");
            if (plan.Problems.Count > 0) return plan;
            if (newKind == "component" && (U(t.Menu).Length > 0 || U(t.Component).Length > 0))
                newTarget = new Target(U(t.Menu), U(t.Component), Market(t.Market));
            if (!isNew && oldKind != "other" && newKind == "component" && (newTarget == null || newTarget.Menu.Length == 0 || newTarget.Component.Length == 0))
                plan.Problems.Add("target: give menu: and component: (or an iScript: type: iscript, iscript: RECORD.FIELD.EVENT.FUNCTION).");
            if (newKind == "iscript")
            {
                string text = (t.Iscript ?? "").Trim();
                var parts = text.Split('.');
                if (oldScript != null && text == oldScript.Key) newScript = oldScript;
                // A synced target that isn't four parts (as stored) is left as it is: only a changed one is parsed.
                else if (!isNew && oldKind == "iscript" && text == (old.Target?.Iscript ?? "").Trim()) newScript = oldScript;
                else if (parts.Length != 4)
                    plan.Problems.Add($"target: iscript {(text.Length == 0 ? "(blank)" : text)} must be RECORD.FIELD.EVENT.FUNCTION, e.g. WEBLIB_X.ISCRIPT1.FieldFormula.IScript_Y.");
                else newScript = WebLibraries.Parse("target: iscript", parts[0], parts[1], parts[2], parts[3], plan.Problems);
            }
            bool targetChanged = newTarget != null && (isNew || oldKind != "other" && newTarget != oldTarget);
            bool scriptChanged = newScript != null && (isNew || newScript != oldScript);
            // A switch between the two kinds also sets the URL type.
            bool switched = !isNew && (targetChanged || scriptChanged) && oldKind != newKind;
            if (targetChanged)
            {
                foreach (var (key, value) in new[] { ("menu", newTarget!.Menu), ("component", newTarget.Component), ("market", newTarget.Market) })
                    if (BadName(value)) plan.Problems.Add($"target: {key} {value} may only use A-Z, 0-9 and _.");
                if (NameLimits.TooLong(Database.PSCLASSID.MENU, newTarget.Menu) is { } m) plan.Problems.Add(m);
                if (NameLimits.TooLong(Database.PSCLASSID.COMPONENT, newTarget.Component) is { } c) plan.Problems.Add(c);
                if (newTarget.Market.Length > 3) plan.Problems.Add($"target: market {newTarget.Market} holds at most 3 characters.");
            }
            // A stored URL with a query (?X=1): the program writes the URL without it, so an apply can't keep it.
            if (!isNew && dbRow != null && (targetChanged || scriptChanged) && ManagedSql.Text(dbRow, "PORTAL_URLTEXT") is var dbUrl && dbUrl.Contains('?'))
                plan.Problems.Add($"target: the stored URL is {dbUrl}; an apply can't keep the part after `?`. Put the target back; " +
                                  "other keys still apply. Retarget it in PIA.");
            if (plan.Problems.Count > 0) return plan;
            if (targetChanged)
            {
                RequireTarget(plan, context, newTarget!);
                CheckUrl(plan, context, portal, name, newTarget!);
            }
            if (scriptChanged)
            {
                WebLibraries.RequireProgram(plan, context, newScript!, "target");
                CheckUrl(plan, context, portal, name, new[] { newScript!.Record, newScript.Field, newScript.Event, newScript.Function }, newScript.Url,
                    doc => ScriptOf(doc) == newScript);
            }
            string? newUrl = targetChanged ? newTarget!.Url : scriptChanged ? newScript!.Url : null;

            // Plain keys.
            string label = ManagedSql.Normalize(after.Label), description = ManagedSql.Normalize(after.Description);
            ManagedSql.CheckLength(plan, "label", after.Label, MaxLabel);
            ManagedSql.CheckLength(plan, "description", after.Description, MaxDescription);
            if (label.Length == 0) plan.Problems.Add(isNew ? "label: a new content reference needs a label." : "label: can't be blank. Give it a label.");
            bool labelChanged = isNew || label != ManagedSql.Normalize(old.Label);
            bool descriptionChanged = isNew || description != ManagedSql.Normalize(old.Description);
            if (isNew && description.Length == 0) description = label;
            bool seqChanged = !isNew && after.Sequence != null && after.Sequence != old.Sequence;
            int? seq = isNew ? after.Sequence ?? NextSequence(dm, portal, parent) : seqChanged ? after.Sequence : null;
            bool isPublic = after.Public == true, publicChanged = isNew || isPublic != (old.Public == true);
            if (!isNew && publicChanged && dbRow != null && PortalFolderChanges.OddPublic(dbRow) is { } code)
                plan.Problems.Add(PortalFolderChanges.OddPublicProblem(code));

            // Security.
            var oldPerms = Perms(old, null);
            var newPerms = Perms(after, plan.Problems);
            if (newPerms.Count == 0)
                plan.Problems.Add("security: give at least one permission list or role (permission_lists: / roles:); without any, nobody can see the content reference.");
            var addPerms = newPerms.Where(p => !oldPerms.Any(o => o.Key == p.Key)).ToList();
            var removePerms = oldPerms.Where(o => !newPerms.Any(p => p.Key == o.Key)).ToList();
            foreach (var p in addPerms) RequirePerm(plan, context, p);
            // The link only works for users whose permission lists also grant the iScript (web library access).
            if (newScript != null && (scriptChanged || addPerms.Count + removePerms.Count > 0) && newPerms.Count > 0)
            {
                var classes = newPerms.Where(p => p.Type == "P").Select(p => p.Name).ToList();
                foreach (var role in newPerms.Where(p => p.Type == "R"))
                {
                    // The agent's own role file (new or edited) gives its permission lists; otherwise PSROLECLASS.
                    string rolePath = RoleSyncHandler.PathFor(role.Name);
                    if (context.IsChanged(rolePath) && context.ReadFile(rolePath) is { } roleYaml)
                    {
                        if (ManagedSql.TryParse(roleYaml, out RoleDocument? roleDoc, out _))
                            classes.AddRange((roleDoc!.PermissionLists ?? new()).Select(l => (l ?? "").Trim()).Where(l => l.Length > 0));
                    }
                    else
                        classes.AddRange(ManagedSql.Rows(dm, "PSROLECLASS", new[] { "ROLENAME" }, new[] { role.Name }, 200).Select(r => ManagedSql.Text(r, "CLASSID")));
                }
                if (!WebLibraries.Granted(context, classes.Distinct(StringComparer.OrdinalIgnoreCase), newScript))
                    plan.Warnings.Add($"No permission list in security: grants the iScript {newScript.Key}, so the link would say \"not authorized\". " +
                                      $"Add it to a list's web_libraries: (permission_lists/<LIST>.yaml) in the same changes.");
            }

            // Attributes, with hidden as the PORTAL_HIDE_FROM_NAV system attribute.
            var oldAttrs = Attrs(old, null);
            var newAttrs = Attrs(after, plan.Problems);
            bool oldHidden = Hidden(oldAttrs), newHidden = Hidden(newAttrs);
            var sysNames = isNew ? new HashSet<string>() : AttrNames(dm, "PSPRSMSYSATTRVL", portal, name);
            var userNames = isNew ? new HashSet<string>() : AttrNames(dm, "PSPRSMATTRVAL", portal, name);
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
            // Names written into the definition must be plain; an odd name already stored can stay or be removed (escaped in the program).
            foreach (var a in addAttrs.Where(a => BadName(a.Name)))
                plan.Problems.Add($"attributes: name {a.Name} may only use A-Z, 0-9 and _.");
            // Only the old rows that are really there can be removed (a synced value of the other kind is re-added as it was found).
            removeAttrs = removeAttrs.Where(a => isMove || sysNames.Contains(a.Name) || userNames.Contains(a.Name)).ToList();
            if (plan.Problems.Count > 0) return plan;

            // Navigation reaches it only through its folders: each folder up the chain must give its lists too (or be public).
            if (isNew || isMove || addPerms.Count > 0)
                PortalFolderChanges.CheckChainSecurity(plan, context, portal, folders, isNew || isMove ? newPerms : addPerms, "the content reference");

            bool parentChanged = isMove;
            bool anything = isNew || parentChanged || labelChanged || descriptionChanged || seqChanged || publicChanged || targetChanged || scriptChanged
                            || addPerms.Count + removePerms.Count + addAttrs.Count + removeAttrs.Count > 0;
            if (!anything) return plan;

            string product = ManagedSql.Normalize(after.Product).ToUpperInvariant();
            if (isNew && product.Length == 0) product = folderRow == null ? "" : ManagedSql.Text(folderRow, "PORTAL_PRODUCT").ToUpperInvariant();
            if (isNew && product.Length == 0) product = "PT";
            string templateName = isNew ? (string.IsNullOrWhiteSpace(after.TemplateName) ? "DEFAULT_TEMPLATE" : after.TemplateName.Trim()) : "";

            if (isNew) plan.Operations.Add($"Create content reference {display} in folder {parent} (opens {newUrl}; product {product})");
            if (parentChanged) plan.Operations.Add($"Move to folder {parent} (from {U(old.Parent)})");
            if (labelChanged && !isNew) plan.Operations.Add($"Label: {label}");
            if (isNew) plan.Operations.Add($"Label: {label}");
            if (descriptionChanged && !isNew) plan.Operations.Add($"Description: {(description.Length > 0 ? description : "(blank)")}");
            if (seqChanged || isNew && after.Sequence != null) plan.Operations.Add($"Sequence: {seq}");
            if (publicChanged && !isNew || isNew && isPublic) plan.Operations.Add($"Public: {(isPublic ? "yes" : "no")}");
            if (newUrl != null && !isNew) plan.Operations.Add($"Opens {newUrl}");
            if (oldHidden != newHidden || isNew && newHidden) plan.Operations.Add($"Hidden from navigation: {(newHidden ? "yes" : "no")}");
            foreach (var p in addPerms) plan.Operations.Add($"Security: add {p.Display}");
            foreach (var p in removePerms) plan.Operations.Add($"Security: remove {p.Display}");
            foreach (var a in removeAttrs.Where(a => a.Name != HideAttribute && !addAttrs.Any(n => n.Name == a.Name))) plan.Operations.Add($"Remove attribute {a.Name}");
            foreach (var a in addAttrs.Where(a => a.Name != HideAttribute)) plan.Operations.Add($"Attribute {a.Name}: {Short(a.Value)}");
            if (plan.Waiting.Count > 0) return plan;

            var change = new CrefChange(isNew, portal, name, isNew || parentChanged ? parent : null,
                labelChanged || isNew ? label : null, descriptionChanged ? description : null, seq, publicChanged ? isPublic : null,
                targetChanged ? newTarget : null, isNew ? product : null, isNew ? templateName : null,
                addPerms, removePerms, removeAttrs, addAttrs, oldHidden != newHidden || isNew ? !newHidden : null)
            {
                Script = scriptChanged ? newScript : null,
                UrlType = isNew || switched ? (newKind == "iscript" ? IScriptUrlType : ComponentUrlType) : null,
            };
            plan.Program = SaveProgram(change);
            return plan;
        }

        /// <summary>What a save program sets; null = unchanged.</summary>
        private sealed record CrefChange(bool IsNew, string Portal, string Name, string? Parent, string? Label, string? Description, int? Sequence,
            bool? Public, Target? Target, string? Product, string? TemplateName, List<Perm> AddPerms, List<Perm> RemovePerms,
            List<Attr> RemoveAttrs, List<Attr> AddAttrs, bool? Visible)
        {
            /// <summary>The new iScript target (null = unchanged or a component).</summary>
            public WebLibraries.IScript? Script { get; init; }

            /// <summary>PORTAL_CREF_URLT to set: on a create, and when the target switches between a component and an iScript.</summary>
            public string? UrlType { get; init; }
        }

        // ------------------------------------------------------------------ lookups

        internal static DataRow? EntryRow(Database.IDataManager dm, string portal, string refType, string name) =>
            ManagedSql.Rows(dm, "PSPRSMDEFN", new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" }, new[] { portal, refType, name }, 1).FirstOrDefault();

        /// <summary>The folders from below the root down to <paramref name="parent"/> (the root folder isn't a level), as the sync lays them out.</summary>
        internal static List<string> Chain(Database.IDataManager dm, string portal, string parent, string self)
        {
            var folders = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { self };
            while (parent.Length > 0 && folders.Count < 30 && seen.Add(parent))
            {
                var folder = EntryRow(dm, portal, "F", parent);
                string grandParent = folder == null ? "" : ManagedSql.Text(folder, "PORTAL_PRNTOBJNAME");
                if (grandParent.Length == 0) break;
                folders.Insert(0, parent.ToUpperInvariant());
                parent = grandParent;
            }
            return folders;
        }

        /// <summary>Other files of the same name under the portal's directory (where a moved file went).</summary>
        private static IEnumerable<string> Twins(ManagedContext context, string portal, string name)
        {
            string fileName = "/" + name + ".yaml";
            return context.ListFiles(SyncPaths.Relative(Root, portal))
                .Where(f => f.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) && !SamePath(f, context.Path));
        }

        /// <summary>The database's current values as a document (for a moved file, which has no baseline).</summary>
        private static ContentReferenceDocument FromDatabase(Database.IDataManager dm, DataRow row)
        {
            string portal = ManagedSql.Text(row, "PORTAL_NAME"), name = ManagedSql.Text(row, "PORTAL_OBJNAME");
            string descr = ManagedSql.Text(row, "DESCR254");
            var doc = new ContentReferenceDocument
            {
                ContentReference = name,
                Portal = portal,
                Label = ManagedSql.Text(row, "PORTAL_LABEL"),
                Description = descr,
                Parent = ManagedSql.Text(row, "PORTAL_PRNTOBJNAME"),
                Sequence = int.TryParse(ManagedSql.Text(row, "PORTAL_SEQ_NUM"), out int seq) ? seq : null,
                Public = ManagedSql.Text(row, "PORTAL_ISPUBLIC") == "1" ? true : null,
                Target = ManagedSql.Text(row, "PORTAL_CREF_URLT") switch
                {
                    ComponentUrlType => new ContentReferenceTargetDocument
                    {
                        Type = "component",
                        Menu = ManagedSql.Text(row, "PORTAL_URI_SEG1"),
                        Component = ManagedSql.Text(row, "PORTAL_URI_SEG2"),
                        Market = ManagedSql.Text(row, "PORTAL_URI_SEG3"),
                    },
                    // As the sync writes it (CuratedFormats.PortalEntry).
                    IScriptUrlType => new ContentReferenceTargetDocument
                    {
                        Type = "iscript",
                        Iscript = string.Join(".", new[] { "PORTAL_URI_SEG1", "PORTAL_URI_SEG2", "PORTAL_URI_SEG3", "PORTAL_URI_SEG4" }.Select(c => ManagedSql.Text(row, c))),
                    },
                    var other => new ContentReferenceTargetDocument { Type = other.ToLowerInvariant() },
                },
            };
            var perms = ManagedSql.Rows(dm, "PSPRSMPERM", new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" }, new[] { portal, "C", name }, 2000);
            doc.Security = new ContentReferenceSecurityDocument
            {
                PermissionLists = perms.Where(p => ManagedSql.Text(p, "PORTAL_PERMTYPE") == "P").Select(p => ManagedSql.Text(p, "PORTAL_PERMNAME")).ToList(),
                Roles = perms.Where(p => ManagedSql.Text(p, "PORTAL_PERMTYPE") == "R").Select(p => ManagedSql.Text(p, "PORTAL_PERMNAME")).ToList(),
            };
            var attributes = new Dictionary<string, string>();
            foreach (string table in new[] { "PSPRSMSYSATTRVL", "PSPRSMATTRVAL" })
                foreach (var a in ManagedSql.Rows(dm, table, new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" }, new[] { portal, "C", name }, 500))
                    attributes[ManagedSql.Text(a, "PORTAL_ATTR_NAM")] = ManagedSql.Text(a, "PORTAL_ATTR_VAL");
            doc.Attributes = attributes;
            var labels = new Dictionary<string, string>();
            foreach (var a in ManagedSql.Rows(dm, "PSPRSMATTR", new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" }, new[] { portal, "C", name }, 500))
                if (ManagedSql.Text(a, "PORTAL_ATTR_NMDSPL") is { Length: > 0 } l) labels[ManagedSql.Text(a, "PORTAL_ATTR_NAM")] = l;
            doc.AttributeLabels = labels;
            return doc;
        }

        internal static HashSet<string> AttrNames(Database.IDataManager dm, string table, string portal, string name, string refType = "C") =>
            ManagedSql.Rows(dm, table, new[] { "PORTAL_NAME", "PORTAL_REFTYPE", "PORTAL_OBJNAME" }, new[] { portal, refType, name }, 500)
                .Select(r => ManagedSql.Text(r, "PORTAL_ATTR_NAM").ToUpperInvariant()).ToHashSet();

        internal static int NextSequence(Database.IDataManager dm, string portal, string parent)
        {
            var seqs = ManagedSql.Rows(dm, "PSPRSMDEFN", new[] { "PORTAL_NAME", "PORTAL_PRNTOBJNAME" }, new[] { portal, parent }, 2000)
                .Select(r => int.TryParse(ManagedSql.Text(r, "PORTAL_SEQ_NUM"), out int n) ? n : 0).ToList();
            return seqs.Count == 0 ? 1 : seqs.Max() + 1;
        }

        // ------------------------------------------------------------------ checks

        /// <summary>The component must exist (or be created by the agent's component file) and an item of the menu must open it (or the agent's menu file adds one).</summary>
        private static void RequireTarget(ManagedPlan plan, ManagedContext context, Target target)
        {
            var dm = context.DataManager;
            if (!ManagedSql.Exists(dm, "PSPNLGRPDEFN", new[] { "PNLGRPNAME", "MARKET" }, target.Component, target.Market))
            {
                string path = ComponentSyncHandler.PathFor(target.Component, target.Market);
                if (context.IsChanged(path) && context.ReadFile(path) != null)
                    AddWaiting(plan, new ManagedDependency("component", $"{target.Component}.{target.Market}",
                        $"Component {target.Component}.{target.Market} doesn't exist yet: apply {path} first.", path));
                else
                    plan.Problems.Add($"target: component {target.Component}.{target.Market} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
            }
            bool itemExists = ManagedSql.Rows(dm, "PSMENUITEM", new[] { "MENUNAME", "PNLGRPNAME" }, new[] { target.Menu, target.Component }, 50)
                .Any(r => Market(ManagedSql.Text(r, "MARKET")) == target.Market);
            if (itemExists) return;
            string menuPath = MenuChanges.PathFor(target.Menu);
            bool agentAdds = context.IsChanged(menuPath) && context.ReadFile(menuPath) is { } yaml
                && ManagedSql.TryParse(yaml, out MenuDocument? menu, out _)
                && MenuChanges.Items(menu!, null).Values.Any(i => Same(i.Component, target.Component) && i.EffectiveMarket == target.Market);
            if (agentAdds)
                AddWaiting(plan, new ManagedDependency("menu", target.Menu, $"No item of menu {target.Menu} opens {target.Component}.{target.Market} yet: apply {menuPath} first.", menuPath));
            else
                plan.Problems.Add($"target: no item of menu {target.Menu} opens component {target.Component}.{target.Market}. Add one ({menuPath}) in the same changes, or fix the target.");
        }

        /// <summary>
        /// The URL c/MENU.COMP.MKT must be unused in the portal (the manager's "Duplicate key" popup otherwise). Rows with the same
        /// URI segments but another URL (e.g. a ?pslnkid= link) or none don't count (as in the program's ArUrlUser). A user the agent deletes or points elsewhere: waits for that file.
        /// </summary>
        private static void CheckUrl(ManagedPlan plan, ManagedContext context, string portal, string self, Target target) =>
            CheckUrl(plan, context, portal, self, new[] { target.Menu, target.Component, target.Market }, target.Url, doc => TargetOf(doc) == target);

        /// <summary>The same for any URL: rows of the portal with these URI segments and this URL text; <paramref name="uses"/> says if a file still opens it.</summary>
        private static void CheckUrl(ManagedPlan plan, ManagedContext context, string portal, string self, string[] segments, string targetUrl,
            Func<ContentReferenceDocument, bool> uses)
        {
            var dm = context.DataManager;
            var columns = new[] { "PORTAL_NAME" }.Concat(segments.Select((_, i) => $"PORTAL_URI_SEG{i + 1}")).ToArray();
            var rows = ManagedSql.Rows(dm, "PSPRSMDEFN", columns, new[] { portal }.Concat(segments).ToArray(), 200)
                .Where(r => !Same(ManagedSql.Text(r, "PORTAL_OBJNAME"), self))
                .Where(r => ManagedSql.Text(r, "PORTAL_URLTEXT") is var url && Same(url, targetUrl));
            foreach (var row in rows)
            {
                string other = ManagedSql.Text(row, "PORTAL_OBJNAME").ToUpperInvariant();
                string otherPath = PathFor(portal, Chain(dm, portal, ManagedSql.Text(row, "PORTAL_PRNTOBJNAME"), other), other);
                var paths = new List<string> { otherPath };
                string fileName = "/" + other + ".yaml";
                paths.AddRange(context.ListFiles(SyncPaths.Relative(Root, portal)).Where(f => f.EndsWith(fileName, StringComparison.OrdinalIgnoreCase) && !SamePath(f, otherPath)));
                string? changedPath = paths.FirstOrDefault(context.IsChanged);
                bool stillUses = paths.Any(p => context.ReadFile(p) is { } yaml && ManagedSql.TryParse(yaml, out ContentReferenceDocument? doc, out _)
                    && uses(doc!));
                if (changedPath != null && !stillUses)
                    AddWaiting(plan, new ManagedDependency("content reference", $"{portal}.{other}",
                        $"Content reference {portal}/{other} still opens {targetUrl}: apply {changedPath} first.", changedPath));
                else
                    plan.Problems.Add($"target: {targetUrl} is already used by content reference {portal}/{other} ({otherPath}); a URL can be used once per portal. " +
                                      "Open another target, or change or delete that content reference in the same changes.");
            }
        }

        internal static void RequirePerm(ManagedPlan plan, ManagedContext context, Perm perm)
        {
            bool role = perm.Type == "R";
            if (role ? ManagedSql.Exists(context.DataManager, "PSROLEDEFN", new[] { "ROLENAME" }, perm.Name)
                     : ManagedSql.Exists(context.DataManager, "PSCLASSDEFN", new[] { "CLASSID" }, perm.Name)) return;
            string path = role ? RoleSyncHandler.PathFor(perm.Name) : PermissionListSyncHandler.PathFor(perm.Name);
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                AddWaiting(plan, new ManagedDependency(role ? "role" : "permission list", perm.Name,
                    $"{(role ? "Role" : "Permission list")} {perm.Name} doesn't exist yet: apply {path} first.", path));
            else
                plan.Problems.Add($"security: {perm.Display} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
        }

        /// <summary>Content references that link to this one (PORTAL_LINKOBJNAME) outside the agent's changes refuse a delete.</summary>
        private static void CheckLinks(ManagedPlan plan, ManagedContext context, string portal, string name)
        {
            var dm = context.DataManager;
            var blocking = new List<string>();
            foreach (var row in ManagedSql.Rows(dm, "PSPRSMDEFN", new[] { "PORTAL_LINK_PORTAL", "PORTAL_LINKOBJNAME" }, new[] { portal, name }, 50))
            {
                string linkPortal = ManagedSql.Text(row, "PORTAL_NAME"), other = ManagedSql.Text(row, "PORTAL_OBJNAME");
                if (Same(linkPortal, portal) && Same(other, name)) continue;
                string otherPath = PathFor(linkPortal, Chain(dm, linkPortal, ManagedSql.Text(row, "PORTAL_PRNTOBJNAME"), other), other);
                if (context.IsChanged(otherPath) && context.ReadFile(otherPath) == null)
                    AddWaiting(plan, new ManagedDependency("content reference", $"{linkPortal}.{other}", $"Content reference {linkPortal}/{other} links to this one: apply {otherPath} first.", otherPath));
                else blocking.Add($"{linkPortal}/{other}");
            }
            if (blocking.Count > 0)
                plan.Problems.Add($"Content reference link(s) {string.Join(", ", blocking.Take(10))} point at {portal}/{name}. Delete them in the same changes, or keep it.");
        }

        // ------------------------------------------------------------------ file values

        /// <summary>The file's security rows (names trimmed; roles keep their case). With <paramref name="problems"/>, a name listed twice is a problem.</summary>
        internal static List<Perm> Perms(ContentReferenceDocument doc, List<string>? problems)
        {
            var result = new List<Perm>();
            void Add(IEnumerable<string>? names, string type)
            {
                foreach (string raw in names ?? Enumerable.Empty<string>())
                {
                    string value = (raw ?? "").Trim();
                    if (value.Length == 0) continue;
                    if (type == "P") value = value.ToUpperInvariant();
                    var perm = new Perm(value, type);
                    if (result.Any(p => p.Key == perm.Key)) { problems?.Add($"security: {perm.Display} is listed twice."); continue; }
                    if (problems != null && (value.Length > 30 || value.Any(char.IsControl))) { problems.Add($"security: {perm.Display} isn't a valid name (at most 30 characters)."); continue; }
                    result.Add(perm);
                }
            }
            Add(doc.Security?.PermissionLists, "P");
            Add(doc.Security?.Roles, "R");
            return result;
        }

        /// <summary>Attributes by name (upper case) with their value and display label; <c>hidden: true</c> adds PORTAL_HIDE_FROM_NAV TRUE.</summary>
        internal static Dictionary<string, (string Value, string Label)> Attrs(ContentReferenceDocument doc, List<string>? problems)
        {
            var result = new Dictionary<string, (string, string)>();
            var labels = (doc.AttributeLabels ?? new()).ToDictionary(kv => kv.Key.Trim().ToUpperInvariant(), kv => ManagedSql.Normalize(kv.Value));
            foreach (var (rawKey, rawValue) in doc.Attributes ?? new())
            {
                string key = rawKey.Trim().ToUpperInvariant();
                if (problems != null && key.Length == 0) { problems.Add("attributes: an attribute has no name."); continue; }
                if (problems != null && result.ContainsKey(key)) { problems.Add($"attributes: {key} is listed twice."); continue; }
                result[key] = (ManagedSql.Normalize(rawValue), labels.GetValueOrDefault(key, ""));
            }
            if (doc.Hidden == true)
            {
                if (result.TryGetValue(HideAttribute, out var hide) && !hide.Item1.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                    problems?.Add($"hidden: true but attributes: {HideAttribute} is {hide.Item1}. Keep one of them.");
                else result[HideAttribute] = ("TRUE", hide.Item2 ?? "");
            }
            if (problems != null)
                foreach (string key in labels.Keys.Where(k => !result.ContainsKey(k)))
                    problems.Add($"attribute_labels: {key} has a label but no value in attributes:.");
            return result;
        }

        internal static bool Hidden(Dictionary<string, (string Value, string Label)> attrs) =>
            attrs.TryGetValue(HideAttribute, out var v) && v.Value.Equals("TRUE", StringComparison.OrdinalIgnoreCase);

        private static Target? TargetOf(ContentReferenceDocument doc)
        {
            var t = doc.Target;
            if (t == null || !(t.Type ?? "").Trim().Equals("component", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.Type)) return null;
            if (U(t.Menu).Length == 0 && U(t.Component).Length == 0) return null;
            return new Target(U(t.Menu), U(t.Component), Market(t.Market));
        }

        /// <summary>"component" (type component, or no type and no iscript:), "iscript", or "other" (a URL, homepage..., or no target).</summary>
        private static string KindOf(ContentReferenceTargetDocument? t)
        {
            if (t == null) return "other";
            string type = (t.Type ?? "").Trim().ToLowerInvariant();
            if (type.Length == 0) return string.IsNullOrWhiteSpace(t.Iscript) ? "component" : "iscript";
            return type is "component" or "iscript" ? type : "other";
        }

        /// <summary>The iScript a synced target names (as stored, not checked), or null.</summary>
        private static WebLibraries.IScript? ScriptOf(ContentReferenceDocument doc)
        {
            if (KindOf(doc.Target) != "iscript") return null;
            var parts = (doc.Target!.Iscript ?? "").Trim().Split('.');
            return parts.Length == 4 ? new WebLibraries.IScript(U(parts[0]), U(parts[1]), parts[2].Trim(), parts[3].Trim()) : null;
        }

        private static bool SameTarget(ContentReferenceTargetDocument? a, ContentReferenceTargetDocument? b) =>
            System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);

        internal static void ReadOnly<T>(ManagedPlan plan, string key, T before, T after)
        {
            if (System.Text.Json.JsonSerializer.Serialize(before) != System.Text.Json.JsonSerializer.Serialize(after))
                plan.Problems.Add($"{key}: is read-only. Put it back.");
        }

        internal static string? N(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static string Market(string? market) => string.IsNullOrWhiteSpace(market) ? DefaultMarket : market.Trim().ToUpperInvariant();

        internal static string U(string? value) => (value ?? "").Trim().ToUpperInvariant();

        internal static bool Same(string? a, string? b) => string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

        internal static bool SamePath(string a, string b) => string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

        internal static string Short(string value) => value.Length > 60 ? value[..57] + "..." : value;

        internal static void AddWaiting(ManagedPlan plan, ManagedDependency dependency)
        {
            if (!plan.Waiting.Any(w => w.SatisfiedBy == dependency.SatisfiedBy && w.Message == dependency.Message)) plan.Waiting.Add(dependency);
        }

        // ------------------------------------------------------------------ programs

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string B(bool value) => value ? "True" : "False";

        private static string Key(string portal, string name) => $"create %metadata:Key(98, {S(portal)}, 100, \"C\", 101, {S(name)})";

        /// <summary>Lookups the programs share: the URL's other user, and row counts for the read-back.</summary>
        private static string Functions() =>
            // The cref (other than &self) whose URL is c/MENU.COMP.MKT, or "". The URL is a CLOB, so it's compared here, not in SQL.
            "Function ArUrlUser(&portal As string, &self As string, &menu As string, &comp As string, &mkt As string) Returns string\n" +
            "   Local SQL &arSql = CreateSQL(\"SELECT PORTAL_OBJNAME, PORTAL_URLTEXT FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_URI_SEG1 = :2 AND PORTAL_URI_SEG2 = :3 AND PORTAL_URI_SEG3 = :4 AND PORTAL_OBJNAME <> :5\", &portal, &menu, &comp, &mkt, &self);\n" +
            "   Local string &arObj, &arUrl;\n" +
            "   Local string &arWant = Upper(\"c/\" | &menu | \".\" | &comp | \".\" | &mkt);\n" +
            "   While &arSql.Fetch(&arObj, &arUrl)\n" +
            "      If Upper(RTrim(&arUrl)) = &arWant Then\n" +
            "         &arSql.Close();\n" +
            "         Return RTrim(&arObj);\n" +
            "      End-If;\n" +
            "   End-While;\n" +
            "   &arSql.Close();\n" +
            "   Return \"\";\n" +
            "End-Function;\n\n" +
            // The cref (other than &self) whose URL is the iScript's s/REC.FIELD.EVENT.FUNCTION, or "".
            "Function ArIScriptUrlUser(&portal As string, &self As string, &rec As string, &fld As string, &evt As string, &fn As string) Returns string\n" +
            "   Local SQL &arSql = CreateSQL(\"SELECT PORTAL_OBJNAME, PORTAL_URLTEXT FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_URI_SEG1 = :2 AND PORTAL_URI_SEG2 = :3 AND PORTAL_URI_SEG3 = :4 AND PORTAL_URI_SEG4 = :5 AND PORTAL_OBJNAME <> :6\", &portal, &rec, &fld, &evt, &fn, &self);\n" +
            "   Local string &arObj, &arUrl;\n" +
            "   Local string &arWant = Upper(\"s/\" | &rec | \".\" | &fld | \".\" | &evt | \".\" | &fn);\n" +
            "   While &arSql.Fetch(&arObj, &arUrl)\n" +
            "      If Upper(RTrim(&arUrl)) = &arWant Then\n" +
            "         &arSql.Close();\n" +
            "         Return RTrim(&arObj);\n" +
            "      End-If;\n" +
            "   End-While;\n" +
            "   &arSql.Close();\n" +
            "   Return \"\";\n" +
            "End-Function;\n\n" +
            // The web library program (record field PeopleCode) an iScript is in.
            "Function ArWebProgramCount(&rec As string, &fld As string, &evt As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM PSPCMPROG WHERE OBJECTID1 = 1 AND OBJECTVALUE1 = :1 AND OBJECTID2 = 2 AND OBJECTVALUE2 = :2 AND OBJECTVALUE3 = :3\", &rec, &fld, &evt, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            // Whether the cref's stored URL has a query (?...): a target change would drop it. The URL is a CLOB: compared here.
            "Function ArUrlHasQuery(&portal As string, &name As string) Returns boolean\n" +
            "   Local SQL &arSql = CreateSQL(\"SELECT PORTAL_URLTEXT FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2\", &portal, &name);\n" +
            "   Local string &arUrl;\n" +
            "   Local boolean &arQuery = False;\n" +
            "   If &arSql.Fetch(&arUrl) Then\n" +
            "      &arQuery = (Find(\"?\", &arUrl) > 0);\n" +
            "   End-If;\n" +
            "   &arSql.Close();\n" +
            "   Return &arQuery;\n" +
            "End-Function;\n\n" +
            // PSPRSMDEFN rows for the cref plus an extra condition: with &val, &extra uses :3 for it.
            "Function ArCrefCount(&portal As string, &name As string, &extra As string, &val As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   If All(&val) Then\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2\" | &extra, &portal, &name, &val, &n);\n" +
            "   Else\n" +
            "      SQLExec(\"SELECT COUNT(*) FROM PSPRSMDEFN WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2\" | &extra, &portal, &name, &n);\n" +
            "   End-If;\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArPermCount(&portal As string, &name As string, &perm As string, &ptype As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM PSPRSMPERM WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2 AND PORTAL_PERMNAME = :3 AND PORTAL_PERMTYPE = :4\", &portal, &name, &perm, &ptype, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArAttrCount(&table As string, &portal As string, &name As string, &attr As string) Returns integer\n" +
            "   Local integer &n;\n" +
            "   SQLExec(\"SELECT COUNT(*) FROM \" | &table | \" WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2 AND PORTAL_ATTR_NAM = :3\", &portal, &name, &attr, &n);\n" +
            "   Return &n;\n" +
            "End-Function;\n\n" +
            "Function ArAttrValue(&table As string, &portal As string, &name As string, &attr As string) Returns string\n" +
            "   Local string &v;\n" +
            "   SQLExec(\"SELECT PORTAL_ATTR_VAL FROM \" | &table | \" WHERE PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2 AND PORTAL_ATTR_NAM = :3\", &portal, &name, &attr, &v);\n" +
            "   Return RTrim(&v);\n" +
            "End-Function;\n\n";

        /// <summary>
        /// The catch of a save or delete function: an exception after the manager call (&amp;saved set) says so, because the
        /// save committed and the read-back didn't finish.
        /// </summary>
        internal const string SavedCatch =
            "   catch Exception &e\n" +
            "      If &saved Then\n         Return \"ERR: " + ManagedApplier.SavedMarker + " \" | &e.ToString();\n      End-If;\n" +
            "      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n";

        private static string SaveProgram(CrefChange c)
        {
            string P = S(c.Portal), N = S(c.Name), display = $"{c.Portal}/{c.Name}";
            var f = new StringBuilder(Functions());
            f.Append("Function ArSaveCref() Returns string\n");
            f.Append("   Local %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager &m = create %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager();\n");
            f.Append("   Local %metadata:PortalRegStructDefn:PortalRegStructDefn &d;\n");
            f.Append("   Local object &row, &val;\n   Local integer &i;\n   Local integer &found = 0;\n   Local string &key, &user;\n   Local boolean &saved = False;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            // Every check and lookup comes before the save: it commits, and the manager's errors are popups.
            f.Append(c.IsNew
                ? $"      If ArCrefCount({P}, {N}, \"\", \"\") > 0 Then\n         Return \"ERR: content reference {display} already exists\";\n      End-If;\n"
                : $"      If ArCrefCount({P}, {N}, \"\", \"\") = 0 Then\n         Return \"ERR: content reference {display} isn't in PSPRSMDEFN\";\n      End-If;\n");
            if (c.Parent != null)
                f.Append($"      If SecCount2(\"PSPRSMDEFN\", \"PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'F' AND PORTAL_OBJNAME = :2\", {P}, {S(c.Parent)}) = 0 Then\n" +
                         $"         Return \"ERR: folder {c.Parent} isn't in portal {c.Portal}\";\n      End-If;\n");
            // A stored URL with a query (planning refuses it; re-checked here, before the save).
            if (!c.IsNew && (c.Target != null || c.Script != null))
                f.Append($"      If ArUrlHasQuery({P}, {N}) Then\n         Return \"ERR: the stored URL of content reference {display} has a query (?...); an apply can't keep it, retarget it in PIA (nothing was saved)\";\n      End-If;\n");
            if (c.Target is { } t)
            {
                f.Append($"      &user = ArUrlUser({P}, {N}, {S(t.Menu)}, {S(t.Component)}, {S(t.Market)});\n");
                f.Append($"      If All(&user) Then\n         Return \"ERR: {t.Url} is already used by content reference \" | &user | \" (nothing was saved)\";\n      End-If;\n");
                f.Append($"      If SecCount2(\"PSPNLGRPDEFN\", \"PNLGRPNAME = :1 AND MARKET = :2\", {S(t.Component)}, {S(t.Market)}) = 0 Then\n" +
                         $"         Return \"ERR: component {t.Component}.{t.Market} doesn't exist (nothing was saved)\";\n      End-If;\n");
                // GBL is also stored as a blank market (planning treats both as GBL).
                string marketIs = t.Market == DefaultMarket ? $"(MARKET = '{DefaultMarket}' OR MARKET = ' ')" : $"MARKET = '{t.Market}'";
                f.Append($"      If SecCount2(\"PSMENUITEM\", \"MENUNAME = :1 AND PNLGRPNAME = :2 AND {marketIs}\", {S(t.Menu)}, {S(t.Component)}) = 0 Then\n" +
                         $"         Return \"ERR: no item of menu {t.Menu} opens {t.Component}.{t.Market} (nothing was saved)\";\n      End-If;\n");
            }
            if (c.Script is { } ps)
            {
                f.Append($"      &user = ArIScriptUrlUser({P}, {N}, {S(ps.Record)}, {S(ps.Field)}, {S(ps.Event)}, {S(ps.Function)});\n");
                f.Append($"      If All(&user) Then\n         Return \"ERR: \" | {S(ps.Url)} | \" is already used by content reference \" | &user | \" (nothing was saved)\";\n      End-If;\n");
                f.Append($"      If ArWebProgramCount({S(ps.Record)}, {S(ps.Field)}, {S(ps.Event)}) = 0 Then\n" +
                         $"         Return \"ERR: web library program \" | {S(ps.Program)} | \" doesn't exist (apply its PeopleCode first; nothing was saved)\";\n      End-If;\n");
            }
            foreach (var p in c.AddPerms)
                f.Append(p.Type == "R"
                    ? $"      If SecCount1(\"PSROLEDEFN\", \"ROLENAME = :1\", {S(p.Name)}) = 0 Then\n         Return \"ERR: role {p.Name.Replace("\"", "")} doesn't exist (nothing was saved)\";\n      End-If;\n"
                    : $"      If SecCount1(\"PSCLASSDEFN\", \"CLASSID = :1\", {S(p.Name)}) = 0 Then\n         Return \"ERR: permission list {p.Name.Replace("\"", "")} doesn't exist (nothing was saved)\";\n      End-If;\n");

            if (c.IsNew)
            {
                f.Append("      &d = &m.CreateDefn();\n");
                f.Append($"      SecSet(&d, \"PortalName\", {P});\n");
                f.Append("      SecSet(&d, \"RefType\", \"C\");\n");
                f.Append($"      SecSet(&d, \"ObjName\", {N});\n");
                f.Append("      SecSet(&d, \"LanguageCd\", \"ENG\");\n");
                f.Append($"      SecSet(&d, \"PrntObjName\", {S(c.Parent!)});\n");
                f.Append($"      SecSet(&d, \"SeqNum\", {c.Sequence ?? 1});\n");
                f.Append($"      SecSet(&d, \"LabelName\", {S(c.Label!)});\n");
                f.Append($"      SecSet(&d, \"Descr\", {S(c.Description ?? c.Label!)});\n");
                f.Append("      SecSet(&d, \"CntPrvName\", \"LOCAL_NODE\");\n");
                f.Append("      SecSet(&d, \"CrefUsageType\", \"TARG\");\n");
                f.Append("      SecSet(&d, \"CrefTemplateType\", \"HTML\");\n");
                f.Append("      SecSet(&d, \"CrefStorageType\", \"RMTE\");\n");
                f.Append($"      SecSet(&d, \"CrefURLType\", {S(c.UrlType!)});\n");
                f.Append($"      SecSet(&d, \"TemplateName\", {S(c.TemplateName!)});\n");
                f.Append("      SecSet(&d, \"EffectiveDate\", %Date);\n");
                f.Append("      SecSet(&d, \"CreationDate\", %Date);\n");
                f.Append("      SecSet(&d, \"OperID\", %OperatorId);\n");
                f.Append($"      SecSet(&d, \"Product\", {S(c.Product!)});\n");
                f.Append($"      SecSet(&d, \"IsPublic\", {(c.Public == true ? 1 : 0)});\n");
                AppendTarget(f, c);
                f.Append($"      SecSet(&d, \"IsVisible\", {B(c.Visible ?? true)});\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate({Key(c.Portal, c.Name)});\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (content reference {display}) returned nothing\";\n      End-If;\n");
                if (c.Parent != null) f.Append($"      SecSet(&d, \"PrntObjName\", {S(c.Parent)});\n");
                if (c.Label != null) f.Append($"      SecSet(&d, \"LabelName\", {S(c.Label)});\n");
                if (c.Description != null) f.Append($"      SecSet(&d, \"Descr\", {S(c.Description)});\n");
                if (c.Sequence != null) f.Append($"      SecSet(&d, \"SeqNum\", {c.Sequence});\n");
                if (c.Public != null) f.Append($"      SecSet(&d, \"IsPublic\", {(c.Public.Value ? 1 : 0)});\n");
                if (c.UrlType != null) f.Append($"      SecSet(&d, \"CrefURLType\", {S(c.UrlType)});\n");
                AppendTarget(f, c);
                if (c.Visible != null) f.Append($"      SecSet(&d, \"IsVisible\", {B(c.Visible.Value)});\n");
            }

            AppendRows(f, c.AddPerms, c.RemovePerms, c.RemoveAttrs, c.AddAttrs);
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr | \" (nothing was saved)\";\n      End-If;\n");
            // The one save. It commits the open transaction.
            f.Append(c.IsNew
                ? $"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (content reference {display}) returned False\";\n      End-If;\n"
                : $"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (content reference {display}) returned False\";\n      End-If;\n");
            f.Append("      &saved = True;\n");

            // Read-back (after the save, which already committed: a mismatch says so). Blank text is stored as one space.
            const string Saved = ManagedApplier.SavedMarker;
            void DefnIs(string column, string? value)
            {
                if (value == null) return;
                f.Append(value.Length == 0
                    ? $"      If ArCrefCount({P}, {N}, \" AND {column} = ' '\", \"\") = 0 Then\n"
                    : $"      If ArCrefCount({P}, {N}, \" AND {column} = :3\", {S(value)}) = 0 Then\n");
                f.Append($"         Return \"ERR: {Saved} PSPRSMDEFN.{column} isn't what was written\";\n      End-If;\n");
            }
            void DefnNumber(string column, int? value)
            {
                if (value == null) return;
                f.Append($"      If ArCrefCount({P}, {N}, \" AND {column} = {value}\", \"\") = 0 Then\n" +
                         $"         Return \"ERR: {Saved} PSPRSMDEFN.{column} isn't {value}\";\n      End-If;\n");
            }
            f.Append($"      If ArCrefCount({P}, {N}, \"\", \"\") = 0 Then\n         Return \"ERR: {Saved} content reference {display} isn't in PSPRSMDEFN after the save\";\n      End-If;\n");
            DefnIs("PORTAL_PRNTOBJNAME", c.Parent);
            DefnIs("PORTAL_LABEL", c.Label);
            DefnIs("DESCR254", c.IsNew ? c.Description ?? c.Label : c.Description);
            DefnNumber("PORTAL_SEQ_NUM", c.Sequence);
            DefnNumber("PORTAL_ISPUBLIC", c.Public == null ? null : c.Public.Value ? 1 : 0);
            if (c.Target is { } rt)
            {
                DefnIs("PORTAL_URI_SEG1", rt.Menu);
                DefnIs("PORTAL_URI_SEG2", rt.Component);
                DefnIs("PORTAL_URI_SEG3", rt.Market);
                // A switch from an iScript blanks the fourth segment.
                if (!c.IsNew && c.UrlType != null) DefnIs("PORTAL_URI_SEG4", "");
                f.Append($"      If ArUrlUser({P}, \" \", {S(rt.Menu)}, {S(rt.Component)}, {S(rt.Market)}) <> {N} Then\n" +
                         $"         Return \"ERR: {Saved} PSPRSMDEFN.PORTAL_URLTEXT isn't {rt.Url}\";\n      End-If;\n");
            }
            if (c.Script is { } rs)
            {
                DefnIs("PORTAL_URI_SEG1", rs.Record);
                DefnIs("PORTAL_URI_SEG2", rs.Field);
                DefnIs("PORTAL_URI_SEG3", rs.Event);
                DefnIs("PORTAL_URI_SEG4", rs.Function);
                f.Append($"      If ArIScriptUrlUser({P}, \" \", {S(rs.Record)}, {S(rs.Field)}, {S(rs.Event)}, {S(rs.Function)}) <> {N} Then\n" +
                         $"         Return \"ERR: {Saved} PSPRSMDEFN.PORTAL_URLTEXT isn't \" | {S(rs.Url)};\n      End-If;\n");
            }
            DefnIs("PORTAL_CREF_URLT", c.UrlType);
            foreach (var p in c.AddPerms)
                f.Append($"      If ArPermCount({P}, {N}, {S(p.Name)}, {S(p.Type)}) = 0 Then\n         Return \"ERR: {Saved} PSPRSMPERM has no row for {p.Display.Replace("\"", "")}\";\n      End-If;\n");
            foreach (var p in c.RemovePerms)
                f.Append($"      If ArPermCount({P}, {N}, {S(p.Name)}, {S(p.Type)}) > 0 Then\n         Return \"ERR: {Saved} PSPRSMPERM still has {p.Display.Replace("\"", "")}\";\n      End-If;\n");
            foreach (var a in c.RemoveAttrs.Where(r => !c.AddAttrs.Any(n => n.Name == r.Name)))
                f.Append($"      If ArAttrCount(\"{a.Table}\", {P}, {N}, {S(a.Name)}) > 0 Then\n         Return \"ERR: {Saved} {a.Table} still has \" | {S(a.Name)};\n      End-If;\n");
            foreach (var a in c.AddAttrs)
                f.Append($"      If ArAttrValue(\"{a.Table}\", {P}, {N}, {S(a.Name)}) <> RTrim({S(a.Value)}) Then\n         Return \"ERR: {Saved} {a.Table}.\" | {S(a.Name)} | \" isn't what was written\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved content reference {display}\";\n");
            f.Append(SavedCatch);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(c.IsNew ? "create" : "update")} content reference {display}", "ArSaveCref()");
            return MetadataTemplates.BuildProgram(new[] { "PortalRegStructDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }

        /// <summary>
        /// Program lines (inside the save function, before the save) that remove and add the definition's <c>Permission</c> rows
        /// and <c>SysAttr</c> / <c>Attr</c> rows on <c>&amp;d</c>; a row to remove that isn't there returns ERR before the save.
        /// Shared by content references and folders.
        /// </summary>
        internal static void AppendRows(StringBuilder f, List<Perm> addPerms, List<Perm> removePerms, List<Attr> removeAttrs, List<Attr> addAttrs)
        {
            // Permission rows: remove (one pass from the last row down), then add.
            if (removePerms.Count > 0)
            {
                f.Append("      &found = 0;\n");
                f.Append("      For &i = &d.Count_Permission To 1 Step - 1\n");
                f.Append("         &row = &d.Get_Permission(&i);\n");
                f.Append("         &key = RTrim(SecGet(&row, \"PermType\")) | \".\" | RTrim(SecGet(&row, \"PermName\"));\n");
                f.Append("         Evaluate &key\n");
                foreach (var p in removePerms)
                    f.Append($"         When {S(p.Key)}\n            &d.Delete_Permission(&i);\n            &found = &found + 1;\n            Break;\n");
                f.Append("         End-Evaluate;\n      End-For;\n");
                f.Append($"      If &found < {removePerms.Count} Then\n         Return \"ERR: found \" | &found | \" of the {removePerms.Count} security rows to remove (re-sync it; nothing was saved)\";\n      End-If;\n");
            }
            foreach (var p in addPerms)
            {
                f.Append("      &row = &d.Append_Permission(&d.Count_Permission);\n");
                f.Append($"      SecSet(&row, \"PermName\", {S(p.Name)});\n");
                f.Append($"      SecSet(&row, \"PermType\", {S(p.Type)});\n");
            }

            // Attribute rows: a changed value is removed and added again.
            foreach (bool system in new[] { true, false })
            {
                var remove = removeAttrs.Where(a => a.System == system).ToList();
                if (remove.Count == 0) continue;
                string child = system ? "SysAttr" : "Attr";
                f.Append("      &found = 0;\n");
                f.Append($"      For &i = &d.Count_{child} To 1 Step - 1\n");
                f.Append($"         &row = &d.Get_{child}(&i);\n");
                f.Append("         Evaluate Upper(RTrim(SecGet(&row, \"AttrName\")))\n");
                foreach (var a in remove)
                    f.Append($"         When {S(a.Name)}\n            &d.Delete_{child}(&i);\n            &found = &found + 1;\n            Break;\n");
                f.Append("         End-Evaluate;\n      End-For;\n");
                f.Append($"      If &found < {remove.Count} Then\n         Return \"ERR: found \" | &found | \" of the {remove.Count} {(system ? "system " : "")}attributes to remove (re-sync it; nothing was saved)\";\n      End-If;\n");
            }
            foreach (var a in addAttrs)
            {
                string child = a.System ? "SysAttr" : "Attr";
                f.Append($"      &row = &d.Append_{child}(&d.Count_{child});\n");
                f.Append($"      SecSet(&row, \"AttrName\", {S(a.Name)});\n");
                if (!a.System && a.Label.Length > 0) f.Append($"      SecSet(&row, \"AttrNameDsply\", {S(a.Label)});\n");
                f.Append("      &val = &row.Append_AttrValue(0);\n");
                f.Append("      SecSet(&val, \"AttrSeqNbr\", 1);\n");
                f.Append($"      SecSet(&val, \"AttrValue\", {S(a.Value)});\n");
            }
        }

        /// <summary>The URI segments and URL of a new or changed target (component: 3 segments, c/...; iScript: 4, s/...).</summary>
        private static void AppendTarget(StringBuilder f, CrefChange c)
        {
            if (c.Target is { } t)
            {
                f.Append($"      SecSet(&d, \"URISeg1\", {S(t.Menu)});\n");
                f.Append($"      SecSet(&d, \"URISeg2\", {S(t.Component)});\n");
                f.Append($"      SecSet(&d, \"URISeg3\", {S(t.Market)});\n");
                // A switch from an iScript leaves no fourth segment behind.
                if (!c.IsNew && c.UrlType != null) f.Append("      SecSet(&d, \"URISeg4\", \" \");\n");
                f.Append($"      SecSet(&d, \"URLLogical\", {S(t.Url)});\n");
            }
            if (c.Script is { } s)
            {
                f.Append($"      SecSet(&d, \"URISeg1\", {S(s.Record)});\n");
                f.Append($"      SecSet(&d, \"URISeg2\", {S(s.Field)});\n");
                f.Append($"      SecSet(&d, \"URISeg3\", {S(s.Event)});\n");
                f.Append($"      SecSet(&d, \"URISeg4\", {S(s.Function)});\n");
                f.Append($"      SecSet(&d, \"URLLogical\", {S(s.Url)});\n");
            }
        }

        private static string DeleteProgram(string portal, string name)
        {
            string P = S(portal), N = S(name), display = $"{portal}/{name}";
            var f = new StringBuilder(Functions());
            f.Append("Function ArDeleteCref() Returns string\n");
            f.Append("   Local %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager &m = create %metadata:PortalRegStructDefn:PortalRegStructDefn_Manager();\n");
            f.Append("   Local boolean &saved = False;\n");
            f.Append("   try\n");
            f.Append($"      If Not &m.DeleteDefn({Key(portal, name)}) Then\n         Return \"ERR: DeleteDefn (content reference {display}) returned False\";\n      End-If;\n");
            f.Append("      &saved = True;\n");
            // The delete committed: a read-back failure after it says so.
            f.Append($"      If ArCrefCount({P}, {N}, \"\", \"\") > 0 Then\n         Return \"ERR: {ManagedApplier.SavedMarker} content reference {display} is still in PSPRSMDEFN\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSPRSMPERM\", \"PORTAL_NAME = :1 AND PORTAL_REFTYPE = 'C' AND PORTAL_OBJNAME = :2\", {P}, {N}) > 0 Then\n" +
                     $"         Return \"ERR: {ManagedApplier.SavedMarker} PSPRSMPERM still has rows for {display}\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted content reference {display}\";\n");
            f.Append(SavedCatch);
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete content reference {display}", "ArDeleteCref()");
            return MetadataTemplates.BuildProgram(new[] { "PortalRegStructDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
