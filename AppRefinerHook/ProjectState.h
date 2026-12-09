#pragma once

#include "Common.h"

// Live project state and project operations for AppRefiner.
//
// ---------------------------------------------------------------------------
// WM_AR_GET_PROJECT_STATE (SendMessage to the main window; wParam reserved, 0)
// ---------------------------------------------------------------------------
// The snapshot is serialized into a hook-owned region in App Designer's address space.
// The region is kept and reused across requests and grows when a snapshot doesn't fit.
// AppRefiner reads it with ReadProcessMemory right after the SendMessage returns; the
// next request (or detach) may overwrite, move, or free it. Returns the region address,
// or 0 if the region couldn't be allocated.
//
// Wire format v4 (little-endian, strings are UTF-16 without terminators):
//
//   Header (96 bytes)
//     +0  uint32 magic          'ARPS' (0x53505241)
//     +4  uint32 version        4
//     +8  uint32 totalSize      bytes used in the region, header included
//     +12 int32  status         ArProjectState::Status
//     +16 uint32 itemCount
//     +20 uint32 nameChars      project name length (0 = new, never-saved project)
//     +24 uint32 errorChars     diagnostic length (0 when status == Ok)
//     +28 uint32 reserved       0
//     +32 int32  treeOffset     derived layout (0 = not derived yet)
//     +36 int32  statusOffset
//     +40 int32  objectTypeCount
//     +44 int32  nameOffset
//     +48 Fingerprint psprj.dll
//     +64 Fingerprint pside.exe
//     +80 Fingerprint pscmnutils64.dll
//   Fingerprint (16 bytes): uint16 version[4], uint32 timeDateStamp, uint32 sizeOfImage
//                           (all zero when the module isn't loaded)
//   wchar_t name[nameChars]
//   wchar_t error[errorChars]
//   Item[itemCount]           tree order (sorted by object type)
//     int32  objectType       EPJMOBJTYP (= PSPROJECTITEM.OBJECTTYPE)
//     int32  status           1 removed (unsaved), 2 added (unsaved), 3 saved
//     Attrs  attrs            Upgrade-tab values
//     uint32 typeNameChars
//     wchar_t typeName[typeNameChars]   App Designer's localized display name (may be empty)
//     uint32 keyCount
//     Key[keyCount]
//       int32  classId        PSCLASSID
//       uint32 valueChars
//       wchar_t value[valueChars]
//
//   Attrs (36 bytes): psproj::UpgradeAttrs
//     uint32 valid            0 = not read (the values below are meaningless)
//     int32  sourceStatus, targetStatus, upgradeAction, takeAction, copyDone, attr5
//     uint16 flags[4]
//
// ---------------------------------------------------------------------------
// Project operations (insert an item, restore an item, open a project)
// ---------------------------------------------------------------------------
// These can show App Designer dialogs (e.g. "save changes?"), which pump messages, so
// they never run inside a sent message. The flow is asynchronous:
//
//   1. WM_AR_PROJECT_OP (SendMessage): wParam = request address in this process,
//      lParam = request size. The hook copies the request, posts WM_AR_PROJECT_OP_RUN to
//      itself, and returns the operation id (> 0), kOpRejectedInvalid or kOpRejectedBusy.
//      The request buffer can be reused as soon as this returns.
//   2. WM_AR_PROJECT_OP_RUN (posted by the hook): runs the operation from App Designer's
//      message loop.
//   3. WM_AR_PROJECT_OP_RESULT (SendMessage): wParam = operation id. Returns
//      kOpResultUnknown, kOpResultPending, or the address of the OpResult block. The block
//      lives in a hook-owned region that the next operation reuses.
//
// Only one operation runs at a time. While it runs, WM_AR_GET_PROJECT_STATE answers
// Status::Busy (the project may be mid-load) and WM_AR_DETACH is refused.
//
// Request (little-endian):
//   +0  uint32 magic        'ARPQ' (0x51505241)
//   +4  uint32 version      3
//   +8  uint32 op           ArProjectState::Op
//   +12 int32  flag         InsertItem flag (0 = just this definition); ignored by InsertItemTyped
//   +16 int32  objectType   InsertItemTyped / RestoreItem / RemoveItem: the item's object type
//                           (EPJMOBJTYP, as a snapshot reports it)
//   +20 Attrs  attrs        InsertItemTyped / RestoreItem: Upgrade-tab values to apply (valid = 0 to skip)
//   +56 uint32 nameChars    project name (OpenProject)
//   +60 uint32 keyCount     item keys (InsertItem / RestoreItem / RemoveItem), 1..7
//   wchar_t name[nameChars]
//   Key[keyCount]           same layout as in the snapshot
//
// InsertItemTyped adds one item of an EXPLICIT object type (the request's objectType),
// bypassing App Designer's key-based classifier. It is required for definitions whose keys
// don't uniquely identify the type - the Document family above all: Document (92), Document
// Schema (96), JSON (110) and HTML (120) share the same base keys and are otherwise all
// inserted as Dependency Document (95). It inserts EXACTLY that one item (no related-
// definition cascade), un-removes it if it was RemovedUnsaved, applies attrs when valid,
// and confirms with a fresh walk that the item is now present; otherwise NotApplied.
//
// InsertItem passes the keys to App Designer exactly as given. RestoreItem takes an item
// as a snapshot reports it: it adds keys App Designer keeps implicit (App Package
// PeopleCode's METHOD=OnExecute), inserts, and confirms with a fresh snapshot that the
// item is now added or saved; otherwise it returns NotApplied. App Designer recomputes
// the Upgrade-tab values on insert, so RestoreItem then writes the recorded attrs back
// and checks they stuck. Inserting a view record also makes App Designer re-insert its
// SQL definition or query ("collateral"); RestoreItem puts those items' Upgrade-tab values
// back too, and the result lists them so AppRefiner can tell the user.
//
// RemoveItem takes an item as a snapshot reports it (keys exactly as reported) and
// removes it from the project, unsaved, as App Designer's "Remove from Project" does: the
// item stays in the tree as RemovedUnsaved and the next save deletes its PSPROJECTITEM
// row. Ok means a fresh snapshot shows it RemovedUnsaved (also when it already was);
// NotApplied means it isn't in the project.
//
// OpResult block (variable size):
//   +0  uint32 magic          'ARPR' (0x52505241)
//   +4  uint32 version        2
//   +8  uint32 totalSize      bytes, header included
//   +12 uint32 opId
//   +16 int32  status         ArProjectState::Status
//   +20 int32  appResult      App Designer's raw return value (meaning still being verified)
//   +24 uint32 errorChars
//   +28 uint32 collateralCount
//   wchar_t error[errorChars]
//   Item[collateralCount]     RestoreItem: other items the insert added or changed, as they
//                             ended up (same item layout as the snapshot)

