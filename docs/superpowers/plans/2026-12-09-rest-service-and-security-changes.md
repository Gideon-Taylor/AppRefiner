# REST services, app packages and security: implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task by task.
> Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let review Apply create, update and delete app packages and classes, permission lists, roles, IB documents,
messages, services and REST service operations from the files sync writes. Everything goes through %Metadata.

**Architecture:** There is one `IManagedDefinition` per kind in `AppRefiner/CodeAssist/Managed/`, each planning a
generated %Metadata program. Shared review and apply code (`ManagedDefinitions`, `ManagedApplier`, `ReviewItems`) gains:
- a "container only" plan, for creating an app class whose code is then applied as normal;
- re-reads of the other files a change affects.

**Tech stack:** C# (.NET 8, WinForms), PeopleCode `%Metadata` run through `SqlProxy.ExecPeopleCode`, and
PcRun for offline compiles and rolled-back live probes.

**Spec:** `docs/superpowers/specs/2026-12-09-rest-service-and-security-changes-design.md`

## Global constraints

- No direct SQL writes to the database. Generated programs may `SQLExec` only SELECTs, for checks.
- Every generated program is self-checking: it uses `MetadataTemplates.ScriptBuilder`, is all-or-nothing, and runs with
  `CommitOnOk`.
- Existence checks use SQL, never `GetDefn` (which caches misses), and filter on key columns (the phantom proxy row).
- Line endings are preserved per file. Don't commit, because the user commits.
- Collection names: a `.` in a raw shape name becomes `#`, for example `Append_ApmDefnList#hDefnClassList(0)`.
  This was verified offline on 2026-12-09.

## Manager keys (verified offline 2026-12-09, `GetKeyNames`)

| Manager | Root table | Keys |
|---|---|---|
| AppPackageDefn | PSPACKAGEDEFN | PACKAGEID, PACKAGEROOT, QUALIFYPATH |
| PermissionListDefn | PSCLASSDEFN | CLASSID |
| RoleDefn | PSROLEDEFN | ROLENAME |
| ServiceDefn | PSSERVICE | IB_SERVICENAME |
| OperationDefn | PSOPERATION | IB_OPERATIONNAME |
| OperationVersionDefn | PSOPRVERDFN | IB_OPERATIONNAME, VERSIONNAME |
| OperationHandlerDefn | PSOPRHDLR | IB_OPERATIONNAME, HANDLERNAME |
| RoutingDefn | PSIBRTNGDEFN | ROUTINGDEFNNAME, EFFDT |
| MessageDefn | PSMSGDEFN | MSGNAME |
| LogicalSchemaDefn | PSLSDEFN | IB_PACKAGEID, IB_SCHEMANAME, IB_VARIANTNAME |
| DocumentScmaMgr | PSDOCSCMADFN | IB_PACKAGEID, IB_SCHEMANAME, IB_VARIANTNAME |
| JsonSchemaDefn | PSPHYSSCHDEFN | IB_PACKAGEID, IB_SCHEMANAME, IB_VARIANTNAME, IB_PHYSSCHEMANAME |

Child collections, from the offline `GetChildName` dump:
- AppPackage: `ApmDefnList#hDefnClassList`, `ApmDefnList#hDefnPackageList`, `Lang`.
- PermissionList: `Awst` (service operations), `Ait` (pages/weblibs), `Acbt` (CI), `Lang`, and others.
- Role: `Roleclass`, `Roledefnlang`.
- Service: `Serviceopr`, `Servicelang`.
- Operation: `Operationuritemplate` with `Operationuridata`, `Operationhandler`, `Operationversion`, `Operationroot`,
  `Iburitrans`.
- OperationVersion: `Oprverdfnparm`, `Oprvgenrtgparm`.
- OperationHandler: `Operationac`.
- Routing: `Rtngdfnparm`, `Ibrtngsubdefn`.
- Message: `Mvt`, `Mst`.
- LogicalSchema: `structure`, `elementNames`.

## Review focus

1. An app class path deeper than ROOT:SUB:SUB2 is refused at submit with the limit stated, not after Apply.
2. A new class's code item must not be marked Done by the container Apply. It goes back to Ready and the code is
   applied next.
3. Deleting a class whose package still has other classes in the database (not in the project) deletes only the class.
4. A permission list edit that only reorders `service_operations` is NothingToDo, not an Apply.
5. An operation file whose handler class is being created by the agent waits on it. It isn't refused.

---

### Task 1: Morning probe suite (needs the user's signon)

**Files:** scratchpad `ib/probe-*.pcode` (not in the repo). Results go in the spec's new "Probe results" section.

- [ ] Write one rolled-back program per kind that creates, reads back (SQL row counts on the manager's tables),
      updates and deletes, and logs to a file.
- [ ] Also log a delivered REST operation's rows (PSOPERATION, PSOPRVERDFN, PSOPRHDLR, PSOPERATIONAC,
      PSIBRTNGDEFN, PSOPERATIONURI...), so they can be compared with what App Designer writes.
