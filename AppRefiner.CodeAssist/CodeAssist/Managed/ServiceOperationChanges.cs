using AppRefiner.Database;
using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using AppRefiner.ProjectSync.Handlers;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// REST provider service operations from <c>integration_broker/service_operations/NAME.yaml</c>. One Apply runs up to
    /// four managers: OperationDefn (the operation, its URI templates, the service it's in), OperationVersionDefn (each
    /// version's request, response and fault messages), OperationHandlerDefn (each OnRequest app class handler) and
    /// RoutingDefn (the any-to-local routing; one is added when the file has none). Each step makes the definition match
    /// the file whether or not an earlier step already created it, so it doesn't depend on what OperationDefn's save
    /// writes for its children. <c>security</c> is read-only: permission lists grant access.
    /// Not yet: SOAP and REST consumer operations, and removing versions, handlers or routings from an operation.
    /// </summary>
    public sealed class ServiceOperationChanges : IManagedDefinition
    {
        private static readonly string[] Methods = { "GET", "POST", "PUT", "DELETE", "PATCH", "HEAD" };

        public string Kind => "service operation";

        public bool Owns(string path) => NameOf(path) != null;

        public string? OpenTarget(string name) => null;

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.ServiceOperation,
            ObjectTypeName = "Service Operation",
            Keys = new List<LiveProjectKey> { new(139, name) },
        } : null;

        public static string? NameOf(string path) => ManagedSql.NameIn(path, "integration_broker", "service_operations");

        public static string PathFor(string name) => IbRefs.OperationPath(name);

        public static bool Exists(IDataManager dm, string name) => ManagedSql.Exists(dm, "PSOPERATION", new[] { "IB_OPERATIONNAME" }, name);

        /// <summary>Default routing name for an operation: NAME_RT, shortened to fit 30 characters.</summary>
        public static string DefaultRoutingName(string op) => (op.Length > 27 ? op[..27] : op) + "_RT";

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a service operation file.");
            var plan = new ManagedPlan(this, name, context.Action);
            if (!ManagedSql.ParseBoth(plan, context, $"{name}.yaml", out IbServiceOperationDocument? before, out IbServiceOperationDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = Exists(dm, name);
            if (context.Action == ManagedAction.Delete) return PlanDelete(plan, context, name, exists);

            var old = before ?? new IbServiceOperationDocument();
            var op = after!;
            bool isNew = context.Action == ManagedAction.Create;
            if (isNew)
            {
                if (exists)
                {
                    plan.Problems.Add($"Service operation {name} already exists. Get it (get_definition service_operation:{name}) and edit that instead.");
                    return plan;
                }
                if (op.ServiceOperation.Length > 0 && !op.ServiceOperation.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"service_operation: is {op.ServiceOperation} but the file is {PathFor(name)}. Make them the same.");
                if (NameLimits.TooLong((PSCLASSID)139, name) is { } tooLong) plan.Problems.Add(tooLong);
                if (op.Security != null) plan.Warnings.Add("security is read-only: grant access in a permission list (permission_lists/X.yaml, service_operations).");
            }
            else
            {
                if (!exists)
                {
                    plan.Problems.Add($"Service operation {name} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
                if (Yaml(op.Security) != Yaml(old.Security))
                    plan.Problems.Add("security is read-only: access is granted in permission lists (permission_lists/X.yaml, service_operations). Put it back.");
                if (!Same(op.Service, old.Service)) plan.Problems.Add("service: moving an operation to another service isn't supported. Put it back.");
                if (!Same(op.Rest?.Method, old.Rest?.Method)) plan.Problems.Add("rest.method: an operation's method isn't changed. Put it back, or make a new operation.");
                foreach (var v in old.Versions ?? new())
                    if (!(op.Versions ?? new()).Any(n => Same(n.Version, v.Version))) plan.Problems.Add($"versions: removing {v.Version} isn't supported yet. Put it back.");
                foreach (var h in old.Handlers ?? new())
                    if (!(op.Handlers ?? new()).Any(n => Same(n.Name, h.Name))) plan.Problems.Add($"handlers: removing {h.Name} isn't supported yet. Put it back.");
                foreach (var r in old.Routings ?? new())
                    if (!(op.Routings ?? new()).Any(n => Same(n.Name, r.Name))) plan.Problems.Add($"routings: removing {r.Name} isn't supported yet. Put it back.");
            }

            // What the operation is.
            string type = (op.Type ?? (op.Rest != null ? "rest_provider" : "")).Trim().ToLowerInvariant();
            if (type != "rest_provider")
                plan.Problems.Add($"type: AppRefiner makes REST provider operations (type: rest_provider); this is {(type.Length == 0 ? "not set" : type)}.");
            string method = (op.Rest?.Method ?? "").Trim().ToUpperInvariant();
            if (!Methods.Contains(method)) plan.Problems.Add($"rest.method: give the HTTP method ({string.Join(", ", Methods)}).");
            if ((op.Routing ?? "synchronous").Trim().ToLowerInvariant() != "synchronous")
                plan.Problems.Add("routing: REST operations are synchronous (routing: synchronous).");
            string verification = (op.Rest?.RequireVerification ?? "none").Trim().ToLowerInvariant() switch
            {
                "none" => "N",
                "peoplesoft_token" => "P",
                "basic_authentication" => "R",
                var other => other.StartsWith("code_") ? other[5..].ToUpperInvariant() : "?",
            };
            if (verification == "?") plan.Problems.Add("rest.require_verification: none, peoplesoft_token or basic_authentication.");
            if (op.Rest?.BaseUrl != null && !Same(op.Rest.BaseUrl, old.Rest?.BaseUrl)) plan.Warnings.Add("rest.base_url isn't applied (the gateway sets it).");

            // The service it's in.
            string service = (op.Service ?? "").Trim().ToUpperInvariant();
            if (service.Length == 0) plan.Problems.Add("service: name the service this operation is in.");
            else if (!ServiceChanges.Exists(dm, service))
            {
                string path = IbRefs.ServicePath(service);
                if (context.IsChanged(path) && context.ReadFile(path) != null)
                    plan.Waiting.Add(new ManagedDependency("service", service, $"Service {service} doesn't exist yet: apply {path} first.", path));
                else plan.Problems.Add($"service: {service} doesn't exist. Create it ({path}) in the same changes, or fix the name.");
            }

            // Versions and their messages.
            var versions = op.Versions ?? new();
            if (versions.Count == 0) plan.Problems.Add("versions: an operation needs a version (e.g. v1) with its request/response messages.");
            if (versions.Any(v => string.IsNullOrWhiteSpace(v.Version))) plan.Problems.Add("versions: every version needs a version name.");
            string defaultVersion = (op.DefaultVersion ?? versions.FirstOrDefault()?.Version ?? "").Trim();
            if (versions.Count > 0 && !versions.Any(v => v.Version.Trim() == defaultVersion))
                plan.Problems.Add($"default_version: {defaultVersion} isn't one of the versions.");
            foreach (var v in versions)
                foreach (var (label, parameter) in Parameters(v))
                {
                    if (parameter.Message != null) MessageChanges.Require(plan, context, parameter.Message, $"{v.Version} {label}");
                    if (parameter.Queue != null) plan.Warnings.Add($"{v.Version} {label}: queue isn't applied (REST operations are synchronous).");
                    if (parameter.StatusCode is int code && AllowedStatusCodes(label, method) is { } allowed && !allowed.Contains(code))
                        plan.Problems.Add($"versions: {v.Version} {label} status_code {code} isn't one Integration Broker offers for a {method} {label}. " +
                                          $"Use one of {string.Join(", ", allowed)}.");
                }
            if (op.Rest?.UriDocument is { Length: > 0 } uriDocument) MessageChanges.Require(plan, context, uriDocument, "rest.uri_document");
            if ((op.Rest?.UriTemplates ?? new()).Count > 0 && op.Rest?.UriDocument == null)
                plan.Problems.Add("rest.uri_document: URI templates need the document message (MESSAGE.VERSION) that holds their {parameters}.");

            // Handlers: OnRequest app classes.
            var handlers = op.Handlers ?? new();
            if (handlers.Count == 0) plan.Warnings.Add("No handler: the operation won't do anything until it has an OnRequest handler.");
            foreach (var h in handlers)
            {
                if (string.IsNullOrWhiteSpace(h.Name)) { plan.Problems.Add("handlers: every handler needs a name."); continue; }
                if ((h.Type ?? "on_request").Trim().ToLowerInvariant() != "on_request")
                    plan.Problems.Add($"handlers: {h.Name} is {h.Type}; REST provider handlers are on_request.");
                // PSOPRHDLR.HANDLERTYPE holds ApplicationClass (no space); "Application Class" saves but the page shows no implementation.
                if (h.Implementation == null || h.Implementation.Replace(" ", "").Equals(AppClassHandlerType, StringComparison.OrdinalIgnoreCase))
                    h.Implementation = AppClassHandlerType;
                else
                    plan.Problems.Add($"handlers: {h.Name} implementation is {h.Implementation}; only {AppClassHandlerType} handlers are supported.");
                var parts = (h.AppClass ?? "").Split(':', StringSplitOptions.TrimEntries);
                if (parts.Length < 2 || parts.Length > 4 || parts.Any(p => p.Length == 0))
                {
                    plan.Problems.Add($"handlers: {h.Name} needs app_class: PACKAGE[:SUB[:SUB2]]:Class.");
                    continue;
                }
                RequireClass(plan, context, parts, h.Name);
            }
            ManagedSql.CheckLength(plan, "description", op.Description);
            ManagedSql.CheckLength(plan, "alias", op.Alias, 128);
            foreach (var v in versions) ManagedSql.CheckLength(plan, $"versions: {v.Version} description", v.Description);
            foreach (var h in handlers) ManagedSql.CheckLength(plan, $"handlers: {h.Name} description", h.Description);
            foreach (var r in op.Routings ?? new()) ManagedSql.CheckLength(plan, $"routings: {r.Name} description", r.Description);
            if (plan.Problems.Count > 0) return plan;

            // Routings: the file's, or one any-to-local routing for a new operation.
            var routings = (op.Routings ?? new()).ToList();
            // PSIBRTNGDEFN.SENDERNODENAME holds ~~ANY~~ for "any node"; a blank saves but the page shows an empty node.
            foreach (var r in routings.Concat(old.Routings ?? new()))
                if (string.IsNullOrWhiteSpace(r.From) || r.From.Trim().Trim('~').Equals("ANY", StringComparison.OrdinalIgnoreCase)) r.From = AnyNode;
            if (routings.Count == 0 && isNew)
            {
                routings.Add(new IbRoutingDocument { Name = DefaultRoutingName(name), From = AnyNode, Version = defaultVersion, Method = method });
                plan.Warnings.Add($"No routings: Apply adds {DefaultRoutingName(name)}, from any node to the default local node.");
            }

            var oldRoutings = (old.Routings ?? new()).ToDictionary(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase);
            var oldVersions = (old.Versions ?? new()).ToDictionary(v => v.Version.Trim(), StringComparer.Ordinal);
            var oldHandlers = (old.Handlers ?? new()).ToDictionary(h => h.Name.Trim(), StringComparer.OrdinalIgnoreCase);
            // REST operations are named <ALIAS>_<METHOD>, and every method's operation shares the alias <ALIAS>.
            string? alias = !string.IsNullOrWhiteSpace(op.Alias) ? op.Alias.Trim() : isNew ? DefaultAlias(name, method) : null;
            if (alias != null && method.Length > 0 && alias == name && name.EndsWith("_" + method, StringComparison.OrdinalIgnoreCase))
                plan.Warnings.Add($"alias: {alias} still has the _{method} suffix. A REST operation's alias is usually {DefaultAlias(name, method)}, shared by its GET, POST, ... operations.");
            bool opChanged = isNew || (alias != null && !Same(alias, old.Alias)) || !Same(op.Description, old.Description) || !Same(op.LongDescription, old.LongDescription) ||
                             !Same(defaultVersion, old.DefaultVersion) || !Same(op.Rest?.UriDocument, old.Rest?.UriDocument) ||
                             !Same(op.Rest?.RequireVerification, old.Rest?.RequireVerification) ||
                             Yaml(op.Rest?.UriTemplates) != Yaml(old.Rest?.UriTemplates) ||
                             versions.Any(v => !oldVersions.ContainsKey(v.Version.Trim())) || handlers.Any(h => !oldHandlers.ContainsKey(h.Name.Trim()));
            var changedVersions = versions.Where(v => isNew || !oldVersions.TryGetValue(v.Version.Trim(), out var o) || Yaml(o) != Yaml(v)).ToList();
            var changedHandlers = handlers.Where(h => isNew || !oldHandlers.TryGetValue(h.Name.Trim(), out var o) || Yaml(o) != Yaml(h)).ToList();
            var changedRoutings = routings.Where(r => isNew || !oldRoutings.TryGetValue(r.Name.Trim(), out var o) || Yaml(o) != Yaml(r)).ToList();
            if (!opChanged && changedVersions.Count == 0 && changedHandlers.Count == 0 && changedRoutings.Count == 0) return plan;

            if (isNew) plan.Operations.Add($"Create REST {method} service operation {name} in service {service} (alias {alias})");
            else if (opChanged) plan.Operations.Add($"Update service operation {name}" + (alias != null && !Same(alias, old.Alias) ? $" (alias {alias})" : ""));
            if (opChanged && (op.Rest?.UriTemplates ?? new()).Count > 0)
                plan.Operations.Add($"URI templates: {string.Join(", ", op.Rest!.UriTemplates!)} (parameters from {op.Rest.UriDocument})");
            foreach (var v in changedVersions)
                plan.Operations.Add($"Version {v.Version}: " + string.Join("; ", Parameters(v).Select(p => $"{p.Label} {p.Parameter.Message}" +
                    (p.Parameter.StatusCode is int code ? $" ({code}{(p.Parameter.ContentType != null ? ", " + p.Parameter.ContentType : "")})" : ""))));
            foreach (var h in changedHandlers) plan.Operations.Add($"Handler {h.Name}: OnRequest {h.AppClass}.{h.Method ?? "OnRequest"}");
            foreach (var r in changedRoutings) plan.Operations.Add($"Routing {r.Name}: {(r.From == AnyNode ? "any node" : r.From)} to {(string.IsNullOrWhiteSpace(r.To) ? "the default local node" : r.To)}");
            if (plan.Waiting.Count > 0) return plan;

            var f = new StringBuilder();
            var script = new MetadataTemplates.ScriptBuilder();
            if (opChanged)
            {
                f.Append(OperationFunction(name, isNew, service, method, defaultVersion, verification, alias, op, versions, handlers));
                script.Step($"{(isNew ? "create" : "update")} operation {name}", "ArSaveOperation()");
            }
            for (int i = 0; i < changedVersions.Count; i++)
            {
                f.Append(VersionFunction($"ArSaveVersion{i + 1}", name, changedVersions[i]));
                script.Step($"version {changedVersions[i].Version}", $"ArSaveVersion{i + 1}()");
            }
            for (int i = 0; i < changedHandlers.Count; i++)
            {
                f.Append(HandlerFunction($"ArSaveHandler{i + 1}", name, changedHandlers[i], handlers.IndexOf(changedHandlers[i]) + 1));
                script.Step($"handler {changedHandlers[i].Name}", $"ArSaveHandler{i + 1}()");
            }
            for (int i = 0; i < changedRoutings.Count; i++)
            {
                f.Append(RoutingFunction($"ArSaveRouting{i + 1}", name, changedRoutings[i], defaultVersion, method));
                script.Step($"routing {changedRoutings[i].Name}", $"ArSaveRouting{i + 1}()");
            }
            if (isNew)
            {
                f.Append(ServiceListFunction(name, service));
                script.Step($"service {service} lists {name}", "ArServiceLists()");
            }
            if (isNew) plan.Related.Add(IbRefs.ServicePath(service));
            plan.AfterApply = isNew ? "Grant access in a permission list (permission_lists/X.yaml, service_operations) so it can be called." : null;
            plan.Program = MetadataTemplates.BuildProgram(
                new[] { "OperationDefn", "OperationVersionDefn", "OperationHandlerDefn", "RoutingDefn", "ServiceDefn" },
                new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
            return plan;
        }

        private ManagedPlan PlanDelete(ManagedPlan plan, ManagedContext context, string name, bool exists)
        {
            if (!exists) return plan;
            var dm = context.DataManager;
            foreach (var row in ManagedSql.Rows(dm, "PSAUTHWS", new[] { "IB_OPERATIONNAME" }, new[] { name }, 50))
            {
                string list = ManagedSql.Text(row, "CLASSID");
                string path = PermissionListSyncHandler.PathFor(list);
                string? yaml = context.ReadFile(path);
                bool dropped = context.IsChanged(path) && (yaml == null || ManagedSql.TryParse(yaml, out PermissionListDocument? doc, out _) &&
                    !(doc!.ServiceOperations ?? new()).Any(s => s.ServiceOperation.Trim().Equals(name, StringComparison.OrdinalIgnoreCase)));
                if (dropped) plan.Waiting.Add(new ManagedDependency("permission list", list, $"Permission list {list} still grants {name}: apply the change to {path} first.", path));
                else plan.Problems.Add($"Permission list {list} grants {name}. Remove it there ({path}, service_operations) in the same changes.");
            }
            if (plan.Problems.Count > 0 || plan.Waiting.Count > 0) return plan;

            var f = new StringBuilder();
            var script = new MetadataTemplates.ScriptBuilder();
            var routings = ManagedSql.Rows(dm, "PSIBRTNGDEFN", new[] { "IB_OPERATIONNAME" }, new[] { name }, 50);
            int n = 0;
            foreach (var r in routings)
            {
                string routing = ManagedSql.Text(r, "ROUTINGDEFNNAME");
                string effdt = DateOnly(ManagedSql.Text(r, "EFFDT"));
                f.Append(DeleteStep($"ArDelete{++n}", $"create %metadata:Key(142, {S(routing)}, 21, {S(effdt)})", "RoutingDefn",
                    "PSIBRTNGDEFN", "ROUTINGDEFNNAME = :1", routing, $"routing {routing}"));
                script.Step($"delete routing {routing}", $"ArDelete{n}()");
            }
            foreach (var h in ManagedSql.Rows(dm, "PSOPRHDLR", new[] { "IB_OPERATIONNAME" }, new[] { name }, 50))
            {
                string handler = ManagedSql.Text(h, "HANDLERNAME");
                f.Append(DeleteStep($"ArDelete{++n}", $"create %metadata:Key(139, {S(name)}, 140, {S(handler)})", "OperationHandlerDefn",
                    "PSOPRHDLR", $"IB_OPERATIONNAME = '{Literal(name)}' AND HANDLERNAME = :1", handler, $"handler {handler}"));
                script.Step($"delete handler {handler}", $"ArDelete{n}()");
            }
            foreach (var v in ManagedSql.Rows(dm, "PSOPRVERDFN", new[] { "IB_OPERATIONNAME" }, new[] { name }, 50))
            {
                string version = ManagedSql.Text(v, "VERSIONNAME");
                f.Append(DeleteStep($"ArDelete{++n}", $"create %metadata:Key(139, {S(name)}, 141, {S(version)})", "OperationVersionDefn",
                    "PSOPRVERDFN", $"IB_OPERATIONNAME = '{Literal(name)}' AND VERSIONNAME = :1", version, $"version {version}"));
                script.Step($"delete version {version}", $"ArDelete{n}()");
            }
            f.Append(DeleteStep($"ArDelete{++n}", $"create %metadata:Key(139, {S(name)})", "OperationDefn",
                "PSOPERATION", "IB_OPERATIONNAME = :1", name, $"operation {name}"));
            script.Step($"delete operation {name}", $"ArDelete{n}()");
            foreach (var row in ManagedSql.Rows(dm, "PSSERVICEOPR", new[] { "IB_OPERATIONNAME" }, new[] { name }, 10))
                plan.Related.Add(IbRefs.ServicePath(ManagedSql.Text(row, "IB_SERVICENAME")));
            plan.Operations.Add($"Delete service operation {name}" + (routings.Count > 0 ? $", its versions, handlers and {routings.Count} routing(s)" : ", its versions and handlers"));
            plan.Program = MetadataTemplates.BuildProgram(new[] { "OperationDefn", "OperationVersionDefn", "OperationHandlerDefn", "RoutingDefn" },
                new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
            return plan;
        }

        /// <summary>A delete step that's OK when the row is already gone (an earlier delete may take children with it).</summary>
        private static string DeleteStep(string fn, string key, string manager, string table, string where, string bind, string what) =>
            $"Function {fn}() Returns string\n" +
            $"   Local %metadata:{manager}:{manager}_Manager &m = create %metadata:{manager}:{manager}_Manager();\n" +
            "   try\n" +
            $"      If SecCount1(\"{table}\", \"{where}\", {S(bind)}) = 0 Then\n         Return \"OK: {what} is already gone\";\n      End-If;\n" +
            $"      If Not &m.DeleteDefn({key}) Then\n         Return \"ERR: DeleteDefn ({what}) returned False\";\n      End-If;\n" +
            $"      If SecCount1(\"{table}\", \"{where}\", {S(bind)}) > 0 Then\n         Return \"ERR: {what} is still in {table}\";\n      End-If;\n" +
            $"      Return \"OK: deleted {what}\";\n" +
            "   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n";

        private static string DateOnly(string value) =>
            DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
                ? d.ToString("yyyy-MM-dd") : value.Length >= 10 ? value[..10] : value;

        /// <summary>
        /// The status codes the service operation page offers (IB_SRVPARMT_VW.IB_MSGDSCODE FieldFormula fillStatusCode,
        /// read on 8.63): another value saves but shows as invalid. Null: no list (request).
        /// </summary>
        internal static int[]? AllowedStatusCodes(string label, string method) => label switch
        {
            "response" => new[] { 200, 202, 204, 205, 206, 207 }
                .Concat(method == "POST" ? new[] { 201 } : method == "GET" ? new[] { 203 } : Array.Empty<int>()).OrderBy(c => c).ToArray(),
            "fault" => new[] { 400, 403, 404, 405, 406, 409, 410, 411, 412, 415, 416, 417, 422, 423 },
            _ => null,
        };

        private static IEnumerable<(string Label, IbParameterDocument Parameter)> Parameters(IbVersionDocument v)
        {
            if (v.Request != null) yield return ("request", v.Request);
            if (v.Response != null) yield return ("response", v.Response);
            if (v.Fault != null) yield return ("fault", v.Fault);
        }

        private static string ParameterName(string label) => label switch
        {
            "request" => "REQUEST",
            "response" => "RESPONSE",
            _ => "Z_FAULT",
        };

        /// <summary>The handler's class must exist, or the agent's class file must be there to create it (then this waits).</summary>
        private static void RequireClass(ManagedPlan plan, ManagedContext context, string[] parts, string handler)
        {
            var packages = parts[..^1].ToList();
            string cls = parts[^1];
            string classQp = AppClassChanges.ClassQualifyPath(packages, packages.Count - 1);
            if (AppClassChanges.ClassExists(context.DataManager, packages[0], classQp, cls)) return;
            string path = SyncPaths.Relative(new[] { "app_packages" }.Concat(packages).Append(cls + ".pcode").ToArray());
            if (context.IsChanged(path) && context.ReadFile(path) != null)
                plan.Waiting.Add(new ManagedDependency("application class", string.Join(":", parts),
                    $"Handler {handler}: class {string.Join(":", parts)} doesn't exist yet: apply {path} first (Apply creates the class).", path));
            else
                plan.Problems.Add($"Handler {handler}: class {string.Join(":", parts)} doesn't exist. Write it ({path}) in the same changes, or fix app_class.");
        }

        /// <summary>Text inside a SQL '...' literal that is itself inside a PeopleCode "..." string.</summary>
        private static string Literal(string value) => value.Replace("'", "''").Replace("\"", "\"\"");

        private static bool Same(string? a, string? b) => (a ?? "").Trim() == (b ?? "").Trim();

        private static string Yaml(object? value) => value == null ? "" : SyncYaml.Serializer.Serialize(value);

        private static string S(string value) => MetadataTemplates.Str(value);

        /// <summary>The alias a REST operation named ALIAS_METHOD shares with its other methods: ALIAS.</summary>
        /// <summary>PSOPRHDLR.HANDLERTYPE for an app class handler (as delivered handlers store it).</summary>
        internal const string AppClassHandlerType = "ApplicationClass";
        /// <summary>PSIBRTNGDEFN.SENDERNODENAME for a routing from any node.</summary>
        internal const string AnyNode = "~~ANY~~";

        internal static string DefaultAlias(string name, string method) =>
            method.Length > 0 && name.Length > method.Length + 1 && name.EndsWith("_" + method, StringComparison.OrdinalIgnoreCase)
                ? name[..^(method.Length + 1)] : name;

        private static string OperationFunction(string name, bool isNew, string service, string method, string defaultVersion, string verification,
            string? alias, IbServiceOperationDocument op, List<IbVersionDocument> versions, List<IbHandlerDocument> handlers)
        {
            var f = new StringBuilder();
            f.Append("Function ArSaveOperation() Returns string\n");
            f.Append("   Local %metadata:OperationDefn:OperationDefn_Manager &m = create %metadata:OperationDefn:OperationDefn_Manager();\n");
            f.Append("   Local %metadata:OperationDefn:OperationDefn &d;\n   Local object &row;\n   Local integer &i;\n   Local boolean &isNew, &found;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            // Exists already when re-applied after a partial failure was rolled back? No: a failure rolls back. Created here, or updated.
            f.Append($"      &isNew = (SecCount1(\"PSOPERATION\", \"IB_OPERATIONNAME = :1\", {S(name)}) = 0);\n");
            f.Append("      If &isNew Then\n");
            if (!isNew) f.Append($"         Return \"ERR: operation {name} isn't in the database\";\n");
            f.Append($"         &d = &m.CreateDefn();\n         &d.Operationname = {S(name)};\n");
            f.Append("      Else\n");
            f.Append($"         &d = &m.GetDefnToUpdate(create %metadata:Key(139, {S(name)}));\n");
            f.Append($"         If None(&d) Then\n            Return \"ERR: GetDefnToUpdate (operation {name}) returned nothing\";\n         End-If;\n");
            f.Append("      End-If;\n");
            f.Append($"      &d.Servicename = {S(service)};\n      &d.Defaultversion = {S(defaultVersion)};\n      &d.RestService = 2;\n");
            f.Append($"      &d.Restmethod = {S(method)};\n      &d.Rtngtype = \"S\";\n      &d.RequestStatus = {S(verification)};\n");
            if (alias != null) f.Append($"      &d.Ib_aliasname = {S(alias)};\n");
            var (uriMessage, uriVersion) = op.Rest?.UriDocument is { Length: > 0 } uri ? IbRefs.Message(uri) : ("", "");
            f.Append($"      &d.Messagename = {S(uriMessage.Length > 0 ? uriMessage : " ")};\n      &d.Messageversion = {S(uriVersion.Length > 0 ? uriVersion : " ")};\n");
            f.Append($"      &d.Descr = {S(ManagedSql.Normalize(op.Description))};\n      &d.Descrlong = {S(ManagedSql.Normalize(op.LongDescription))};\n");
            // URI templates: rebuilt in order.
            f.Append("      For &i = &d.Count_Operationuritemplate To 1 Step - 1\n         &d.Delete_Operationuritemplate(&i);\n      End-For;\n");
            int seq = 0;
            foreach (string template in op.Rest?.UriTemplates ?? new())
            {
                seq++;
                f.Append("      &row = &d.Append_Operationuritemplate(&d.Count_Operationuritemplate);\n");
                f.Append($"      SecSet(&row, \"URISeq\", {seq});\n      SecSet(&row, \"URITemplate\", {S(template)});\n");
            }
            foreach (var v in versions)
            {
                f.Append($"      &found = False;\n      For &i = 1 To &d.Count_Operationversion\n         If SecGet(&d.Get_Operationversion(&i), \"Versionname\") = {S(v.Version.Trim())} Then\n            &found = True;\n         End-If;\n      End-For;\n");
                f.Append($"      If Not &found Then\n         &row = &d.Append_Operationversion(&d.Count_Operationversion);\n         SecSet(&row, \"Versionname\", {S(v.Version.Trim())});\n      End-If;\n");
            }
            int hseq = 0;
            foreach (var h in handlers)
            {
                hseq++;
                f.Append($"      &found = False;\n      For &i = 1 To &d.Count_Operationhandler\n         If SecGet(&d.Get_Operationhandler(&i), \"Handlername\") = {S(h.Name.Trim())} Then\n            &found = True;\n         End-If;\n      End-For;\n");
                f.Append($"      If Not &found Then\n         &row = &d.Append_Operationhandler(&d.Count_Operationhandler);\n         SecSet(&row, \"Handlername\", {S(h.Name.Trim())});\n");
                f.Append($"         SecSet(&row, \"Handlerid\", \"RQST\");\n         SecSet(&row, \"Active_flag\", \"{(h.Active == false ? "I" : "A")}\");\n         SecSet(&row, \"Seqnumber\", {h.Sequence ?? hseq});\n      End-If;\n");
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append($"      If &isNew Then\n         If Not &d.SaveNewDefn() Then\n            Return \"ERR: SaveNewDefn (operation {name}) returned False\";\n         End-If;\n");
            f.Append($"      Else\n         If Not &d.UpdateDefn() Then\n            Return \"ERR: UpdateDefn (operation {name}) returned False\";\n         End-If;\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSOPERATION\", \"IB_OPERATIONNAME = :1 AND IB_RESTMETHOD = :2\", {S(name)}, {S(method)}) = 0 Then\n" +
                     $"         Return \"ERR: PSOPERATION has no {method} row for {name} after the save\";\n      End-If;\n");
            if (seq > 0)
                f.Append($"      If SecCount1(\"PSOPERATIONURI\", \"IB_OPERATIONNAME = :1\", {S(name)}) <> {seq} Then\n" +
                         $"         Return \"ERR: PSOPERATIONURI doesn't have {seq} URI template(s) for {name}\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved operation {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            return f.ToString();
        }

        private static string VersionFunction(string fn, string op, IbVersionDocument v)
        {
            string version = v.Version.Trim();
            var f = new StringBuilder();
            f.Append($"Function {fn}() Returns string\n");
            f.Append("   Local %metadata:OperationVersionDefn:OperationVersionDefn_Manager &m = create %metadata:OperationVersionDefn:OperationVersionDefn_Manager();\n");
            f.Append("   Local %metadata:OperationVersionDefn:OperationVersionDefn &d;\n   Local object &row;\n   Local integer &i;\n   Local boolean &isNew;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            f.Append($"      &isNew = (SecCount2(\"PSOPRVERDFN\", \"IB_OPERATIONNAME = :1 AND VERSIONNAME = :2\", {S(op)}, {S(version)}) = 0);\n");
            f.Append($"      If &isNew Then\n         &d = &m.CreateDefn();\n         &d.Operationname = {S(op)};\n         &d.Versionname = {S(version)};\n");
            f.Append($"      Else\n         &d = &m.GetDefnToUpdate(create %metadata:Key(139, {S(op)}, 141, {S(version)}));\n");
            f.Append($"         If None(&d) Then\n            Return \"ERR: GetDefnToUpdate (version {version}) returned nothing\";\n         End-If;\n      End-If;\n");
            f.Append($"      &d.Active_flag = \"{(v.Active == false ? "I" : "A")}\";\n");
            if (v.Description != null) f.Append($"      &d.Descr = {S(ManagedSql.Normalize(v.Description))};\n");
            f.Append("      For &i = &d.Count_Oprverdfnparm To 1 Step - 1\n         &d.Delete_Oprverdfnparm(&i);\n      End-For;\n");
            int expected = 0;
            foreach (var (label, parameter) in Parameters(v))
            {
                if (parameter.Message == null) continue;
                expected++;
                var (message, messageVersion) = IbRefs.Message(parameter.Message);
                f.Append("      &row = &d.Append_Oprverdfnparm(&d.Count_Oprverdfnparm);\n");
                f.Append($"      SecSet(&row, \"Parametername\", \"{ParameterName(label)}\");\n      SecSet(&row, \"Messagename\", {S(message)});\n");
                f.Append($"      SecSet(&row, \"Messageversion\", {S(messageVersion.Length > 0 ? messageVersion : " ")});\n");
                if (parameter.StatusCode is int code) f.Append($"      SecSet(&row, \"HTTPStatusCode\", {code});\n");
                if (parameter.ContentType != null) f.Append($"      SecSet(&row, \"ContentType\", {S(parameter.ContentType)});\n");
            }
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append($"      If &isNew Then\n         If Not &d.SaveNewDefn() Then\n            Return \"ERR: SaveNewDefn (version {version}) returned False\";\n         End-If;\n");
            f.Append($"      Else\n         If Not &d.UpdateDefn() Then\n            Return \"ERR: UpdateDefn (version {version}) returned False\";\n         End-If;\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSOPRVERDFNPARM\", \"IB_OPERATIONNAME = :1 AND VERSIONNAME = :2\", {S(op)}, {S(version)}) <> {expected} Then\n" +
                     $"         Return \"ERR: PSOPRVERDFNPARM doesn't have {expected} message(s) for {version}\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved version {version}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            return f.ToString();
        }

        private static string HandlerFunction(string fn, string op, IbHandlerDocument h, int sequence)
        {
            string name = h.Name.Trim();
            var parts = h.AppClass!.Split(':', StringSplitOptions.TrimEntries);
            var packages = parts[..^1].ToList();
            string classQp = AppClassChanges.ClassQualifyPath(packages, packages.Count - 1);
            var f = new StringBuilder();
            f.Append($"Function {fn}() Returns string\n");
            f.Append("   Local %metadata:OperationHandlerDefn:OperationHandlerDefn_Manager &m = create %metadata:OperationHandlerDefn:OperationHandlerDefn_Manager();\n");
            f.Append("   Local %metadata:OperationHandlerDefn:OperationHandlerDefn &d;\n   Local object &row;\n   Local integer &i;\n   Local boolean &isNew;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            f.Append($"      &isNew = (SecCount2(\"PSOPRHDLR\", \"IB_OPERATIONNAME = :1 AND HANDLERNAME = :2\", {S(op)}, {S(name)}) = 0);\n");
            f.Append($"      If &isNew Then\n         &d = &m.CreateDefn();\n         &d.Operationname = {S(op)};\n         &d.Handlername = {S(name)};\n");
            f.Append($"      Else\n         &d = &m.GetDefnToUpdate(create %metadata:Key(139, {S(op)}, 140, {S(name)}));\n");
            f.Append($"         If None(&d) Then\n            Return \"ERR: GetDefnToUpdate (handler {name}) returned nothing\";\n         End-If;\n      End-If;\n");
            f.Append($"      &d.Handlerid = \"RQST\";\n      &d.Handlertype = \"{AppClassHandlerType}\";\n");
            f.Append($"      &d.Active_flag = \"{(h.Active == false ? "I" : "A")}\";\n      &d.Seqnumber = {h.Sequence ?? sequence};\n");
            if (h.Description != null) f.Append($"      &d.Descr = {S(h.Description)};\n");
            f.Append("      For &i = &d.Count_Operationac To 1 Step - 1\n         &d.Delete_Operationac(&i);\n      End-For;\n");
            f.Append("      &row = &d.Append_Operationac(0);\n");
            f.Append($"      SecSet(&row, \"Packageid\", {S(packages[^1])});\n      SecSet(&row, \"Packageroot\", {S(packages[0])});\n");
            f.Append($"      SecSet(&row, \"Qualifypath\", {S(classQp)});\n      SecSet(&row, \"Classname\", {S(parts[^1])});\n");
            f.Append($"      SecSet(&row, \"Methodname\", {S(h.Method ?? "OnRequest")});\n");
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append($"      If &isNew Then\n         If Not &d.SaveNewDefn() Then\n            Return \"ERR: SaveNewDefn (handler {name}) returned False\";\n         End-If;\n");
            f.Append($"      Else\n         If Not &d.UpdateDefn() Then\n            Return \"ERR: UpdateDefn (handler {name}) returned False\";\n         End-If;\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSOPERATIONAC\", \"IB_OPERATIONNAME = :1 AND APPCLASSID = :2\", {S(op)}, {S(parts[^1])}) = 0 Then\n" +
                     $"         Return \"ERR: PSOPERATIONAC has no row for class {parts[^1]}\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved handler {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            return f.ToString();
        }

        private static string RoutingFunction(string fn, string op, IbRoutingDocument r, string defaultVersion, string method)
        {
            string name = r.Name.Trim();
            var f = new StringBuilder();
            f.Append($"Function {fn}() Returns string\n");
            f.Append("   Local %metadata:RoutingDefn:RoutingDefn_Manager &m = create %metadata:RoutingDefn:RoutingDefn_Manager();\n");
            f.Append("   Local %metadata:RoutingDefn:RoutingDefn &d;\n   Local string &to;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (string.IsNullOrWhiteSpace(r.To))
            {
                f.Append("      SQLExec(\"SELECT MSGNODENAME FROM PSMSGNODEDEFN WHERE LOCALDEFAULTFLG = 'Y'\", &to);\n");
                f.Append("      If None(&to) Then\n         Return \"ERR: no default local node (PSMSGNODEDEFN.LOCALDEFAULTFLG)\";\n      End-If;\n");
            }
            else f.Append($"      &to = {S(r.To.Trim())};\n");
            f.Append($"      If SecCount1(\"PSIBRTNGDEFN\", \"ROUTINGDEFNNAME = :1\", {S(name)}) > 0 Then\n");
            f.Append($"         If SecCount2(\"PSIBRTNGDEFN\", \"ROUTINGDEFNNAME = :1 AND IB_OPERATIONNAME = :2\", {S(name)}, {S(op)}) = 0 Then\n" +
                     $"            Return \"ERR: routing {name} exists for another operation\";\n         End-If;\n");
            f.Append($"         Return \"OK: routing {name} already exists\";\n      End-If;\n");
            f.Append($"      &d = &m.CreateDefn();\n      &d.Routingdefnname = {S(name)};\n      &d.Effdt = Date3(1900, 1, 1);\n");
            f.Append($"      &d.Eff_status = \"{(r.Active == false ? "I" : "A")}\";\n");
            f.Append($"      &d.Sendernodename = {S(string.IsNullOrWhiteSpace(r.From) ? AnyNode : r.From.Trim())};\n      &d.Receivernodename = &to;\n");
            f.Append($"      &d.Operationname = {S(op)};\n      &d.Operationversion = {S((r.Version ?? defaultVersion).Trim())};\n");
            f.Append($"      &d.Rtngtype = \"S\";\n      &d.Restmethod = {S((r.Method ?? method).Trim().ToUpperInvariant())};\n");
            if (r.Description != null) f.Append($"      &d.Descr = {S(r.Description)};\n");
            f.Append($"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (routing {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSIBRTNGDEFN\", \"ROUTINGDEFNNAME = :1 AND IB_OPERATIONNAME = :2\", {S(name)}, {S(op)}) = 0 Then\n" +
                     $"         Return \"ERR: routing {name} isn't in PSIBRTNGDEFN after the save\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved routing {name} to \" | &to;\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            return f.ToString();
        }

        /// <summary>Makes sure the service lists the operation (PSSERVICEOPR), if the operation's save didn't.</summary>
        private static string ServiceListFunction(string op, string service)
        {
            var f = new StringBuilder();
            f.Append("Function ArServiceLists() Returns string\n");
            f.Append("   Local %metadata:ServiceDefn:ServiceDefn_Manager &m = create %metadata:ServiceDefn:ServiceDefn_Manager();\n");
            f.Append("   Local %metadata:ServiceDefn:ServiceDefn &d;\n   Local object &row;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            f.Append($"      If SecCount2(\"PSSERVICEOPR\", \"IB_SERVICENAME = :1 AND IB_OPERATIONNAME = :2\", {S(service)}, {S(op)}) > 0 Then\n" +
                     $"         Return \"OK: {service} already lists {op}\";\n      End-If;\n");
            f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(138, {S(service)}));\n");
            f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (service {service}) returned nothing\";\n      End-If;\n");
            f.Append($"      &row = &d.Append_Serviceopr(&d.Count_Serviceopr);\n      SecSet(&row, \"Operationname\", {S(op)});\n");
            f.Append("      If All(&secErr) Then\n         Return \"ERR: \" | &secErr;\n      End-If;\n");
            f.Append($"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (service {service}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount2(\"PSSERVICEOPR\", \"IB_SERVICENAME = :1 AND IB_OPERATIONNAME = :2\", {S(service)}, {S(op)}) = 0 Then\n" +
                     $"         Return \"ERR: PSSERVICEOPR doesn't list {op} under {service}\";\n      End-If;\n");
            f.Append($"      Return \"OK: {service} lists {op}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            return f.ToString();
        }
    }
}