// ---------------------------------------------------------------------------
// Change notification (WM_AR_PROJECT_WATCH)
// ---------------------------------------------------------------------------
// Start: the hook patches the project document's SetModifiedFlag (every project edit,
// save and load ends there) and returns Ok, or a failure status when the hook can't be
// installed on this build (AppRefiner then falls back to polling). Each change posts
// WM_AR_PROJECT_CHANGED to AppRefiner's window: wParam = the document's new modified
// flag (0 after a save or a project load), lParam = App Designer's main window. The
// notification is coalesced: at most one is outstanding, and the next change after it
// is delivered posts another. It arrives after App Designer's current operation has
// returned to the message loop, so a snapshot taken in response sees a consistent state.
// Stop (or detach) removes the patch; it must be gone before the hook DLL unloads.
//
// ---------------------------------------------------------------------------
// WM_AR_GET_OPEN_DEFINITIONS (SendMessage; wParam = 1 to include the project window)
// ---------------------------------------------------------------------------
// Lists the definitions open in editor windows (every MDI document that implements
// IPSTool), whether or not they are in the project and whether or not a project is open.
// Same region rules as the snapshot (own region). Returns the block address, or 0.
//
//   Header (24 bytes)
//     +0  uint32 magic        'ARPD' (0x44505241)
//     +4  uint32 version      1
//     +8  uint32 totalSize    bytes, header included
//     +12 int32  status       ArProjectState::Status
//     +16 uint32 count
//     +20 uint32 errorChars
//   wchar_t error[errorChars]
//   Definition[count]         window order (by document template)
//     uint32 flags            bit 0 = unsaved edits, bit 1 = the project window
//     uint32 titleChars
//     wchar_t title[titleChars]       window caption
//     uint32 docClassChars
//     wchar_t docClass[docClassChars] RTTI class name, e.g. ".?AVCPSRedDoc@@" (diagnostics)
//     uint32 keyCount
//     Key[keyCount]           same layout as in the snapshot. A PeopleCode window reports
//                             the event selected in its drop-down (METHOD key).

