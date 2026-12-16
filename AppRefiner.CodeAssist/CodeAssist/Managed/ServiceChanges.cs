using AppRefiner.LiveProject;
using AppRefiner.Metadata;
using AppRefiner.ProjectSync;
using System.Text;

namespace AppRefiner.CodeAssist.Managed
{
    /// <summary>
    /// IB services from <c>integration_broker/services/NAME.yaml</c> (ServiceDefn): create, delete, and changes to the
    /// description and namespace. <c>operations</c> is read-only: an operation's own file says which service it's in.
    /// </summary>
    public sealed class ServiceChanges : IManagedDefinition
    {
        public string Kind => "service";

        public bool Owns(string path) => NameOf(path) != null;

        public LiveProjectItem? ItemFor(string path) => NameOf(path) is { } name ? new LiveProjectItem
        {
            ObjectType = ProjectObjectType.Service,
            ObjectTypeName = "Service",
            Keys = new List<LiveProjectKey> { new(138, name) },
        } : null;

        public static string? NameOf(string path) => ManagedSql.NameIn(path, "integration_broker", "services");

        public static bool Exists(Database.IDataManager dm, string name) => ManagedSql.Exists(dm, "PSSERVICE", new[] { "IB_SERVICENAME" }, name);

        /// <summary>IB_REST_SERVICE for the file's type: 0 SOAP, 1 REST consumer, 2 REST provider.</summary>
        public static int? RestCode(string? type) => (type ?? "rest_provider").Trim().ToLowerInvariant() switch
        {
            "soap" => 0,
            "rest_consumer" => 1,
            "rest_provider" => 2,
            _ => null,
        };

