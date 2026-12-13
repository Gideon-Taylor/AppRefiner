using AppRefiner.CodeAssist;
using AppRefiner.CodeAssist.Managed;
using AppRefiner.Database;
using AppRefiner.Metadata;

static class RestTests
{
    const string Doc = "document: ZZAR_ITEM\npackage: ZZAR\nversion: v1\ndescription: Item\nelements:\n- name: id\n  type: string\n  length: 30\n  required: true\n- name: name\n  type: string\n  length: 100\n";
    const string Msg = "message: ZZAR_ITEM\ndescription: Item\nversions:\n- version: v1\n  type: document\n  document: ZZAR/ZZAR_ITEM.v1\n";
    const string Svc = "service: ZZAR_ITEMS\ndescription: Items demo\ntype: rest_provider\n";
    const string Get = "service_operation: ZZAR_ITEMS_GET\nservice: ZZAR_ITEMS\ndescription: Get an item\ntype: rest_provider\nrouting: synchronous\ndefault_version: v1\n" +
                       "rest:\n  method: GET\n  uri_templates:\n  - item/{id}\n  uri_document: ZZAR_ITEM.v1\nversions:\n- version: v1\n  response:\n    message: ZZAR_ITEM.v1\n    content_type: application/json\n    status_code: 200\n" +
                       "handlers:\n- name: REQUESTHDLR\n  type: on_request\n  app_class: ZZAR_REST:ItemHandler\n  method: OnRequest\n";
    const string Post = "service_operation: ZZAR_ITEMS_POST\nservice: ZZAR_ITEMS\ndescription: Add an item\ntype: rest_provider\ndefault_version: v1\n" +
                        "rest:\n  method: POST\n  uri_templates:\n  - item\n  uri_document: ZZAR_ITEM.v1\nversions:\n- version: v1\n  request:\n    message: ZZAR_ITEM.v1\n    content_type: application/json\n" +
                        "  response:\n    message: ZZAR_ITEM.v1\n    content_type: application/json\n    status_code: 201\nhandlers:\n- name: REQUESTHDLR\n  app_class: ZZAR_REST:ItemHandler\n";
    const string Pl = "permission_list: ZZAR_PL\ndescription: Items demo\ntimeout_minutes: 0\nservice_operations:\n- service_operation: ZZAR_ITEMS_GET\n  full_access: true\n- service_operation: ZZAR_ITEMS_POST\n  full_access: true\n";
    const string Role = "role: ZZAR_ROLE\ndescription: Items demo\npermission_lists:\n- ZZAR_PL\n";

    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }
        var tables = new Dictionary<string, List<Dictionary<string, string>>>();
        var db = FakeDb.Create(tables);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["integration_broker/documents/ZZAR/ZZAR_ITEM.v1.yaml"] = Doc,
            ["integration_broker/messages/ZZAR_ITEM.yaml"] = Msg,
            ["integration_broker/services/ZZAR_ITEMS.yaml"] = Svc,
            ["integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"] = Get,
            ["integration_broker/service_operations/ZZAR_ITEMS_POST.yaml"] = Post,
            ["permission_lists/ZZAR_PL.yaml"] = Pl,
            ["roles/ZZAR_ROLE.yaml"] = Role,
            ["app_packages/ZZAR_REST/ItemHandler.pcode"] = "class ItemHandler extends PS_PT:Integration:IRequestHandler\nend-class;\n",
        };
        bool changed = true;
        ManagedPlan Plan(IManagedDefinition type, string path, string? before, string? after) =>
            type.Plan(new ManagedContext(path, before, after, db, p => files.TryGetValue(p, out var t) ? t : null, p => changed && files.ContainsKey(p),
                folder => files.Keys.Where(k => k.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)).ToList()));
        IManagedDefinition For(string path) => ManagedDefinitions.For(path)!;
        ManagedPlan Create(string path) => Plan(For(path), path, null, files[path]);
        void Show(ManagedPlan p, string title)
        {
            Console.WriteLine($"---- {title}: {p.Action} canApply={p.CanApply} nothing={p.NothingToDo}");
            foreach (var x in p.Problems) Console.WriteLine("  problem: " + x);
            foreach (var x in p.Waiting) Console.WriteLine($"  waiting: {x.Message}");
            foreach (var x in p.Warnings) Console.WriteLine("  warning: " + x);
            foreach (var x in p.Operations) Console.WriteLine("  op: " + x);
        }
        void Add(string table, params string[] kv)
        {
            if (!tables.TryGetValue(table, out var rows)) tables[table] = rows = new();
            rows.Add(R(kv));
        }
        void Remove(string table, string column, string value)
        {
            if (tables.TryGetValue(table, out var rows)) rows.RemoveAll(r => r.TryGetValue(column, out var v) && v == value);
        }

        // Everything at once, nothing in the database: the operation waits for what the agent's files create.
        var waitGet = Create("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml");
        Show(waitGet, "GET before anything is applied");
        Check(waitGet.Problems.Count == 0 && waitGet.Waiting.Count == 3 && !waitGet.CanApply, "operation waits on service, message and class");
        var waitPl = Create("permission_lists/ZZAR_PL.yaml");
        Check(waitPl.Problems.Count == 0 && waitPl.Waiting.Count == 2, "permission list waits on both operations");
        var waitRole = Create("roles/ZZAR_ROLE.yaml");
        Check(waitRole.Waiting.Count == 1, "role waits on the permission list");
        var waitMsg = Create("integration_broker/messages/ZZAR_ITEM.yaml");
        Check(waitMsg.Waiting.Count == 1, "message waits on the document");
        changed = false;
        var refused = Create("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml");
        Check(refused.Problems.Count == 3, "without the agent's files, the missing pieces refuse it");
        changed = true;

        // Apply in order, the database growing as each would.
        var programs = new List<(string, string)>();
        var doc = Create("integration_broker/documents/ZZAR/ZZAR_ITEM.v1.yaml");
        Show(doc, "document");
        Check(doc.CanApply, "document applies");
        programs.Add(("create document", doc.Program!));
        Add("PSLSDEFN", "IB_PACKAGEID", "ZZAR", "IB_SCHEMANAME", "ZZAR_ITEM", "IB_VARIANTNAME", "v1");

        var msg = Create("integration_broker/messages/ZZAR_ITEM.yaml");
        Show(msg, "message");
        Check(msg.CanApply, "message applies");
        programs.Add(("create message", msg.Program!));
        Add("PSMSGDEFN", "MSGNAME", "ZZAR_ITEM");
        Add("PSMSGVER", "MSGNAME", "ZZAR_ITEM", "APMSGVER", "v1", "IB_PACKAGEID", "ZZAR", "IB_SCHEMANAME", "ZZAR_ITEM", "IB_VARIANTNAME", "v1");

        var svc = Create("integration_broker/services/ZZAR_ITEMS.yaml");
        Show(svc, "service");
        Check(svc.CanApply, "service applies");
        programs.Add(("create service", svc.Program!));
        Add("PSSERVICE", "IB_SERVICENAME", "ZZAR_ITEMS");

        var classPairs = new List<(PSCLASSID, string)> { (PSCLASSID.APPLICATION_PACKAGE, "ZZAR_REST"), (PSCLASSID.APPLICATION_CLASS, "ItemHandler"), (PSCLASSID.METHOD, "OnExecute") };
        var cls = new AppClassChanges(new ProgramKeys(classPairs)).Plan(new ManagedContext("app_packages/ZZAR_REST/ItemHandler.pcode", null, "x", db, _ => null));
        Check(cls.CanApply, "handler class applies");
        programs.Add(("create class", cls.Program!));
        Add("PSPACKAGEDEFN", "PACKAGEROOT", "ZZAR_REST", "PACKAGEID", "ZZAR_REST", "QUALIFYPATH", ".", "PACKAGELEVEL", "0");
        Add("PSAPPCLASSDEFN", "PACKAGEROOT", "ZZAR_REST", "QUALIFYPATH", ":", "APPCLASSID", "ItemHandler");

        var get = Create("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml");
        Show(get, "GET");
        Check(get.CanApply && get.Program!.Contains("ArSaveRouting1()") && get.Program.Contains("ZZAR_ITEMS_GET_RT"), "GET applies with a default routing");
        Check(get.Program!.Contains("&d.Handlertype = \"ApplicationClass\";") && !get.Program.Contains("Application Class"), "handler type is ApplicationClass");
        Check(get.Program.Contains("&d.Sendernodename = \"~~ANY~~\";"), "default routing is from ~~ANY~~");
        {
            var spaced = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", null,
                Get.Replace("  method: OnRequest\n", "  method: OnRequest\n  implementation: Application Class\n") + "routings:\n- name: ZZAR_X_RT\n  from: ANY\n");
            Check(spaced.CanApply && spaced.Program!.Contains("&d.Handlertype = \"ApplicationClass\";") && spaced.Program.Contains("&d.Sendernodename = \"~~ANY~~\";"),
                "'Application Class' and 'ANY' are normalized");
            var ci = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", null,
                Get.Replace("  method: OnRequest\n", "  method: OnRequest\n  implementation: ComponentInterface\n"));
            Check(ci.Problems.Any(p => p.Contains("ComponentInterface")), "other handler implementations are refused");
        }
        programs.Add(("create GET", get.Program!));
        Add("PSOPERATION", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET");
        var post = Create("integration_broker/service_operations/ZZAR_ITEMS_POST.yaml");
        Show(post, "POST");
        Check(post.CanApply, "POST applies");
        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "post-only.pcode"), post.Program!);
        Add("PSOPERATION", "IB_OPERATIONNAME", "ZZAR_ITEMS_POST");

        var pl = Create("permission_lists/ZZAR_PL.yaml");
        Show(pl, "permission list");
        Check(pl.CanApply, "permission list applies");
        programs.Add(("create permission list", pl.Program!));
        Add("PSCLASSDEFN", "CLASSID", "ZZAR_PL");
        var role = Create("roles/ZZAR_ROLE.yaml");
        Show(role, "role");
        Check(role.CanApply, "role applies");
        programs.Add(("create role", role.Program!));
        Add("PSROLEDEFN", "ROLENAME", "ZZAR_ROLE");
        Add("PSROLECLASS", "ROLENAME", "ZZAR_ROLE", "CLASSID", "ZZAR_PL");
        Add("PSAUTHWS", "CLASSID", "ZZAR_PL", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET", "AUTHORIZEDACTIONS", "4");
        Add("PSSERVICEOPR", "IB_SERVICENAME", "ZZAR_ITEMS", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET");
        Add("PSOPRVERDFN", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET", "VERSIONNAME", "v1");
        Add("PSOPRHDLR", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET", "HANDLERNAME", "REQUESTHDLR");
        Add("PSIBRTNGDEFN", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET", "ROUTINGDEFNNAME", "ZZAR_ITEMS_GET_RT", "EFFDT", "1900-01-01");

        // Edits that are refused or do nothing.
        var reorder = Plan(For("permission_lists/ZZAR_PL.yaml"), "permission_lists/ZZAR_PL.yaml", Pl,
            "permission_list: ZZAR_PL\ndescription: Items demo\ntimeout_minutes: 0\nservice_operations:\n- service_operation: ZZAR_ITEMS_POST\n  full_access: true\n- service_operation: ZZAR_ITEMS_GET\n  full_access: true\n");
        Check(reorder.NothingToDo, "permission list reorder: nothing to do");
        var appServer = Plan(For("permission_lists/ZZAR_PL.yaml"), "permission_lists/ZZAR_PL.yaml", Pl, Pl + "can_start_application_server: true\n");
        Check(appServer.Problems.Any(p => p.StartsWith("can_start_application_server")), "can_start_application_server refused");
        var security = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get,
            Get + "security:\n  permission_lists:\n  - ZZAR_PL\n");
        Check(security.Problems.Any(p => p.StartsWith("security is read-only")), "operation security edit refused");
        Check(get.Program!.Contains("&d.Ib_aliasname = \"ZZAR_ITEMS\";"), "new GET operation gets alias ZZAR_ITEMS");
        var aliasKeep = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get + "alias: ZZAR_ITEMS\n",
            Get.Replace("item/{id}", "items/{id}"));
        Check(aliasKeep.Program != null && !aliasKeep.Program.Contains("Ib_aliasname"), "an update without alias leaves the alias alone");
        var aliasSet = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get + "alias: ZZAR_ITEMS_GET\n",
            Get + "alias: ZZAR_ITEMS\n");
        Check(aliasSet.CanApply && aliasSet.Program!.Contains("&d.Ib_aliasname = \"ZZAR_ITEMS\";"), "changing the alias updates the operation");
        var longMsg = Plan(For("integration_broker/messages/ZZAR_ITEM.yaml"), "integration_broker/messages/ZZAR_ITEM.yaml", Msg,
            Msg.Replace("description: Item", "description: Coffee shop REST URI parameters."));
        Check(longMsg.Problems.Any(p => p.StartsWith("description:") && p.Contains("32 characters")), "a 32-character message description is refused");
        var longOp = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get,
            Get.Replace("description: Get an item", "description: Get one item from the items catalog"));
        Check(longOp.Problems.Any(p => p.StartsWith("description:")) && longOp.Program == null, "a long operation description is refused");
        var fault500 = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get,
            Get.Replace("    status_code: 200\n", "    status_code: 200\n  fault:\n    message: ZZAR_ITEM.v1\n    status_code: 500\n"));
        Check(fault500.Problems.Any(p => p.Contains("status_code 500")), "fault status 500 refused");
        var get201 = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get,
            Get.Replace("status_code: 200", "status_code: 201"));
        Check(get201.Problems.Any(p => p.Contains("status_code 201")), "response 201 refused on GET");
        var uriChange = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get,
            Get.Replace("item/{id}", "items/{id}"));
        Show(uriChange, "GET: URI template changed");
        Check(uriChange.CanApply && uriChange.Program!.Contains("ArSaveOperation()") && !uriChange.Program.Contains("ArSaveVersion1()"), "URI change updates the operation only");
        var compound = Plan(For("integration_broker/documents/ZZAR/ZZAR_ITEM.v1.yaml"), "integration_broker/documents/ZZAR/ZZAR_ITEM.v1.yaml", Doc,
            Doc + "- name: tags\n  type: collection\n  elements:\n  - name: tag\n    type: string\n");
        Check(compound.Problems.Any(p => p.Contains("collection")), "collection element refused");
        Add("PSROLEUSER", "ROLENAME", "ZZAR_ROLE", "ROLEUSER", "VP1");
        var roleWithUsers = Plan(For("roles/ZZAR_ROLE.yaml"), "roles/ZZAR_ROLE.yaml", Role, null);
        Check(roleWithUsers.Problems.Count == 1, "role with users can't be deleted");
        Remove("PSROLEUSER", "ROLENAME", "ZZAR_ROLE");
        var plUsed = Plan(For("permission_lists/ZZAR_PL.yaml"), "permission_lists/ZZAR_PL.yaml", Pl, null);
        changed = false;
        var plUsed2 = Plan(For("permission_lists/ZZAR_PL.yaml"), "permission_lists/ZZAR_PL.yaml", Pl, null);
        changed = true;
        Check(plUsed2.Problems.Any(p => p.Contains("ZZAR_ROLE")), "permission list on a role can't be deleted");

        // Deletes, in reverse.
        files.Remove("roles/ZZAR_ROLE.yaml");
        var dRole = Plan(For("roles/ZZAR_ROLE.yaml"), "roles/ZZAR_ROLE.yaml", Role, null);
        Check(dRole.CanApply, "role delete");
        programs.Add(("delete role", dRole.Program!));
        Remove("PSROLEDEFN", "ROLENAME", "ZZAR_ROLE"); Remove("PSROLECLASS", "ROLENAME", "ZZAR_ROLE");
        files.Remove("permission_lists/ZZAR_PL.yaml");
        var dPl = Plan(For("permission_lists/ZZAR_PL.yaml"), "permission_lists/ZZAR_PL.yaml", Pl, null);
        Show(dPl, "delete permission list");
        Check(dPl.CanApply, "permission list delete");
        programs.Add(("delete permission list", dPl.Program!));
        Remove("PSCLASSDEFN", "CLASSID", "ZZAR_PL"); Remove("PSAUTHWS", "CLASSID", "ZZAR_PL");
        files.Remove("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml");
        var dGet = Plan(For("integration_broker/service_operations/ZZAR_ITEMS_GET.yaml"), "integration_broker/service_operations/ZZAR_ITEMS_GET.yaml", Get, null);
        Show(dGet, "delete GET");
        Check(dGet.CanApply, "GET delete");
        programs.Add(("delete GET", dGet.Program!));
        Remove("PSOPERATION", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET"); Remove("PSSERVICEOPR", "IB_OPERATIONNAME", "ZZAR_ITEMS_GET");
        files.Remove("integration_broker/services/ZZAR_ITEMS.yaml");
        var dSvc = Plan(For("integration_broker/services/ZZAR_ITEMS.yaml"), "integration_broker/services/ZZAR_ITEMS.yaml", Svc, null);
        Check(dSvc.CanApply, "service delete");
        programs.Add(("delete service", dSvc.Program!));
        files.Remove("integration_broker/messages/ZZAR_ITEM.yaml");
        var dMsg = Plan(For("integration_broker/messages/ZZAR_ITEM.yaml"), "integration_broker/messages/ZZAR_ITEM.yaml", Msg, null);
        Check(dMsg.CanApply, "message delete");
        programs.Add(("delete message", dMsg.Program!));
        Remove("PSMSGVER", "MSGNAME", "ZZAR_ITEM");
        files.Remove("integration_broker/documents/ZZAR/ZZAR_ITEM.v1.yaml");
        var dDoc = Plan(For("integration_broker/documents/ZZAR/ZZAR_ITEM.v1.yaml"), "integration_broker/documents/ZZAR/ZZAR_ITEM.v1.yaml", Doc, null);
        Check(dDoc.CanApply, "document delete");
        programs.Add(("delete document", dDoc.Program!));
        files.Remove("app_packages/ZZAR_REST/ItemHandler.pcode");
        var dCls = new AppClassChanges(new ProgramKeys(classPairs)).Plan(new ManagedContext("app_packages/ZZAR_REST/ItemHandler.pcode", "x", null, db, _ => null));
        Check(dCls.CanApply && dCls.Operations.Count == 2, "class delete takes the empty package");
        programs.Add(("delete class", dCls.Program!));

        File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "live-rest.pcode"),
            Combine.Programs(HarnessPaths.Out("live-rest.out"),
                new[] { "AppPackageDefn", "PeopleCodeProgram", "PermissionListDefn", "RoleDefn", "LogicalSchemaDefn", "MessageDefn", "ServiceDefn",
                        "OperationDefn", "OperationVersionDefn", "OperationHandlerDefn", "RoutingDefn" },
                new[] { MetadataTemplates.AppPackageHelpers, MetadataTemplates.SecurityHelpers }, programs.ToArray()));
        return fails;
    }

    static Dictionary<string, string> R(params string[] kv)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
        return d;
    }
}