namespace ArProjectState {

constexpr uint32_t kMagic      = 0x53505241; // 'ARPS'
constexpr uint32_t kVersion    = 4;
constexpr uint32_t kHeaderSize = 96;

constexpr uint32_t kRequestMagic   = 0x51505241; // 'ARPQ'
constexpr uint32_t kRequestVersion = 3;
constexpr uint32_t kResultMagic    = 0x52505241; // 'ARPR'
constexpr uint32_t kResultVersion  = 2;
constexpr uint32_t kResultHeaderSize = 32;

constexpr uint32_t kOpenDefsMagic   = 0x44505241; // 'ARPD'
constexpr uint32_t kOpenDefsVersion = 1;
constexpr uint32_t kOpenDefsHeaderSize = 24;

constexpr LRESULT kOpRejectedInvalid = -1;
constexpr LRESULT kOpRejectedBusy    = -2;
constexpr LRESULT kOpResultUnknown   = 0;
constexpr LRESULT kOpResultPending   = 1;

enum Status : int32_t {
    Ok              = 0,
    NotInitialized  = 1, // PeopleTools modules not loaded yet / no app yet
    NoProject       = 2, // no project document
    Unsupported     = 3, // a layout/shape check failed on this build
    Fault           = 4, // access violation inside App Designer code
    InvalidArgument = 5, // bad request (e.g. 0 or more than 7 keys)
    Busy            = 6, // a project operation is running; try again
    NotApplied      = 7, // RestoreItem: the item isn't added/saved, or its attrs didn't stick
};

enum Op : uint32_t {
    OpInsertItem      = 1,
    OpOpenProject     = 2,
    OpRestoreItem     = 3,
    OpRemoveItem      = 4,
    OpInsertItemTyped = 5,
};

// WM_AR_GET_PROJECT_STATE. Must run on App Designer's UI thread.
LRESULT HandleRequest(WPARAM wParam);

// WM_AR_GET_OPEN_DEFINITIONS. Must run on App Designer's UI thread.
LRESULT HandleOpenDefinitions(WPARAM wParam);

// WM_AR_PROJECT_OP / WM_AR_PROJECT_OP_RUN / WM_AR_PROJECT_OP_RESULT (see above).
LRESULT HandleOpRequest(HWND mainWindow, WPARAM wParam, LPARAM lParam);
LRESULT HandleOpRun();
LRESULT HandleOpResult(WPARAM wParam);

// WM_AR_PROJECT_WATCH and the internal change message (see above).
LRESULT HandleWatch(HWND mainWindow, WPARAM wParam, LPARAM lParam);
LRESULT HandleChangeNotification(HWND mainWindow, WPARAM wParam);

// True while an Insert/Open call into App Designer is on the stack.
bool IsOperationRunning();

// Removes the change hook and frees the regions. Called from TearDownAndUnload, before
// the DLL unloads: the patched vtable slot points into this DLL.
void Shutdown();

} // namespace ArProjectState