        public ManagedPlan Plan(ManagedContext context)
        {
            string name = NameOf(context.Path) ?? throw new ArgumentException($"{context.Path} isn't a service file.");
            var plan = new ManagedPlan(this, name, context.Action);
            if (!ManagedSql.ParseBoth(plan, context, $"{name}.yaml", out IbServiceDocument? before, out IbServiceDocument? after)) return plan;
            var dm = context.DataManager;
            bool exists = Exists(dm, name);

            if (context.Action == ManagedAction.Delete)
            {
                if (!exists) return plan;
                foreach (var row in ManagedSql.Rows(dm, "PSSERVICEOPR", new[] { "IB_SERVICENAME" }, new[] { name }, 50))
                {
                    string op = ManagedSql.Text(row, "IB_OPERATIONNAME");
                    string path = IbRefs.OperationPath(op);
                    if (context.IsChanged(path) && context.ReadFile(path) == null)
                        plan.Waiting.Add(new ManagedDependency("service operation", op, $"Operation {op} is still in {name}: apply the deletion of {path} first.", path));
                    else plan.Problems.Add($"Service {name} still has operation {op}. Delete it ({path}) in the same changes first.");
                }
                if (plan.Problems.Count > 0 || plan.Waiting.Count > 0) return plan;
                plan.Operations.Add($"Delete service {name}");
                plan.Program = DeleteProgram(name);
                return plan;
            }

            var old = before ?? new IbServiceDocument();
            bool isNew = context.Action == ManagedAction.Create;
            int? rest = RestCode(after!.Type);
            if (isNew)
            {
                if (exists)
                {
                    plan.Problems.Add($"Service {name} already exists. Get it (get_definition service:{name}) and edit that instead.");
                    return plan;
                }
                if (after.Service.Length > 0 && !after.Service.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    plan.Problems.Add($"service: is {after.Service} but the file is integration_broker/services/{name}.yaml. Make them the same.");
                if (rest is not (1 or 2)) plan.Problems.Add("type: AppRefiner creates REST services (rest_provider or rest_consumer).");
                if (after.Operations is { Count: > 0 })
                    plan.Warnings.Add("operations is read-only: each operation's file (service: " + name + ") adds it to the service.");
                if (after.OpenApi == true || after.PeoplesoftService == true || after.TokenType != null)
                    plan.Warnings.Add("open_api, peoplesoft_service and token_type aren't applied.");
            }
            else
            {
                if (!exists)
                {
                    plan.Problems.Add($"Service {name} isn't in the database (deleted since the sync?). Re-sync it.");
                    return plan;
                }
                if (RestCode(after.Type) != RestCode(old.Type)) plan.Problems.Add("type: a service's type isn't changed from a file. Put it back.");
                if (string.Join(",", after.Operations ?? new()) != string.Join(",", old.Operations ?? new()))
                    plan.Problems.Add("operations is read-only: an operation's own file (its service: key) puts it in a service. Put the list back.");
            }
            ManagedSql.CheckLength(plan, "description", after.Description);
            if (plan.Problems.Count > 0) return plan;

            string description = ManagedSql.Normalize(after.Description), ns = (after.Namespace ?? "").Trim();
            bool descriptionChanged = description != ManagedSql.Normalize(old.Description);
            bool nsChanged = ns != (old.Namespace ?? "").Trim();
            if (!isNew && !descriptionChanged && !nsChanged) return plan;

            if (isNew) plan.Operations.Add($"Create {(rest == 2 ? "REST provider" : "REST consumer")} service {name}");
            if (descriptionChanged && description.Length > 0) plan.Operations.Add($"Description: {description}");
            if (nsChanged && ns.Length > 0) plan.Operations.Add($"Namespace: {ns}");

            var f = new StringBuilder();
            f.Append("Function ArSaveService() Returns string\n");
            f.Append("   Local %metadata:ServiceDefn:ServiceDefn_Manager &m = create %metadata:ServiceDefn:ServiceDefn_Manager();\n");
            f.Append("   Local %metadata:ServiceDefn:ServiceDefn &d;\n");
            f.Append("   try\n      &secErr = \"\";\n");
            if (isNew)
            {
                f.Append($"      If SecCount1(\"PSSERVICE\", \"IB_SERVICENAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: service {name} already exists\";\n      End-If;\n");
                f.Append($"      &d = &m.CreateDefn();\n      &d.Ib_servicename = {S(name)};\n      &d.RestService = {rest};\n");
            }
            else
            {
                f.Append($"      &d = &m.GetDefnToUpdate(create %metadata:Key(138, {S(name)}));\n");
                f.Append($"      If None(&d) Then\n         Return \"ERR: GetDefnToUpdate (service {name}) returned nothing\";\n      End-If;\n");
            }
            if (descriptionChanged || isNew) f.Append($"      &d.Descr = {S(description)};\n");
            if (nsChanged || isNew) f.Append($"      &d.Ib_namespace = {S(ns.Length > 0 ? ns : " ")};\n");
            f.Append(isNew
                ? $"      If Not &d.SaveNewDefn() Then\n         Return \"ERR: SaveNewDefn (service {name}) returned False\";\n      End-If;\n"
                : $"      If Not &d.UpdateDefn() Then\n         Return \"ERR: UpdateDefn (service {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSSERVICE\", \"IB_SERVICENAME = :1\", {S(name)}) = 0 Then\n         Return \"ERR: service {name} isn't in PSSERVICE after the save\";\n      End-If;\n");
            f.Append($"      Return \"OK: saved service {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"{(isNew ? "create" : "update")} service {name}", "ArSaveService()");
            plan.Program = MetadataTemplates.BuildProgram(new[] { "ServiceDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
            return plan;
        }

        private static string S(string value) => MetadataTemplates.Str(value);

        private static string DeleteProgram(string name)
        {
            var f = new StringBuilder();
            f.Append("Function ArDeleteService() Returns string\n");
            f.Append("   Local %metadata:ServiceDefn:ServiceDefn_Manager &m = create %metadata:ServiceDefn:ServiceDefn_Manager();\n");
            f.Append("   try\n");
            f.Append($"      If Not &m.DeleteDefn(create %metadata:Key(138, {S(name)})) Then\n         Return \"ERR: DeleteDefn (service {name}) returned False\";\n      End-If;\n");
            f.Append($"      If SecCount1(\"PSSERVICE\", \"IB_SERVICENAME = :1\", {S(name)}) > 0 Then\n         Return \"ERR: service {name} is still in PSSERVICE\";\n      End-If;\n");
            f.Append($"      Return \"OK: deleted service {name}\";\n");
            f.Append("   catch Exception &e\n      Return \"ERR: \" | &e.ToString();\n   end-try;\nEnd-Function;\n\n");
            var script = new MetadataTemplates.ScriptBuilder();
            script.Step($"delete service {name}", "ArDeleteService()");
            return MetadataTemplates.BuildProgram(new[] { "ServiceDefn" }, new[] { MetadataTemplates.SecurityHelpers }, f + script.Build());
        }
    }
}
