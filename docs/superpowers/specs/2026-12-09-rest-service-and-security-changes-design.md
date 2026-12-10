# REST services, app packages and security from code assist (design)

Status: built, offline-tested only (2026-12-09). Every kind plans, refuses and waits as below in the harness, and every
generated %Metadata program compiles. None has been saved to a database yet: see "Known gaps and unverified" at the end.

## Intent

The agent in an AI assist session should be able to build a working REST service from scratch in a PeopleSoft
database. Working means an external client (Postman) can send it a GET and a POST and get answers produced
by PeopleCode the agent wrote. The session decides what the service does. AppRefiner supplies the capability.

The immediate reason is a demo of managed-definition support. Every piece is also useful on its own: changing an
existing service, creating a utility app class, giving a permission list access.

### Goals

- Create, update and delete these definitions from the files project sync already writes:
  - application packages, subpackages and classes;
  - IB documents;
  - IB messages;
  - IB services;
  - IB service operations, together with their versions, URI templates, handlers and routings;
  - permission lists;
  - roles.
- Each one is applied from the review window, the same way records and fields are applied now.
- Together, these let the agent go from nothing to a REST service a client can call.

### Non-goals

- Nodes, gateways, queues, transforms and other integration definitions.
- Non-REST (SOAP / async) service operations. The format can hold them, but nothing is built or tested for them.
- Role membership (users). It is user data, and sync already leaves it out.
- Renames.

### Anti-goals (failures even if it works)

- **Any direct SQL write to the database.** Every change goes through %Metadata managers in App Designer.
  If a manager can't do something App Designer's save does, that part is refused with a clear message
  ("do X in App Designer"). It is never written to tables.
- A second file format for writing. The agent writes the exact format it reads.
- A "REST service" bundle file or tool that only fits the demo.

## Constraints

- %Metadata saves run inside pside, through the existing ExecPeopleCode path (`ManagedApplier`).
  Each Apply is one program, all-or-nothing.
- The SQL proxy returns one phantom empty row for a query that matches nothing. Every lookup filters rows on their
  key columns (see `RecordDefinitionChanges.Query`).
- %Metadata doesn't commit by itself. The applier already handles that (CommitOnOk).
- A cached `GetDefn` miss makes a later `GetDefn` return Null. Check existence with SQL or `DefnExists`.
- Probes run on EP92U058 (8.63 VM, snapshotted) with `--hostrollback`. The user has approved rolled-back probes there.

## Approaches considered

1. **One managed type per file kind, applied in dependency order (chosen).** Each kind gets an
   `IManagedDefinition`, and review holds an item back until its dependencies are applied. This keeps one format,
   and every piece is reusable. It is the most work.
2. One "REST service" file that creates everything at once. Rejected: a second format, useless for existing
   services, and only fits the demo.
3. Approach 1, plus direct SQL where %Metadata falls short. Rejected by the user: no direct SQL writes, ever.

## Design

### The pattern (same as records and fields)

The agent adds, edits or deletes a synced file. `submit_changes` checks it. Review shows an applyable item with the
diff and the list of operations. **Apply** runs one generated %Metadata program, then re-syncs the definition, which
settles the file. After a create or update, the definition is opened in App Designer (`OpenTarget`).

Each kind is one class in `CodeAssist/Managed/`, registered in `ManagedDefinitions.All`. A missing dependency
that the agent's own changes create makes the item **Waiting** ("apply X first"), through `ManagedDependency`.
A missing dependency that nothing creates refuses the submission.

### Order of dependencies

```
app package/class ─┐
document ──> message ──> service operation ──> service
                              │      ▲
                              │      └── handler app class
                              └──> permission list (service_operations) ──> role (permission_lists)
```

- A message needs its documents.
- A service operation needs its messages (request, response and URI document) and its handler class.
- A service lists its operations. An operation names its service, so creating a new service and its first operation
  needs both, applied together or service first. **Builder:** probe which order %Metadata accepts. If one save
  must contain both, do them in one program.
- A permission list's `service_operations` need the operations. A role's `permission_lists` need the lists.

Deletes run in reverse. A delete is refused (it is not Waiting) when something outside the agent's changes still
uses the definition. This is the same rule as record deletes.

### Kinds

#### Application packages and classes (`app_packages/...`)

There is no new file. The folder structure is the request:

| Agent does | Means |
|---|---|
| Adds `app_packages/PKG/SUB/Class.pcode` where PKG, SUB or Class doesn't exist | Create the missing package, subpackages and class (one `AppPackageDefn` save), then save the code into the class |
| Deletes a class's `.pcode` | Delete the class |
| Deletes the last class under a subpackage or package | Delete the subpackage or package too |

- Manager: `AppPackageDefn`, using its class and subpackage lists (`ApmClassList`, `ApmPackageList`).
- Descriptions stay blank, because a path can't hold them.
- Today a `.pcode` file in a missing class is Waiting ("create class X in App Designer"). It becomes an applyable
  create.