- [ ] Combine the programs into `ib/probe-all.pcode` so it needs one signon: PcRun `--signon-dialog --hostrollback`.
- [ ] Record the results. Correct any task below that a result contradicts.

### Task 2: App packages and classes

**Files:** create `CodeAssist/Managed/AppClassChanges.cs`. Modify `ManagedDefinitions.cs` (`For(session, change)`),
`ManagedApplier.cs`, `ReviewItems.cs` (the missing-container branch).

**Interfaces:**
- `AppClassChanges : IManagedDefinition`, constructed with `ProgramKeys`. Kind is "application class". `Owns` is false.
- `static bool Supports(ProgramKeys)`: Root is APPLICATION_PACKAGE.
- `ManagedPlan.SettlesFile` (bool, default true). When false, the applier skips MarkDone, sibling settling and
  OpenTarget after success, and the item is planned again.
- Create: any missing package level (root `QUALIFYPATH ':'`, level 1 `QUALIFYPATH ':'` row on root, level 2
  `QUALIFYPATH 'SUB'`) gets a new `AppPackageDefn` with its parent's `hDefnPackageList` row. The class is added
  as an `hDefnClassList` row on its own package, then `UpdateDefn` or `SaveNewDefn`.
- Delete: remove the class row and update the package. Delete its PeopleCode program
  (`PeopleCodeProgram_Manager.DeleteDefn`) if it is still there. A package left with no classes and no subpackages,
  whose folder the agent emptied, is deleted (`DeleteDefn`, or removed from its parent's list).

- [ ] Offline test (rec2 harness): plan for a new `app_packages/ZZ_PKG/Sub/Foo.pcode` against a FakeDb with no
      package. Operations list "Create application package ZZ_PKG", "Create subpackage ZZ_PKG:Sub",
      "Create class ZZ_PKG:Sub:Foo". `SettlesFile` is false.
- [ ] Offline test: a 4-level path (`A/B/C/D/Foo.pcode`) is refused with "ROOT:SUB:SUB2".
- [ ] Offline test: deleting `Foo.pcode` when FakeDb has class Foo and another class Bar gives the operation
      "Delete class" and no package delete.
- [ ] Implement it. The generated program must compile offline: `PcRun <863> --file gen.pcode --norun`.
- [ ] The harness passes, and both projects build.

### Task 3: Permission lists and roles

**Files:** create `CodeAssist/Managed/PermissionListChanges.cs` and `CodeAssist/Managed/RoleChanges.cs`, and register them
in `ManagedDefinitions.All`.

- Permission list: diff `PermissionListDocument` (before against after). Writable keys: `description`, `long_description`,
  `timeout_minutes`, `service_operations`, `web_libraries`, `pages`, `component_interfaces`. Changing
  `can_start_application_server` or `allow_password_email` is refused.
- `service_operations` maps to `Awst` rows (`WSOperationName`, `AuthorizedActions` default 4), and must exist or be
  created by the agent's changes (Waiting).
- Role: writable keys `description`, `long_description`, `permission_lists` (`Roleclass`), `allow_notify` and
  `allow_lookup`. A non-static role type is refused. Delete is refused while PSROLEUSER has rows for the role.

- [ ] Offline tests: an added operation grant becomes one operation; a reorder is NothingToDo; changing
      `can_start_application_server` is a problem; a role delete with users is a problem.
- [ ] Implement them, and compile the generated programs offline.
- [ ] The harness passes, and both projects build.

### Task 4: Documents and messages

**Files:** create `CodeAssist/Managed/DocumentChanges.cs` and `CodeAssist/Managed/MessageChanges.cs`.

- Documents: `elements` becomes `LogicalSchemaDefn.structure` (primitive: type, length; compound; collection).
  Read-only keys: `generated`, `imported`, `formats`, `messages`. Schema generation follows the result of Task 1.
- Messages: document messages and non-rowset messages only. Versions become `Mvt` rows.
- [ ] Offline tests and implementation as in Task 3.

### Task 5: Services and service operations

**Files:** create `CodeAssist/Managed/ServiceChanges.cs` and `CodeAssist/Managed/ServiceOperationChanges.cs`.

- Service: writable `description`, `type`, `namespace`. `operations` is read-only.
- Operation: `OperationDefn` (rest method, URI templates and their data, service link), `OperationVersionDefn` (messages
  and HTTP status), `OperationHandlerDefn` (app class OnRequest) and `RoutingDefn` (any-to-local), all in one program.
  `security` is read-only, with a pointer to the permission list.
- The handler class must exist or be created by an agent change (Waiting).
- [ ] Offline tests and implementation as in Task 3.

### Task 6: Related-file re-read, guide and docs

- [ ] After a successful Apply, call `ProjectRefresh` for the read-only owners affected: the service of a changed
      operation, a message's documents, and an operation's permission lists. Agent-changed files are never overwritten.
- [ ] `SyncGuide`: document the writable keys, the dependency order and a "building a REST service" file list.
- [ ] Spec: Status, probe results, known gaps.

### Task 7: End to end on the VM (with the user)

- [ ] Run an agent session that creates a GET and POST REST service. Apply everything from review, then call the
      service as a user with broad access.