- **Builder:** probe whether the new class's code is saved through the existing PeopleCode save path once the class
  exists, or whether it must go in the same %Metadata save (`PeopleCodeProgram` manager). Pick whichever one save
  makes the class compile in App Designer.
- Deleting a class must delete its PeopleCode program. Probe this the way `RecordDefn` delete was checked (count
  PSPCMPROG / PSPCMTXT / PSPCMNAME rows before and after).

#### Documents (`ib_document`)

- Manager: `LogicalSchemaDefn` (structure, primitives, compounds, collections). It might also need
  `DocumentScmaMgr` / `JsonSchemaDefn` for the generated schemas.
- The file's `elements` list is the structure.
- Fields marked `generated` / `imported`, the schema files in `formats`, and `messages` are read-only. Edits to them
  are refused.
- **Biggest risk.** App Designer generates the XML and JSON schemas when a document is saved. If saving through the
  manager doesn't generate them, find the %Metadata route that does: `DocumentScmaMgr` / `JsonSchemaDefn` saves, or a
  PeopleTools API that generates the schema and is called from the Apply program. It is never written by SQL. Probe
  this first.

#### Messages (`ib_message`)

- Manager: `MessageDefn`. In scope: document-type messages (a version that points at a document) and non-rowset
  messages.
- Rowset messages (record trees) are out of scope for now, and are refused.

#### Services (`ib_service`)

- Manager: `ServiceDefn`.
- Writable: description, `type` (REST provider), namespace.
- `operations` is read-only. The operation's `service` key owns the link (see "One owner per fact").

#### Service operations (`ib_service_operation`)

The file already has `rest` (method, URI templates, URI document), `versions`, `handlers`, `routings` and
`security`. One Apply may call up to four managers:

- `OperationDefn` for the operation itself, the URI templates and the service link;
- `OperationVersionDefn` for each version and its request and response messages (with HTTP status / content type);
- `OperationHandlerDefn` for handlers (app class: package, path, class, method `OnRequest`);
- `RoutingDefn` for routings.

Rules:

- **Routing.** On save, App Designer and the Service Operations page generate the any-to-local routing for a REST
  provider operation. If `OperationDefn` doesn't generate it, Apply creates the routing from the file's `routings`
  entry through `RoutingDefn`. That is still %Metadata, not SQL. Probe what App Designer writes, and copy it.
- **`security` in this file is read-only.** Access is granted through the permission list file (one owner per fact).
  An edit here is refused, with "edit `permission_lists/X.yaml` instead".
- The handler class must exist or be created by the agent's changes (Waiting until then). Its methods are not
  checked.

#### Permission lists (`permission_lists/<CLASSID>.yaml`)

- Manager: `PermissionListDefn`.
- Writable: description, long description, timeout, `service_operations`, `web_libraries`, `pages`,
  `component_interfaces`.
- `can_start_application_server` and `allow_password_email` are security-sensitive. Changing them is refused with
  "do it in App Designer / PIA".
- Create and delete allowed. Delete is refused while a role outside the agent's changes uses the list.

#### Roles (`roles/<ROLE>.yaml`)

- Manager: `RoleDefn`.
- Writable: description, long description, `permission_lists`, allow notify / lookup.
- Role type other than static (query / PeopleCode / LDAP rules) is refused.
- Create and delete allowed. Delete is refused while user profiles use the role. That is a check only: users are
  never changed.

### One owner per fact (my call)

Some files list facts that another file owns. Only the owner is writable. The copy in the other file is read-only,
and an edit to it is refused with a pointer to the owner:

| Fact | Owner (writable) | Read-only copy |
|---|---|---|
| Operation belongs to service | operation `service` | service `operations` |
| Message uses document | message version | document `messages` |
| Permission list grants operation | permission list `service_operations` | operation `security` |
| Role includes permission list | role `permission_lists` | — |

Applying the owner changes the database under the other file. So after Apply, the applier re-reads the affected
files, using the `ProjectRefresh` path from get_definition. That path never overwrites a file the agent has changed.
If the agent did change one, it stays pending, and its own review item re-checks against the new baseline. This is
a change to the shared applier, not just the new types.

### Tools versions (my call)

Probe and verify on 8.63 (EP92U058). The managers exist in the 8.60 to 8.63 catalogues, so the types aren't
blocked on older tools. On anything else, though, they are untested. The result message doesn't claim otherwise.

### What the agent is told

- `SyncGuide` and each schema description say which keys are writable, the order dependencies are applied in, and
  that access goes through the permission list.
- A short "building a REST service" section lists the files to write. It covers the URI document, the request and
  response documents and messages, the handler class (`PS_PT:Integration:IRequestHandler`, `OnRequest`),
  `X_GET` and `X_POST` operations with routing, the service, and permission list access.
- The section doesn't say what to build.

## No manual steps (user decision)

The goal is that a REST service can be built with no manual step in App Designer or PIA. If a probe shows a manager
can't do part of what App Designer's save does, the builder looks for another %Metadata or PeopleCode-API route
before settling. A remaining "do X in App Designer" refusal is a known gap, recorded in this doc and reported to the
user. It isn't an accepted end state.

## Verification

1. **Probes first, one per manager.** Run a rolled-back PcRun program for each manager: create, update and delete.
   Compare the rows it writes with the rows App Designer writes for the same definition. Record anything missing
   (schemas, routing, version rows) in this doc before writing the type.
2. **Offline harness** (rec2 style) per type: plan, refuse and dependency cases.
3. **End to end on the VM.** In a session, have the agent create a REST service with GET and POST. Apply everything
   from review. Then call it from a client. That end-to-end run is the acceptance test.
   - Integration Broker on EP92U058 is already set up for inbound REST (user confirmed). No setup phase is needed.
   - The test call runs as a user with broad access (user decision). The agent's permission list still has to grant
     the operations, and Apply has to get that right. It just doesn't have to reach the test user through a role.

## Left to the builder

- Which manager order a new service plus its first operation needs.
- Whether the class code goes in the package save or the PeopleCode save.
- The exact refusal wording.
- The order to build the kinds in. Suggested: app packages, permission lists and roles, documents, messages,
  services and operations. That order puts the reusable pieces first and the riskiest probe (documents) early.

## Known gaps and unverified (2026-12-09)

Built: `AppClassChanges`, `DocumentChanges`, `MessageChanges`, `ServiceChanges`, `ServiceOperationChanges`,
`PermissionListChanges`, `RoleChanges` (CodeAssist/Managed), the templates `apppackage-helpers` and
`security-helpers`, re-reading related files after Apply (`ManagedPlan.Related`, `ProjectRefresh.RefreshFiles`),
and the guide section "Building a REST service".

Checked offline: property and collection names (PcRun reflection on CreateDefn objects, no database), the
plans in the harness (dependency waits, refusals, nothing-to-do, deletes in reverse), and that every generated
program compiles.

Not checked until a rolled-back live run (`probe-all.pcode`, `live-appclass.pcode`, `live-rest.pcode`):

- That each manager's SaveNewDefn / UpdateDefn / DeleteDefn returns True and writes the rows the self-checks count.
  In particular whether OperationDefn's save writes PSOPRVERDFN / PSOPRHDLR / PSSERVICEOPR itself: the program
  makes each piece match the file either way, so this only matters for the order of rows.
- The LSPRIMITIVE type code for string (10, taken from delivered JSON schemas). Other primitive types are only
  accepted as `type_N` with a code copied from a synced document until the probe lists them.
- That the gateway answers a GET and a POST on the new operation (the end-to-end test in Verification).
- Routing EFFDT: a new routing is dated 1900-01-01; deletes read the stored EFFDT.

Not built (refused with a message): compound and collection document elements, rowset messages, SOAP and REST
consumer operations, removing a version / handler / routing from an operation, a permission list's pages, web
libraries and component interfaces, dynamic roles, renames. Version parameter `queue` is ignored with a warning.

## Live results (2026-12-10, EP92U058, rolled back)

- The whole REST chain (document, message, service, handler class, operation with version / handler / routing /
  service listing, permission list, role, then every delete) ran with every step OK.
- Application packages: a root package's QUALIFYPATH is `.` (its subpackages `:`, a level-2 package its level-1
  id); every class row needs its `ClassDefn` child row (`ClassId`), else the save returns False; class rows carry
  `ClassLevel` = package level + 1.
- An AppPackageDefn save in the normal manager mode runs `DELETE ... WHERE PACKAGEROOT = :1` on PSPACKAGEDEFN /
  PSPACKAGELANG / PSAPPCLASSDEFN and inserts only the saved definition's own rows, so saving one level loses the
  rest of the tree (an unchanged update of a delivered level-1 package took its root from 7 packages / 30 classes
  to 1 / 5). pssys apmupd picks a per-definition delete instead when `MgrGetCntrl(2)->vfn[11]` says the manager is
  in mode 1, which psmgr `StartPatch` sets (patch mode, what Change Assistant uses). AppRefiner runs its
  application package programs in that mode (`PeopleCodeRunFlags.PatchMode`, hook `kPcFlagPatchMode`: vfn[18]
  SetMode(1) before the run, the old mode put back after), and then every level saves on its own (7 / 30 kept;
  ZZ_ARLIVE:Sub:Foo created and deleted level by level). The patch-mode save still bumps PSLOCK (PCM, APM) and
  PSVERSION SYS like the normal one. vfn slots 11 / 18 / 19 are the same in 8.60-8.63.
