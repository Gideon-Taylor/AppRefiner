// PsProjectState.hpp
//
// Read and modify App Designer's *live* project from inside pside.exe:
//   * Snapshot()    - project name + every item (incl. unsaved adds/removals)
//   * InsertItem()  - add a definition to the open project (also un-removes a
//                     pending-removal item: App Designer flips status 1 -> 2)
//   * OpenProject() - open a saved project by name
//   * RemoveItem()  - remove an item from the open project (unsaved), as App
//                     Designer's "Remove from Project" does
//
// See docs/Project-State-Research.md for the reverse-engineering behind this.
//
// How it works
//   app --(RTTI cast)--> IPSDevEnv --vfn[3]--> IPSProject (inside CPSPrjDoc)
//   Snapshot : walks CPSPrjDoc's live item tree (std::set<PrjItem*>)
//              PrjItem = { int objectType; CPSObjectID id; ...; int status }
//   Insert   : IPSProject vfn[2](const IPSObjectID*, int flag)   (what pstls!TlsInsertIntoProject
//              calls, minus its "insert on save" option gate)
//   Open     : CPSPrjDoc's IPSTool vfn[3](const IPSObjectID* {PROJECT, name}, int)
//   Object IDs are built with pscmnutils64!IPSObjectID::Create + AtomFind.
//
//   NOTE: IPSProject vfn 6/7 ("items by PSCLASSID") are NOT a full enumeration
//   (they return one object type per class). Don't use them for listing.
//
// Version independence (static checks on 8.60.09, 8.61.06, 8.62.03)
//   * Named exports: pssys!PjmGetCurrentProject, psprj!GetObjectTypeName,
//     pscmnutils64!{IPSObjectID::Create, IPSObjectID::ClassIDFromString, AtomFind, g_AtomNull}.
//   * MSVC RTTI for casts and type checks.
//   * Interface vtable slots (IPSDevEnv 3; IPSProject 2/7/10; IPSTool 3; IPSObjectID 9/12/13).
//   * Per-build data offsets are *derived from code* at runtime (tree, status,
//     object-type count, project-name buffer) and validated before use.
//   * Unknown build => Status::Unsupported + LastError(), never a crash.
//
// Requirements / caveats
//   * x64, MSVC (uses __try/__except and the MSVC x64 RTTI + std::_Tree layout).
//   * Call ONLY on App Designer's UI thread. Insert/Open may show App Designer
//     dialogs (e.g. "save changes?"), i.e. they can pump messages / re-enter.
//   * InsertItem/OpenProject are statically verified only - see the doc's
//     "live test" list before shipping.

#pragma once

#include <windows.h>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

#pragma comment(lib, "version.lib")
#pragma comment(lib, "user32.lib")

namespace psproj {

// ---------------------------------------------------------------------------
// Public types
// ---------------------------------------------------------------------------

struct ProjectKey {
    int          classId = 0;   // PSCLASSID (e.g. 104 APPLICATION_PACKAGE, 11 PROJECT)
    std::wstring value;         // becomes PSPROJECTITEM.OBJECTVALUEn on save
};

// PrjItem status (confirmed live on 8.61).
enum ItemStatus : int {
    RemovedUnsaved = 1,  // removed from the project, not saved yet (still in PSPROJECTITEM)
    AddedUnsaved   = 2,  // added to the project, not saved yet (not in PSPROJECTITEM)
    Saved          = 3,  // in the project and saved
};

// Upgrade-tab attributes of a project item (PrjItem block before/after the
// status field; loaded from / saved to PSPROJECTITEM via PJMPIT+0x33C..0x354).
// Raw values; known: upgradeAction 0 Copy, 1 Delete, 2 None, 3 CopyProp; takeAction 0 No, 1 Yes.
struct UpgradeAttrs {
    bool     valid = false;
    int32_t  sourceStatus = 0;   // item +0xC0  (PJMPIT +0x33C)
    int32_t  targetStatus = 0;   // item +0xC4  (PJMPIT +0x340)
    int32_t  upgradeAction = 0;  // item +0xC8  (PJMPIT +0x344)
    int32_t  takeAction = 0;     // item +0xCC  (PJMPIT +0x348)
    int32_t  copyDone = 0;       // item +0xD0  (PJMPIT +0x34C)
    int32_t  attr5 = 0;          // item +0xD4  (PJMPIT +0x354)
    uint16_t flags[4] = {};      // item +0xDC..+0xE2 (meaning not mapped yet)

    bool operator==(const UpgradeAttrs& o) const {
        return sourceStatus == o.sourceStatus && targetStatus == o.targetStatus &&
               upgradeAction == o.upgradeAction && takeAction == o.takeAction &&
               copyDone == o.copyDone && attr5 == o.attr5 &&
               std::memcmp(flags, o.flags, sizeof(flags)) == 0;
    }
};

struct ProjectItem {
    int                     objectType = -1;  // EPJMOBJTYP == PSPROJECTITEM.OBJECTTYPE
    std::wstring            objectTypeName;   // localized display name (psprj!GetObjectTypeName)
    int                     status = 0;       // ItemStatus
    std::vector<ProjectKey> keys;             // IPSObjectID keys, in order (max 7 for InsertItem)
    UpgradeAttrs            attrs;            // Upgrade-tab values (persist these for recovery)

    bool IsInProject() const { return status != RemovedUnsaved; }  // what the project tree shows
    bool IsPending()   const { return status == RemovedUnsaved || status == AddedUnsaved; }
};

struct ProjectSnapshot {
    std::wstring             name;   // empty for a new, never-saved project
    std::vector<ProjectItem> items;  // tree order (sorted by object type)
};

// One definition open in an App Designer editor window (any MDI document that
// implements IPSTool), whether or not it is in the project.
struct OpenDefinition {
    std::vector<ProjectKey> keys;       // IPSTool::GetID() keys, e.g. {RECORD, X}{FIELD, Y}{METHOD, FieldChange}
    std::wstring            title;      // CDocument::m_strTitle (window caption text)
    std::string             docClass;   // RTTI name, e.g. ".?AVCPSRedDoc@@" (diagnostics)
    bool                    modified = false;  // CDocument::IsModified() - unsaved edits
    bool                    isProject = false; // the project workspace document itself
};

struct ModuleFingerprint {
    std::wstring module;
    uint32_t     timeDateStamp = 0;
    uint32_t     sizeOfImage   = 0;
    uint16_t     version[4]    = {};
    bool         loaded        = false;
};

enum class Status {
    Ok,
    NotInitialized,  // PeopleTools modules not loaded yet / no app yet / wrong thread
    NoProject,       // no project document
    InvalidArgument, // bad keys (0 or >7, empty class) etc.
    NotApplied,      // call returned, but the project doesn't show the expected result
    Unsupported,     // a layout/shape check failed -> unknown build, refuse
    Fault            // access violation (should never happen)
};

// ---------------------------------------------------------------------------
// Implementation details
// ---------------------------------------------------------------------------
namespace detail {

// Interface vtable slots. Verified identical on 8.60.09, 8.61.06, 8.62.03.
constexpr size_t kDevEnv_GetProject = 3;   // IPSDevEnv  -> IPSProject*
constexpr size_t kProj_Refresh      = 1;   // IPSProject: doc->UpdateAllViews(NULL,0,NULL) - code anchor for UpdateAllViews
constexpr size_t kProj_InsertItem   = 2;   // IPSProject (const IPSObjectID*, int flag) -> int
constexpr size_t kProj_ItemsByClass = 7;   // IPSProject: code anchor only (offset derivation)
constexpr size_t kProj_GetName      = 10;  // IPSProject: code anchor only (name-buffer offset)
constexpr size_t kTool_Open         = 3;   // IPSTool    (const IPSObjectID*, int) -> int
constexpr size_t kOid_GetKeyCount   = 9;   // IPSObjectID () -> int
constexpr size_t kOid_GetClassID    = 12;  // IPSObjectID (int i) -> PSCLASSID
constexpr size_t kOid_GetKeyValue   = 13;  // IPSObjectID (int i) -> const wchar_t* (never null)
constexpr size_t kRef_Release       = 2;   // IPSRefCountable (virtual base): 0 GetRefCount, 1 AddRef, 2 Release

// Open-document enumeration (MFC ABI; mfc140u ordinals identical in 14.16 and 14.32).
constexpr size_t   kTool_GetID               = 2;     // IPSTool () -> const IPSObjectID* (borrowed, owned by the doc)
constexpr size_t   kDocMgr_GetFirstTemplate  = 6;     // CDocManager::GetFirstDocTemplatePosition  (#5400)
constexpr size_t   kDocMgr_GetNextTemplate   = 7;     // CDocManager::GetNextDocTemplate(POSITION&) (#5970)
constexpr size_t   kTmpl_GetFirstDoc         = 23;    // CMultiDocTemplate::GetFirstDocPosition     (#5398)
constexpr size_t   kTmpl_GetNextDoc          = 24;    // CMultiDocTemplate::GetNextDoc(POSITION&)   (#5968)
constexpr size_t   kDoc_IsModified           = 26;    // CDocument::IsModified
constexpr size_t   kDoc_SetModifiedFlag      = 27;    // CDocument::SetModifiedFlag(BOOL); MFC 14, same on 8.60-8.62
constexpr uint32_t kOrd_DocMgrFirstTemplate  = 5400;
constexpr uint32_t kOrd_DocMgrNextTemplate   = 5970;
constexpr uint32_t kOrd_TmplFirstDoc         = 5398;
constexpr uint32_t kOrd_TmplNextDoc          = 5968;
constexpr size_t   kAppDocManagerOffset      = 0xB8;  // CWinApp::m_pDocManager (8.60/8.61/8.62)
constexpr size_t   kDocTitleOffset           = 0x40;  // CDocument::m_strTitle (CString data ptr)
constexpr size_t   kMaxOpenDocs              = 4096;  // sanity cap

constexpr uint32_t kAfxGetModuleStateOrdinal = 2212;   // mfc140u; same in 14.16 and 14.32
constexpr size_t   kItemObjectIdOffset       = 0x08;   // PrjItem: CPSObjectID follows the int object type
constexpr size_t   kMaxItems                 = 200000; // sanity cap on tree size
constexpr int      kMaxKeys                  = 7;      // IPSObjectID::Create takes 7 (class, atom) pairs

inline void** Vtbl(void* obj) { return *reinterpret_cast<void***>(obj); }

// x64 MSVC member call: this in RCX, args follow, scalar/pointer return in RAX.
template <typename R, typename... A>
R VCall(void* self, size_t slot, A... args) {
    using Fn = R (*)(void*, A...);
    return reinterpret_cast<Fn>(Vtbl(self)[slot])(self, args...);
}

// ---- MSVC x64 RTTI ---------------------------------------------------------
struct RttiTypeDescriptor { void* vftable; void* spare; char name[1]; };
struct RttiCol { uint32_t signature, offset, cdOffset; int32_t typeDesc, classDesc, self; };
struct RttiChd { uint32_t signature, attributes, numBases; int32_t baseArray; };
struct RttiBcd { int32_t typeDesc; uint32_t numContained; int32_t mdisp, pdisp, vdisp;
                 uint32_t attributes; int32_t classDesc; };

inline const RttiCol* ColOf(void* obj) {
    return reinterpret_cast<const RttiCol* const*>(Vtbl(obj))[-1];
}
inline uintptr_t ColImageBase(const RttiCol* c) {
    return reinterpret_cast<uintptr_t>(c) - static_cast<uint32_t>(c->self);
}

// Mangled most-derived type name of a polymorphic object, e.g. ".?AVCPSPrjDoc@@".
inline const char* TypeName(void* obj) {
    const RttiCol* c = ColOf(obj);
    if (c->signature != 1) return nullptr;
    return reinterpret_cast<const RttiTypeDescriptor*>(ColImageBase(c) + c->typeDesc)->name;
}

// dynamic_cast<Base*>(obj) for a non-virtual base, by mangled base name.
inline void* CastToBase(void* obj, const char* baseName) {
    const RttiCol* c = ColOf(obj);
    if (c->signature != 1) return nullptr;
    const uintptr_t base     = ColImageBase(c);
    char*           complete = static_cast<char*>(obj) - c->offset;
    auto chd = reinterpret_cast<const RttiChd*>(base + c->classDesc);
    auto arr = reinterpret_cast<const int32_t*>(base + chd->baseArray);
    for (uint32_t i = 0; i < chd->numBases; ++i) {
        auto bcd = reinterpret_cast<const RttiBcd*>(base + arr[i]);
        auto td  = reinterpret_cast<const RttiTypeDescriptor*>(base + bcd->typeDesc);
        if (bcd->pdisp == -1 && std::strcmp(td->name, baseName) == 0)
            return complete + bcd->mdisp;
    }
    return nullptr;
}

inline bool AddressInModule(const void* addr, HMODULE mod) {
    HMODULE owner = nullptr;
    return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                  GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                              static_cast<LPCWSTR>(addr), &owner) && owner == mod;
}

inline bool Contains(const uint8_t* code, size_t scan, const void* needle, size_t len) {
    for (size_t i = 0; i + len <= scan; ++i)
        if (std::memcmp(code + i, needle, len) == 0) return true;
    return false;
}

// ---- code-derived values ---------------------------------------------------

// Follow "call rel32" -> "jmp [rip+rel32]" (import thunk) -> IAT value.
inline void* ResolveFirstCallThroughThunk(const uint8_t* fn, size_t scan) {
    for (size_t i = 0; i < scan; ++i) {
        if (fn[i] != 0xE8) continue;
        const uint8_t* thunk = fn + i + 5 + *reinterpret_cast<const int32_t*>(fn + i + 1);
        if (thunk[0] != 0xFF || thunk[1] != 0x25) return nullptr;
        return *reinterpret_cast<void* const*>(thunk + 6 + *reinterpret_cast<const int32_t*>(thunk + 2));
    }
    return nullptr;
}

// Item tree head (rel. IPSProject*): "mov r64,[base+X] ; cmp [base+X+10h],r64".
inline int32_t FindItemTreeOffset(const uint8_t* fn, size_t scan) {
    for (size_t i = 0; i + 14 <= scan; ++i) {
        const uint8_t rex = fn[i], modrm = fn[i + 2];
        if ((rex & 0xF8) != 0x48 || fn[i + 1] != 0x8B || (modrm >> 6) != 2 || (modrm & 7) == 4) continue;
        const int32_t disp = *reinterpret_cast<const int32_t*>(fn + i + 3);
        const uint8_t* n = fn + i + 7;
        if (n[0] != rex || n[1] != 0x39 || n[2] != modrm) continue;
        if (*reinterpret_cast<const int32_t*>(n + 3) == disp + 0x10 && disp >= 0x100 && disp <= 0x4000)
            return disp;
    }
    return 0;
}

// Item status offset: "cmp dword [reg+X], 1"   (83 /7 disp32 01).
inline int32_t FindItemStatusOffset(const uint8_t* fn, size_t scan) {
    for (size_t i = 0; i + 7 <= scan; ++i) {
        if (fn[i] == 0x83 && (fn[i + 1] & 0xF8) == 0xB8 && (fn[i + 1] & 7) != 4 && fn[i + 6] == 0x01) {
            const int32_t d = *reinterpret_cast<const int32_t*>(fn + i + 2);
            if (d >= 0xC0 && d <= 0x200) return d;
        }
    }
    return 0;
}

// Object-type loop bound: "cmp r32, imm32 ; jl" (8.60: 0x82, 8.61/8.62: 0x83).
inline int FindObjTypeCount(const uint8_t* fn, size_t scan) {
    for (size_t i = 0; i + 8 <= scan; ++i) {
        if (fn[i] == 0x81 && fn[i + 1] >= 0xF8) {
            const uint32_t imm = *reinterpret_cast<const uint32_t*>(fn + i + 2);
            const bool jl = (fn[i + 6] == 0x0F && fn[i + 7] == 0x8C) || fn[i + 6] == 0x7C;
            if (jl && imm >= 0x40 && imm <= 0x400) return static_cast<int>(imm);
        }
    }
    return 0;
}

// Name buffer (rel. IPSProject*) from GetName: "push rbx; sub rsp,30h; mov rbx,rdx; lea rdx,[rcx+X]".
inline int32_t FindNameOffset(const uint8_t* fn) {
    static const uint8_t prefix[] = {0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x48, 0x8B, 0xDA, 0x48, 0x8D, 0x91};
    if (std::memcmp(fn, prefix, sizeof(prefix)) != 0) return 0;
    return *reinterpret_cast<const int32_t*>(fn + sizeof(prefix));
}

// ---- MSVC std::_Tree node --------------------------------------------------
struct TreeNode {
    TreeNode* left;
    TreeNode* parent;
    TreeNode* right;
    char      color;
    char      isNil;
    char      pad[6];
    void*     value;    // PrjItem*
};

inline TreeNode* TreeNext(TreeNode* node) {
    if (!node->right->isNil) {
        node = node->right;
        while (!node->left->isNil) node = node->left;
        return node;
    }
    TreeNode* p = node->parent;
    while (!p->isNil && node == p->right) { node = p; p = p->parent; }
    return p;  // head when done
}

// ---- RTTI: locate a class's primary vftable by mangled name ---------------
// Finds the TypeDescriptor ".?AV<name>@@", then the Complete Object Locator
// (signature 1, offset 0) that references it, then the slot pointing at that
// COL; the vftable starts right after it.
inline void** FindVftableForTd(uint8_t* base, IMAGE_NT_HEADERS64* nt, IMAGE_SECTION_HEADER* sec, uint32_t tdRva);

inline void** FindVftable(HMODULE mod, const char* mangled) {
    auto base = reinterpret_cast<uint8_t*>(mod);
    auto nt   = reinterpret_cast<IMAGE_NT_HEADERS64*>(base + reinterpret_cast<IMAGE_DOS_HEADER*>(base)->e_lfanew);
    IMAGE_SECTION_HEADER* sec = IMAGE_FIRST_SECTION(nt);
    const size_t nameLen = std::strlen(mangled) + 1;
    // Every occurrence of the name that is laid out like a TypeDescriptor
    // ({type_info vftable != 0, spare == 0, name}) is a candidate.
    for (int ti = 0; ti < nt->FileHeader.NumberOfSections; ++ti) {
        if (sec[ti].Characteristics & IMAGE_SCN_MEM_EXECUTE) continue;
        uint8_t* ts = base + sec[ti].VirtualAddress;
        const size_t tn = sec[ti].Misc.VirtualSize;
        for (size_t to = 0x10; to + nameLen <= tn; to += 8) {   // TypeDescriptors are 8-aligned; name at +0x10
            if (ts[to] != '.' || std::memcmp(ts + to, mangled, nameLen) != 0) continue;
            auto td = reinterpret_cast<RttiTypeDescriptor*>(ts + to - 0x10);
            if (!td->vftable || td->spare) continue;
            const uint32_t tdRva = static_cast<uint32_t>(sec[ti].VirtualAddress + to - 0x10);
            if (void** vt = FindVftableForTd(base, nt, sec, tdRva)) return vt;
        }
    }
    return nullptr;
}

inline void** FindVftableForTd(uint8_t* base, IMAGE_NT_HEADERS64* nt, IMAGE_SECTION_HEADER* sec, uint32_t tdRva) {
    for (int i = 0; i < nt->FileHeader.NumberOfSections; ++i) {
        if (sec[i].Characteristics & IMAGE_SCN_MEM_EXECUTE) continue;
        uint8_t* s = base + sec[i].VirtualAddress;
        const size_t n = sec[i].Misc.VirtualSize;
        for (size_t o = 0; o + sizeof(RttiCol) <= n; o += 4) {
            auto col = reinterpret_cast<RttiCol*>(s + o);
            if (col->signature != 1 || col->offset != 0 || static_cast<uint32_t>(col->typeDesc) != tdRva ||
                static_cast<uint32_t>(col->self) != sec[i].VirtualAddress + o) continue;
            for (int j = 0; j < nt->FileHeader.NumberOfSections; ++j) {
                if (sec[j].Characteristics & IMAGE_SCN_MEM_EXECUTE) continue;
                uint8_t* t = base + sec[j].VirtualAddress;
                const size_t m = sec[j].Misc.VirtualSize;
                for (size_t q = 0; q + 16 <= m; q += 8)
                    if (*reinterpret_cast<void**>(t + q) == col) return reinterpret_cast<void**>(t + q + 8);
            }
        }
    }
    return nullptr;
}

// A vtable slot may hold an import thunk ("jmp [rip+rel32]"); return its target.
inline const void* FollowJmpThunk(const void* fn) {
    auto c = static_cast<const uint8_t*>(fn);
    if (c[0] == 0xFF && c[1] == 0x25)
        return *reinterpret_cast<void* const*>(c + 6 + *reinterpret_cast<const int32_t*>(c + 2));
    return fn;
}

// ---- IPSObjectID refcounting ----------------------------------------------
// IPSRefCountable is a *virtual* base: locate it through the vbtable at +8.
inline void ReleaseObjectId(void* oid) {
    if (!oid) return;
    auto obj    = static_cast<uint8_t*>(oid);
    auto vbtbl  = *reinterpret_cast<int32_t**>(obj + 8);
    void* vbase = obj + 8 + vbtbl[1];
    VCall<int>(vbase, kRef_Release);
}

}  // namespace detail

// ---------------------------------------------------------------------------
// Build fingerprint (for logging / telemetry)
// ---------------------------------------------------------------------------
inline ModuleFingerprint Fingerprint(const wchar_t* moduleName) {
    ModuleFingerprint fp;
    fp.module = moduleName;
    HMODULE h = GetModuleHandleW(moduleName);
    if (!h) return fp;
    fp.loaded = true;
    auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(h);
    auto nt  = reinterpret_cast<const IMAGE_NT_HEADERS64*>(reinterpret_cast<const uint8_t*>(h) + dos->e_lfanew);
    fp.timeDateStamp = nt->FileHeader.TimeDateStamp;
    fp.sizeOfImage   = nt->OptionalHeader.SizeOfImage;

    wchar_t path[MAX_PATH];
    if (GetModuleFileNameW(h, path, MAX_PATH)) {
        DWORD dummy = 0, len = GetFileVersionInfoSizeW(path, &dummy);
        std::vector<uint8_t> buf(len);
        VS_FIXEDFILEINFO* ffi = nullptr;
        UINT ffiLen = 0;
        if (len && GetFileVersionInfoW(path, 0, len, buf.data()) &&
            VerQueryValueW(buf.data(), L"\\", reinterpret_cast<void**>(&ffi), &ffiLen) && ffi) {
            fp.version[0] = HIWORD(ffi->dwFileVersionMS);
            fp.version[1] = LOWORD(ffi->dwFileVersionMS);
            fp.version[2] = HIWORD(ffi->dwFileVersionLS);
            fp.version[3] = LOWORD(ffi->dwFileVersionLS);
        }
    }
    return fp;
}

// ---------------------------------------------------------------------------
// Reader (read + write access to the live project)
// ---------------------------------------------------------------------------
class Reader {
public:
    static Reader& Instance() { static Reader r; return r; }

    const char* LastError() const { return lastError_; }   // ASCII, for logs

    // Derived layout, for logging alongside Fingerprint().
    int32_t TreeOffset() const { return treeOffset_; }
    int32_t StatusOffset() const { return statusOffset_; }
    int32_t NameOffset() const { return nameOffset_; }
    int     ObjectTypeCount() const { return objTypeCount_; }

    // Snapshot of the live project (name + all tree items, any status).
    Status Snapshot(ProjectSnapshot& out) {
        out = ProjectSnapshot{};
        if (!Init()) return state_;
        auto fn = [&]() { return SnapshotImpl(out); };
        return Guarded(fn);
    }

    // Add one definition to the open project (unsaved).
    //   keys : the item's keys as returned by Snapshot (1..7 entries).
    //   flag : 0 = only this definition (recommended);
    //          non-zero = App Designer may also add related definitions
    //          (depending on Tools > Options).
    //   appResult receives IPSProject::InsertItem's raw return value.
    // If the item is present as RemovedUnsaved, App Designer turns it into
    // AddedUnsaved (that is the "un-remove" operation).
    Status InsertItem(const std::vector<ProjectKey>& keys, int flag = 0, int* appResult = nullptr) {
        if (!Init()) return state_;
        if (keys.empty() || keys.size() > static_cast<size_t>(detail::kMaxKeys))
            return Fail(Status::InvalidArgument, "InsertItem: need 1..7 keys");
        for (auto& k : keys)
            if (k.classId <= 0) return Fail(Status::InvalidArgument, "InsertItem: key with NONE class");
        auto fn = [&]() { return InsertImpl(keys, flag, appResult); };
        return Guarded(fn);
    }

    // Add one definition of an EXPLICIT object type to the open project (unsaved),
    // bypassing App Designer's key-based classifier. Required for definitions whose
    // key classes don't uniquely identify the type - above all the Document family:
    // Document (92), Document Schema (96), JSON Document (110) and HTML Document (120)
    // all carry the base keys {LOGICALSCHEMAPACKAGE, LOGICALSCHEMA, VARIANT}, so the
    // classifier (and therefore InsertItem) collapses them all to Dependency Document
    // (95). XML Document (93) is the only representation the classifier gets right.
    //   objectType : EPJMOBJTYP (== PSPROJECTITEM.OBJECTTYPE), e.g. 92 for a Document.
    //   keys       : the item's keys exactly as a Snapshot reports them (1..7).
    //   attrs      : optional Upgrade-tab values to apply after insert (nullptr = defaults).
    //   appResult  : receives AddReconcile's raw return (1 = newly inserted, 0 = already present).
    // Unlike InsertItem(), this inserts EXACTLY the one item - it does not pull in
    // related definitions (a view's SQL, a document's representations) - which is what a
    // project generator replaying already-enumerated items wants. If the item is present
    // as RemovedUnsaved it is un-removed (status 1 -> 2), as InsertItem would do.
    // Statically derived from vfn[2]'s own callees; verify on a target build before trusting.
    Status InsertItemTyped(int objectType, const std::vector<ProjectKey>& keys,
                           const UpgradeAttrs* attrs = nullptr, int* appResult = nullptr) {
        if (!Init()) return state_;
        if (keys.empty() || keys.size() > static_cast<size_t>(detail::kMaxKeys))
            return Fail(Status::InvalidArgument, "InsertItemTyped: need 1..7 keys");
        for (auto& k : keys)
            if (k.classId <= 0) return Fail(Status::InvalidArgument, "InsertItemTyped: key with NONE class");
        auto fn = [&]() { return InsertTypedImpl(objectType, keys, attrs, appResult); };
        return Guarded(fn);
    }

    // Open a saved project by name. App Designer may prompt to save the
    // current project first. appResult receives IPSTool::Open's raw return value.
    Status OpenProject(const std::wstring& name, int* appResult = nullptr) {
        if (!Init()) return state_;
        if (name.empty()) return Fail(Status::InvalidArgument, "OpenProject: empty name");
        auto fn = [&]() { return OpenImpl(name, appResult); };
        return Guarded(fn);
    }

    // Keys to pass to InsertItem() for an item taken from a Snapshot.
    // App Designer classifies an insert by its key classes, and for App Package
    // PeopleCode (type 58) it keeps the METHOD key "OnExecute" *implicit* in the
    // tree item - without it the insert is classified as an App Package (57).
    std::vector<ProjectKey> InsertKeysFor(const ProjectItem& item) {
        std::vector<ProjectKey> keys = item.keys;
        keys.resize(SignificantKeyCount(keys));   // an empty slot would put OnExecute in the wrong position
        if (item.objectType == kAppPackagePeopleCode && Init()) {
            const int method = classIdFromString_ ? classIdFromString_(L"METHOD") : 0;  // 12
            bool hasMethod = false;
            for (auto& k : keys) hasMethod |= (k.classId == method);
            if (method > 0 && !hasMethod && keys.size() < static_cast<size_t>(detail::kMaxKeys))
                keys.push_back(ProjectKey{method, L"OnExecute"});
        }
        return keys;
    }

    // Re-insert a Snapshot item (e.g. un-remove a RemovedUnsaved item, or
    // re-add a recovered AddedUnsaved item) and VERIFY the result:
    //   Ok         - an item with the same objectType + keys is now status 2 or 3
    //                (and, if item.attrs.valid, has those Upgrade attributes again)
    //   NotApplied - App Designer did something else
    // `collateral` (optional) receives the OTHER items added or re-inserted as a
    // side effect, as they are after the call.
    //
    // The item is added by its EXPLICIT object type (InsertItemTyped) whenever the
    // snapshot supplies one - which the callers always do - so definitions the
    // key-based classifier can't place are restored correctly, the Document family
    // above all (Document 92 / Document Schema 96 / JSON 110 / HTML 120, which the
    // classifier would otherwise all turn into Dependency Document 95). The typed
    // insert adds EXACTLY the one item and pulls in no related definitions, so a
    // definition that App Designer's own insert would cascade (a view record's SQL,
    // a document's representations) must be present in the snapshot as its own item
    // and restored in its own right; `collateral` is then normally empty. Only when
    // the object type is unknown (< 0) does this fall back to the classifier insert.
    //
    // App Designer recomputes Upgrade attributes on every insert (and may log
    // "Project Item Conflict"). With restoreAttrs, RestoreItem writes back
    //   * the recorded attrs of the target item, and
    //   * the pre-insert attrs of every collateral item that already existed,
    // then tells App Designer's views to refresh (same hint its own Upgrade
    // commands use), so the Upgrade grid shows the restored values.
    Status RestoreItem(const ProjectItem& item, int* appResult = nullptr,
                       std::vector<ProjectItem>* collateral = nullptr, bool restoreAttrs = true) {
        ProjectSnapshot before, after;
        Status st = Snapshot(before);
        if (st != Status::Ok) return st;
        // Typed insert when the object type is known (it is baked into the tree item,
        // so the item's own keys - not the classifier-only OnExecute padding - are what
        // go in); classifier insert only as a fallback for a type-less item.
        st = (item.objectType >= 0)
                 ? InsertItemTyped(item.objectType, item.keys, nullptr, appResult)
                 : InsertItem(InsertKeysFor(item), 0, appResult);
        if (st != Status::Ok) return st;

        if (restoreAttrs) {
            ProjectSnapshot mid;
            st = Snapshot(mid);
            if (st != Status::Ok) return st;
            if (item.attrs.valid) {
                auto fn = [&]() { return WriteAttrsImpl(item); };
                st = Guarded(fn);
                if (st != Status::Ok) return st;
            }
            // Collateral items that existed before: put their attrs back.
            for (auto& m : mid.items) {
                if (SameItem(m, item) || m.status == RemovedUnsaved) continue;
                for (auto& b : before.items) {
                    if (!SameItem(m, b) || !b.attrs.valid || m.attrs == b.attrs) continue;
                    auto fn = [&]() { return WriteAttrsImpl(b); };
                    Guarded(fn);   // best effort; verified below via `collateral`
                    break;
                }
            }
        }
        RefreshViews();   // best effort; harmless if unavailable

        st = Snapshot(after);
        if (st != Status::Ok) return st;

        bool ok = false;
        for (auto& a : after.items)
            if (SameItem(a, item) && (a.status == AddedUnsaved || a.status == Saved) &&
                (!restoreAttrs || !item.attrs.valid || a.attrs == item.attrs)) ok = true;
        if (collateral) {
            collateral->clear();
            for (auto& a : after.items) {
                if (SameItem(a, item)) continue;
                bool unchanged = false;
                for (auto& b : before.items)
                    if (SameItem(a, b) && a.status == b.status && a.attrs == b.attrs) { unchanged = true; break; }
                if (!unchanged) collateral->push_back(a);
            }
        }
        if (!ok) return Fail(Status::NotApplied, "RestoreItem: expected item not added/un-removed");
        return Status::Ok;
    }

    // Remove an item from the open project (unsaved) the way App Designer's own
    // "Remove from Project" does (psprj tree view, menu ids 0x9C0B / 0xCF16): the tree
    // item's status becomes RemovedUnsaved, the document's per-object-type item count
    // drops by one, the document is marked modified and the views are refreshed with
    // CPrjHint{1, 0x83}. Saving then deletes the item's PSPROJECTITEM row. Only the
    // exact item is removed (the menu also removes items under a selected tree folder).
    //   Ok         - the item is now RemovedUnsaved (or already was)
    //   NotApplied - no such item in the project, or it didn't end up removed
    Status RemoveItem(const ProjectItem& item) {
        if (!Init()) return state_;
        bool changed = false;
        auto fn = [&]() { return RemoveImpl(item, changed); };
        Status st = Guarded(fn);
        if (st != Status::Ok) return st;
        if (changed) RefreshViews(1);   // best effort, as in RestoreItem

        ProjectSnapshot after;
        st = Snapshot(after);
        if (st != Status::Ok) return st;
        for (auto& a : after.items)
            if (SameItem(a, item) && a.status == RemovedUnsaved) return Status::Ok;
        return Fail(Status::NotApplied, "RemoveItem: item isn't marked removed afterwards");
    }

    // Ask App Designer to redraw its project views (tree + Upgrade grid):
    // CDocument::UpdateAllViews(NULL, 0, &CPrjHint{code, 0x83}). Code 2 is what its
    // "set upgrade values" commands send (use after writing item attributes); code 1
    // is what "Remove from Project" sends.
    Status RefreshViews(int32_t code = 2) {
        if (!Init()) return state_;
        auto fn = [&]() { return RefreshViewsImpl(code); };
        return Guarded(fn);
    }

    // Same object type and identical key sequence.
    // Keys up to the last one that isn't an empty slot (class 0, value blank). App Designer keeps an
    // empty third slot on a root-level App Package PeopleCode item it inserted ([104 PKG, 107 CLASS,
    // 0 " "], as PSPROJECTITEM stores it) but not on one it loaded from a saved project.
    static size_t SignificantKeyCount(const std::vector<ProjectKey>& keys) {
        size_t n = keys.size();
        while (n > 0 && keys[n - 1].classId == 0 &&
               keys[n - 1].value.find_first_not_of(L' ') == std::wstring::npos) --n;
        return n;
    }

    static bool SameItem(const ProjectItem& a, const ProjectItem& b) {
        if (a.objectType != b.objectType) return false;
        const size_t n = SignificantKeyCount(a.keys);
        if (n != SignificantKeyCount(b.keys)) return false;
        for (size_t i = 0; i < n; ++i)
            if (a.keys[i].classId != b.keys[i].classId || a.keys[i].value != b.keys[i].value) return false;
        return true;
    }

    static constexpr int kAppPackagePeopleCode = 58;  // EPJMOBJTYP

    // ---- Change notification ----------------------------------------------
    // Every project edit App Designer makes (insert, remove, Upgrade-value
    // changes, save, project load/clear) ends in the document's virtual
    // CDocument::SetModifiedFlag(BOOL) - CPSPrjDoc vtable slot 27, which it
    // overrides as "m_bModified = b". InstallChangeHook patches that slot (in
    // psprj's vtable, so it survives the doc being recreated) with a hook that
    // calls the original and then PostMessage(notifyWnd, notifyMsg, bModified, 0).
    // Notifications are coalesced: after one is posted, no more are posted
    // until AcknowledgeChange() is called (call it when handling the message,
    // *before* taking the snapshot).
    //   * UI thread only. Uninstall before your DLL unloads (or it will crash).
    //   * The message arrives after App Designer's current operation returns to
    //     the message loop, so the snapshot sees a consistent state.
    Status InstallChangeHook(HWND notifyWnd, UINT notifyMsg) {
        if (!Init()) return state_;
        if (!notifyWnd) return Fail(Status::InvalidArgument, "InstallChangeHook: no window");
        auto fn = [&]() { return InstallHookImpl(notifyWnd, notifyMsg); };
        return Guarded(fn);
    }

    void UninstallChangeHook() {
        if (!hookSlot_) return;
        DWORD old = 0;
        if (VirtualProtect(hookSlot_, sizeof(void*), PAGE_READWRITE, &old)) {
            if (*hookSlot_ == reinterpret_cast<void*>(&HookSetModifiedFlag))
                InterlockedExchangePointer(hookSlot_, reinterpret_cast<void*>(hookOriginal_));
            VirtualProtect(hookSlot_, sizeof(void*), old, &old);
        }
        hookSlot_ = nullptr;
        hookWnd_ = nullptr;
    }

    void AcknowledgeChange() { InterlockedExchange(&hookPending_, 0); }
    bool ChangeHookInstalled() const { return hookSlot_ != nullptr; }

    // ---- Open definitions -------------------------------------------------
    // Every definition currently open in an App Designer editor window, in or
    // out of the project. Walks the same structure App Designer uses to find an
    // already-open definition: app->m_pDocManager (CPSIDEObjectManager) ->
    // doc templates -> documents -> dynamic_cast<IPSTool*> -> GetID().
    //   * UI thread only. Doesn't need a project to be open.
    //   * PeopleCode editor windows report the program currently shown
    //     (switching the event drop-down changes the METHOD key).
    //   * includeProject: also return the project workspace document (class PROJECT).
    Status ListOpenDefinitions(std::vector<OpenDefinition>& out, bool includeProject = false) {
        out.clear();
        if (!Init()) return state_;
        auto fn = [&]() { return ListOpenImpl(out, includeProject); };
        return Guarded(fn);
    }

    // PSCLASSID from its PeopleTools name ("PROJECT", "RECORD", ...); 0 = NONE/unknown.
    int ClassIdFromString(const wchar_t* name) {
        if (!Init() || !classIdFromString_) return 0;
        return classIdFromString_(name);
    }

private:
    using PfnAfxGetModuleState    = void* (*)();
    using PfnPjmGetCurrentProject = wchar_t* (*)();
    using PfnGetObjectTypeName    = const wchar_t* (*)(int);
    using PfnFree                 = void (*)(void*);
    using PfnAtomFind             = void** (*)(void** ret, const wchar_t* s);        // ATOMPTR == { const wchar_t* }
    using PfnClassIdFromString    = int (*)(const wchar_t*);
    using PfnUpdateAllViews       = void (*)(void* doc, void* pSender, intptr_t lHint, void* pHint);  // CDocument::UpdateAllViews
    using PfnCreateObjectId       = void** (*)(void** ret,                            // CPSRefCountedPtr<IPSObjectID>
                                               int c1, void* const* a1, int c2, void* const* a2,
                                               int c3, void* const* a3, int c4, void* const* a4,
                                               int c5, void* const* a5, int c6, void* const* a6,
                                               int c7, void* const* a7);

    Status Fail(Status s, const char* why) {
        if (s == Status::Unsupported || s == Status::NotInitialized) state_ = s;
        lastError_ = why;
        return s;
    }

    // AppRefiner change: a write-path check failure disables the write operations only.
    // Fail(Unsupported) would also latch state_ and switch Snapshot() off, but capture
    // should keep running on a build where only the write path is unverified.
    Status FailHook(const char* why) {
        lastError_ = why;
        return Status::Unsupported;
    }

    Status FailWrite(const char* why) {
        writeUnsupported_ = true;
        lastError_ = why;
        return Status::Unsupported;
    }

    template <typename F>
    Status Guarded(F& fn) {   // no unwindable objects in this frame (C2712)
        Status st = Status::Fault;
        __try {
            st = fn();
        } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER
                                                                      : EXCEPTION_CONTINUE_SEARCH) {
            st = Status::Fault;
            lastError_ = "access violation inside App Designer call";
        }
        return st;
    }

    bool Init() {
        if (state_ == Status::Ok) return true;
        if (state_ == Status::Unsupported) return false;  // don't retry a bad build

        HMODULE pssys = GetModuleHandleW(L"pssys.dll");
        HMODULE psprj = GetModuleHandleW(L"psprj.dll");
        HMODULE pstls = GetModuleHandleW(L"pstls.dll");
        HMODULE pcu   = GetModuleHandleW(L"pscmnutils64.dll");
        HMODULE mfc   = GetModuleHandleW(L"mfc140u.dll");
        HMODULE ucrt  = GetModuleHandleW(L"ucrtbase.dll");
        if (!pssys || !psprj || !pstls || !pcu || !mfc || !ucrt) {
            Fail(Status::NotInitialized, "PeopleTools modules not loaded yet");
            return false;
        }
        psprj_ = psprj;
        pstls_ = pstls;
        mfc_   = mfc;

        pjmGetCurrentProject_ = reinterpret_cast<PfnPjmGetCurrentProject>(
            GetProcAddress(pssys, "?PjmGetCurrentProject@@YAPEA_WXZ"));
        getObjectTypeName_ = reinterpret_cast<PfnGetObjectTypeName>(GetProcAddress(psprj, "GetObjectTypeName"));
        free_ = reinterpret_cast<PfnFree>(GetProcAddress(ucrt, "free"));
        atomFind_ = reinterpret_cast<PfnAtomFind>(GetProcAddress(pcu, "?AtomFind@@YA?AVATOMPTR@@PEB_W@Z"));
        atomNull_ = reinterpret_cast<void* const*>(GetProcAddress(pcu, "?g_AtomNull@@3VATOMPTR@@A"));
        classIdFromString_ = reinterpret_cast<PfnClassIdFromString>(
            GetProcAddress(pcu, "?ClassIDFromString@IPSObjectID@@SA?AW4PSCLASSID@@PEB_W@Z"));
        createObjectId_ = reinterpret_cast<PfnCreateObjectId>(GetProcAddress(pcu,
            "?Create@IPSObjectID@@SA?AV?$CPSRefCountedPtr@UIPSObjectID@@@@W4PSCLASSID@@AEBVATOMPTR@@010101010101@Z"));
        insertHook_ = reinterpret_cast<const uint8_t*>(
            GetProcAddress(pstls, "?TlsInsertIntoProject@@YAXPEBUIPSObjectID@@H@Z"));
        if (!pjmGetCurrentProject_ || !free_) {
            Fail(Status::Unsupported, "missing pssys/ucrt export");
            return false;
        }
        // Write-path exports are optional for Snapshot(); checked when used.

        void* afx = detail::ResolveFirstCallThroughThunk(
            reinterpret_cast<const uint8_t*>(pjmGetCurrentProject_), 16);
        if (!afx || !detail::AddressInModule(afx, mfc))
            afx = reinterpret_cast<void*>(GetProcAddress(mfc, MAKEINTRESOURCEA(detail::kAfxGetModuleStateOrdinal)));
        if (!afx || !detail::AddressInModule(afx, mfc)) {
            Fail(Status::Unsupported, "cannot resolve AfxGetModuleState");
            return false;
        }
        afxGetModuleState_ = reinterpret_cast<PfnAfxGetModuleState>(afx);

        state_ = Status::Ok;
        lastError_ = "";
        return true;
    }

    void* GetApp() {
        void* moduleState = afxGetModuleState_();
        return moduleState ? *reinterpret_cast<void**>(static_cast<uint8_t*>(moduleState) + 8)  // m_pCurrentWinApp
                           : nullptr;
    }

    // One-time check that the doc manager / template slots are MFC's.
    bool ValidateDocEnum(void* docMgr, void* tmpl) {
        using namespace detail;
        auto is = [&](void* obj, size_t slot, uint32_t ord) {
            const void* want = reinterpret_cast<const void*>(GetProcAddress(mfc_, MAKEINTRESOURCEA(ord)));
            return want && FollowJmpThunk(Vtbl(obj)[slot]) == want;
        };
        if (!docEnumMgrOk_) {
            if (!is(docMgr, kDocMgr_GetFirstTemplate, kOrd_DocMgrFirstTemplate) ||
                !is(docMgr, kDocMgr_GetNextTemplate, kOrd_DocMgrNextTemplate)) {
                FailHook("CDocManager template-enumeration slots are not MFC's"); return false;
            }
            docEnumMgrOk_ = true;
        }
        if (tmpl && !docEnumTmplOk_) {
            if (!is(tmpl, kTmpl_GetFirstDoc, kOrd_TmplFirstDoc) || !is(tmpl, kTmpl_GetNextDoc, kOrd_TmplNextDoc)) {
                FailHook("CDocTemplate document-enumeration slots are not MFC's"); return false;
            }
            docEnumTmplOk_ = true;
        }
        return true;
    }

    Status ListOpenImpl(std::vector<OpenDefinition>& out, bool includeProject) {
        using namespace detail;
        void* app = GetApp();
        if (!app) return Fail(Status::NotInitialized, "no CWinApp (wrong thread or too early?)");
        if (!CastToBase(app, ".?AVCWinApp@@")) return FailHook("app is not a CWinApp");
        void* docMgr = *reinterpret_cast<void**>(static_cast<uint8_t*>(app) + kAppDocManagerOffset);
        if (!docMgr) return Status::Ok;   // no doc manager yet -> nothing open
        const char* mgrName = TypeName(docMgr);
        if (!mgrName || std::strcmp(mgrName, ".?AVCPSIDEObjectManager@@") != 0)
            return FailHook("CWinApp+0xB8 is not CPSIDEObjectManager");
        if (!ValidateDocEnum(docMgr, nullptr)) return Status::Unsupported;
        if (projectClassId_ <= 0 && classIdFromString_) projectClassId_ = classIdFromString_(L"PROJECT");

        size_t guard = 0;
        void* tpos = VCall<void*>(docMgr, kDocMgr_GetFirstTemplate);
        while (tpos) {
            void* tmpl = VCall<void*>(docMgr, kDocMgr_GetNextTemplate, &tpos);
            if (++guard > kMaxOpenDocs) return FailHook("template list walk runaway");
            if (!tmpl || CastToBase(tmpl, ".?AVCMultiDocTemplate@@") != tmpl) continue;
            if (!ValidateDocEnum(docMgr, tmpl)) return Status::Unsupported;

            void* dpos = VCall<void*>(tmpl, kTmpl_GetFirstDoc);
            while (dpos) {
                void* doc = VCall<void*>(tmpl, kTmpl_GetNextDoc, &dpos);
                if (++guard > kMaxOpenDocs) return FailHook("document list walk runaway");
                if (!doc || CastToBase(doc, ".?AVCDocument@@") != doc) continue;
                void* tool = CastToBase(doc, ".?AUIPSTool@@");
                if (!tool) continue;                        // not a definition editor
                void* oid = VCall<void*>(tool, kTool_GetID);
                if (!oid) continue;
                const char* oidName = TypeName(oid);
                if (!oidName || std::strcmp(oidName, ".?AVCPSObjectID@@") != 0) continue;

                OpenDefinition d;
                const int keys = VCall<int>(oid, kOid_GetKeyCount);
                if (keys < 0 || keys > kMaxKeys) continue;
                for (int k = 0; k < keys; ++k) {
                    ProjectKey key;
                    key.classId = VCall<int>(oid, kOid_GetClassID, k);
                    if (const wchar_t* v = VCall<const wchar_t*>(oid, kOid_GetKeyValue, k)) key.value = v;
                    d.keys.push_back(std::move(key));
                }
                d.isProject = !d.keys.empty() && d.keys[0].classId == projectClassId_;
                if (d.isProject && !includeProject) continue;
                if (const char* dn = TypeName(doc)) d.docClass = dn;
                if (auto t = *reinterpret_cast<const wchar_t* const*>(static_cast<uint8_t*>(doc) + kDocTitleOffset))
                    d.title = t;
                d.modified = VCall<int>(doc, kDoc_IsModified) != 0;
                out.push_back(std::move(d));
            }
        }
        return Status::Ok;
    }

    // app -> IPSDevEnv -> IPSProject (validated). Returns Ok and sets proj.
    Status GetProject(void*& proj) {
        using namespace detail;
        proj = nullptr;
        void* moduleState = afxGetModuleState_();
        void* app = moduleState ? *reinterpret_cast<void**>(static_cast<uint8_t*>(moduleState) + 8)  // m_pCurrentWinApp
                                : nullptr;
        if (!app) return Fail(Status::NotInitialized, "no CWinApp (wrong thread or too early?)");
        void* devEnv = CastToBase(app, ".?AUIPSDevEnv@@");
        if (!devEnv) return Fail(Status::Unsupported, "app does not implement IPSDevEnv");
        proj = VCall<void*>(devEnv, kDevEnv_GetProject);
        if (!proj) return Status::NoProject;
        if (!ValidateProject(proj)) return state_;
        return Status::Ok;
    }

    // One-time validation of IPSProject + derivation of per-build offsets.
    bool ValidateProject(void* proj) {
        if (projectValidated_) return true;
        using namespace detail;
        void** vt = Vtbl(proj);
        if (!AddressInModule(vt, psprj_)) { Fail(Status::Unsupported, "IPSProject vtable not in psprj"); return false; }

        const char* tn = TypeName(proj);
        if (!tn || std::strcmp(tn, ".?AVCPSPrjDoc@@") != 0) { Fail(Status::Unsupported, "project is not CPSPrjDoc"); return false; }
        if (CastToBase(proj, ".?AUIPSProject@@") != proj) { Fail(Status::Unsupported, "IPSProject subobject mismatch"); return false; }

        auto code = static_cast<const uint8_t*>(vt[kProj_ItemsByClass]);
        treeOffset_   = FindItemTreeOffset(code, 0x600);
        statusOffset_ = FindItemStatusOffset(code, 0x600);
        objTypeCount_ = FindObjTypeCount(code, 0x600);
        nameOffset_   = FindNameOffset(static_cast<const uint8_t*>(vt[kProj_GetName]));
        if (!treeOffset_)   { Fail(Status::Unsupported, "item tree offset not found"); return false; }
        if (!statusOffset_) { Fail(Status::Unsupported, "item status offset not found"); return false; }
        if (!objTypeCount_) { Fail(Status::Unsupported, "object type count not found"); return false; }
        if (!nameOffset_)   { Fail(Status::Unsupported, "project name offset not found"); return false; }

        projectValidated_ = true;
        return true;
    }

    bool ValidateItem(void* item) {
        if (itemValidated_) return true;
        void* oid = static_cast<uint8_t*>(item) + detail::kItemObjectIdOffset;
        const char* tn = detail::TypeName(oid);
        if (!tn || std::strcmp(tn, ".?AVCPSObjectID@@") != 0) { Fail(Status::Unsupported, "item+8 is not CPSObjectID"); return false; }
        if (!detail::AddressInModule(detail::Vtbl(oid), psprj_)) { Fail(Status::Unsupported, "CPSObjectID vtable not in psprj"); return false; }
        oidVtbl_ = detail::Vtbl(oid);
        itemValidated_ = true;
        return true;
    }

    // One-time checks for the write path.
    bool ValidateWritePath(void* proj) {
        if (writeValidated_) return true;
        if (writeUnsupported_) return false;  // AppRefiner: checked once; don't retry a bad build
        using namespace detail;
        if (!atomFind_ || !atomNull_ || !createObjectId_ || !classIdFromString_) {
            FailWrite("missing pscmnutils64 object-id exports"); return false;
        }
        // PROJECT class id must resolve (11 on 8.60-8.62).
        projectClassId_ = classIdFromString_(L"PROJECT");
        if (projectClassId_ <= 0) { FailWrite("ClassIDFromString(PROJECT) failed"); return false; }

        // Slot 2 really is "insert": pstls!TlsInsertIntoProject ends with
        //   call [rax+18h] (IPSDevEnv::GetProject) ... then IPSProject vfn[2], either
        //   "call [r9+10h]" (8.60/8.61) or "mov r9,[rcx+10h] ; call r9" (8.62).
        //   8.63 is built with Control Flow Guard: "mov rax,[rax+18h]" / "mov rax,[rcx+10h]", each
        //   followed by a call through the CFG dispatch thunk (same slots).
        if (!insertHook_) { FailWrite("missing pstls!TlsInsertIntoProject"); return false; }
        static const uint8_t callGetProject[] = {0xFF, 0x50, 0x18};
        static const uint8_t callInsertA[]    = {0x41, 0xFF, 0x51, 0x10};
        static const uint8_t callInsertB[]    = {0x4C, 0x8B, 0x49, 0x10};
        static const uint8_t cfgGetProject[]  = {0x48, 0x8B, 0x40, 0x18};  // 8.63: mov rax,[rax+18h]
        static const uint8_t cfgInsert[]      = {0x48, 0x8B, 0x41, 0x10};  // 8.63: mov rax,[rcx+10h]
        const bool getProjectOk = Contains(insertHook_, 0xC0, callGetProject, sizeof(callGetProject)) ||
                                  Contains(insertHook_, 0xC0, cfgGetProject, sizeof(cfgGetProject));
        const bool insertOk = Contains(insertHook_, 0xC0, callInsertA, sizeof(callInsertA)) ||
                              Contains(insertHook_, 0xC0, callInsertB, sizeof(callInsertB)) ||
                              Contains(insertHook_, 0xC0, cfgInsert, sizeof(cfgInsert));
        if (!getProjectOk || !insertOk) {
            FailWrite("TlsInsertIntoProject shape changed (insert slot unverified)"); return false;
        }

        // IPSTool::Open must reference the project-name buffer (IPSTool-relative).
        void* tool = CastToBase(proj, ".?AUIPSTool@@");
        if (!tool) { FailWrite("CPSPrjDoc has no IPSTool"); return false; }
        const int32_t toolDelta = static_cast<int32_t>(static_cast<uint8_t*>(proj) - static_cast<uint8_t*>(tool));
        const int32_t needle = nameOffset_ + toolDelta;
        if (!Contains(static_cast<const uint8_t*>(Vtbl(tool)[kTool_Open]), 0x200, &needle, sizeof(needle))) {
            FailWrite("IPSTool::Open shape changed"); return false;
        }
        writeValidated_ = true;
        return true;
    }

    // Build a refcounted IPSObjectID (caller must ReleaseObjectId).
    void* MakeObjectId(const std::vector<ProjectKey>& keys) {
        void* atoms[detail::kMaxKeys] = {};
        int   cls[detail::kMaxKeys]   = {};
        for (size_t i = 0; i < keys.size(); ++i) {
            atomFind_(&atoms[i], keys[i].value.c_str());   // find-or-add, interned (never freed)
            cls[i] = keys[i].classId;
        }
        void* const* a[detail::kMaxKeys];
        for (int i = 0; i < detail::kMaxKeys; ++i)
            a[i] = (static_cast<size_t>(i) < keys.size()) ? &atoms[i] : atomNull_;
        void* oid = nullptr;
        createObjectId_(&oid, cls[0], a[0], cls[1], a[1], cls[2], a[2], cls[3], a[3],
                        cls[4], a[4], cls[5], a[5], cls[6], a[6]);
        return oid;
    }

    Status SnapshotImpl(ProjectSnapshot& out) {
        using namespace detail;
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;

        if (wchar_t* nm = pjmGetCurrentProject_()) { out.name = nm; free_(nm); }

        auto base = static_cast<uint8_t*>(proj) + treeOffset_;
        TreeNode* head = *reinterpret_cast<TreeNode**>(base);
        size_t    size = *reinterpret_cast<size_t*>(base + sizeof(void*));
        if (!head || !head->isNil || size > kMaxItems)
            return Fail(Status::Unsupported, "item tree header invalid");

        out.items.reserve(size);
        size_t walked = 0;
        for (TreeNode* n = head->left; n != head; n = TreeNext(n)) {
            if (++walked > size) return Fail(Status::Unsupported, "item tree walk exceeded size");
            auto item = static_cast<uint8_t*>(n->value);
            if (!item) continue;
            if (!ValidateItem(item)) return state_;
            void* oid = item + kItemObjectIdOffset;
            if (Vtbl(oid) != oidVtbl_) return Fail(Status::Unsupported, "unexpected item object type");

            ProjectItem pi;
            ReadItem(item, pi, true);
            out.items.push_back(std::move(pi));
        }
        if (walked != size) return Fail(Status::Unsupported, "item tree size mismatch");
        return Status::Ok;
    }

    // Upgrade attributes sit around the status field: [status-0x18, status+0x0C).
    uint8_t* AttrBase(uint8_t* item) const { return item + statusOffset_ - 0x18; }

    void ReadItem(uint8_t* item, ProjectItem& pi, bool withName) {
        using namespace detail;
        void* oid = item + kItemObjectIdOffset;
        pi.objectType = *reinterpret_cast<int*>(item);
        pi.status     = *reinterpret_cast<int*>(item + statusOffset_);
        if (withName && getObjectTypeName_ && pi.objectType >= 0 && pi.objectType < objTypeCount_)
            if (const wchar_t* tn = getObjectTypeName_(pi.objectType)) pi.objectTypeName = tn;

        const int keys = VCall<int>(oid, kOid_GetKeyCount);
        for (int k = 0; k < keys; ++k) {
            ProjectKey key;
            key.classId = VCall<int>(oid, kOid_GetClassID, k);
            key.value   = VCall<const wchar_t*>(oid, kOid_GetKeyValue, k);
            pi.keys.push_back(std::move(key));
        }
        if (statusOffset_ >= 0x18) {
            const uint8_t* a = AttrBase(item);
            UpgradeAttrs& u = pi.attrs;
            std::memcpy(&u.sourceStatus,  a + 0x00, 4);
            std::memcpy(&u.targetStatus,  a + 0x04, 4);
            std::memcpy(&u.upgradeAction, a + 0x08, 4);
            std::memcpy(&u.takeAction,    a + 0x0C, 4);
            std::memcpy(&u.copyDone,      a + 0x10, 4);
            std::memcpy(&u.attr5,         a + 0x14, 4);
            std::memcpy(u.flags,          a + 0x1C, sizeof(u.flags));   // skips status at +0x18
            u.valid = true;
        }
    }

    using PfnSetModifiedFlag = void (*)(void* doc, int bModified);   // CDocument::SetModifiedFlag(BOOL)

    // Hook state is static: the hook function has no other way to reach it.
    static inline PfnSetModifiedFlag hookOriginal_ = nullptr;
    static inline HWND               hookWnd_ = nullptr;
    static inline UINT               hookMsg_ = 0;
    static inline volatile LONG      hookPending_ = 0;
    static inline void**             hookSlot_ = nullptr;

    static void HookSetModifiedFlag(void* doc, int bModified) {
        hookOriginal_(doc, bModified);
        if (hookWnd_ && InterlockedExchange(&hookPending_, 1) == 0)
            PostMessageW(hookWnd_, hookMsg_, static_cast<WPARAM>(bModified), 0);
    }

    Status InstallHookImpl(HWND wnd, UINT msg) {
        using namespace detail;
        if (hookSlot_) { hookWnd_ = wnd; hookMsg_ = msg; return Status::Ok; }   // already installed
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;
        void* doc = static_cast<uint8_t*>(proj) - ColOf(proj)->offset;           // CPSPrjDoc
        void** vt = Vtbl(doc);
        if (!AddressInModule(vt, psprj_)) return FailHook("CPSPrjDoc vtable not in psprj");
        auto target = static_cast<const uint8_t*>(vt[kDoc_SetModifiedFlag]);
        // CPSPrjDoc::SetModifiedFlag = "mov [rcx+disp32], edx ; ret"
        if (!(target[0] == 0x89 && target[1] == 0x91 && target[6] == 0xC3))
            return FailHook("SetModifiedFlag slot shape changed");

        hookOriginal_ = reinterpret_cast<PfnSetModifiedFlag>(vt[kDoc_SetModifiedFlag]);
        hookWnd_ = wnd;
        hookMsg_ = msg;
        hookPending_ = 0;
        void** slot = &vt[kDoc_SetModifiedFlag];
        DWORD old = 0;
        if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old))
            return Fail(Status::NotApplied, "VirtualProtect failed on vtable");
        InterlockedExchangePointer(slot, reinterpret_cast<void*>(&HookSetModifiedFlag));
        VirtualProtect(slot, sizeof(void*), old, &old);
        FlushInstructionCache(GetCurrentProcess(), slot, sizeof(void*));
        hookSlot_ = slot;
        return Status::Ok;
    }

    Status RefreshViewsImpl(int32_t code) {
        using namespace detail;
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;
        if (!viewsResolved_) {
            viewsResolved_ = true;
            // IPSProject vfn[1] = "sub rsp,28h; add rcx,-188h; xor r9d,r9d; xor r8d,r8d; xor edx,edx;
            // call UpdateAllViews" (identical on 8.60-8.62) -> take UpdateAllViews from its import thunk.
            auto s1 = static_cast<const uint8_t*>(Vtbl(proj)[kProj_Refresh]);
            static const uint8_t prefix[] = {0x48, 0x83, 0xEC, 0x28, 0x48, 0x81, 0xC1};
            void* uav = std::memcmp(s1, prefix, sizeof(prefix)) == 0 ? ResolveFirstCallThroughThunk(s1, 0x20) : nullptr;
            if (uav && AddressInModule(uav, mfc_)) updateAllViews_ = reinterpret_cast<PfnUpdateAllViews>(uav);
            prjHintVtbl_ = FindVftable(psprj_, ".?AVCPrjHint@@");
        }
        if (!updateAllViews_ || !prjHintVtbl_) return Fail(Status::NotApplied, "RefreshViews: UpdateAllViews/CPrjHint not found");
        struct PrjHint { void** vtbl; int32_t code; int32_t objectType; } hint{prjHintVtbl_, code, 0x83};
        void* doc = static_cast<uint8_t*>(proj) - ColOf(proj)->offset;   // CPSPrjDoc (complete object)
        updateAllViews_(doc, nullptr, 0, &hint);
        return Status::Ok;
    }

    // Write recorded Upgrade attributes back into the live tree item matching `want`.
    Status WriteAttrsImpl(const ProjectItem& want) {
        using namespace detail;
        if (statusOffset_ < 0x18) return FailWrite("attribute block offset unknown");
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;
        auto base = static_cast<uint8_t*>(proj) + treeOffset_;
        TreeNode* head = *reinterpret_cast<TreeNode**>(base);
        size_t    size = *reinterpret_cast<size_t*>(base + sizeof(void*));
        size_t walked = 0;
        for (TreeNode* n = head->left; n != head; n = TreeNext(n)) {
            if (++walked > size) return Fail(Status::Unsupported, "item tree walk exceeded size");
            auto item = static_cast<uint8_t*>(n->value);
            if (!item || *reinterpret_cast<int*>(item) != want.objectType) continue;
            if (Vtbl(item + kItemObjectIdOffset) != oidVtbl_) continue;
            ProjectItem cur;
            ReadItem(item, cur, false);
            if (!SameItem(cur, want) || cur.status == RemovedUnsaved) continue;
            uint8_t* a = AttrBase(item);
            const UpgradeAttrs& u = want.attrs;
            std::memcpy(a + 0x00, &u.sourceStatus,  4);
            std::memcpy(a + 0x04, &u.targetStatus,  4);
            std::memcpy(a + 0x08, &u.upgradeAction, 4);
            std::memcpy(a + 0x0C, &u.takeAction,    4);
            std::memcpy(a + 0x10, &u.copyDone,      4);
            std::memcpy(a + 0x14, &u.attr5,         4);
            std::memcpy(a + 0x1C, u.flags,          sizeof(u.flags));
            return Status::Ok;
        }
        return Fail(Status::NotApplied, "RestoreItem: inserted item not found to restore attributes");
    }

    // Mark the live tree item matching `want` RemovedUnsaved, as App Designer's remove does
    // (see RemoveItem). `changed` is false when it already was.
    Status RemoveImpl(const ProjectItem& want, bool& changed) {
        using namespace detail;
        changed = false;
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;
        if (!ValidateWritePath(proj)) return Status::Unsupported;
        if (!ResolveRemove()) return Status::Unsupported;
        if (want.objectType < 0 || want.objectType >= objTypeCount_)
            return Fail(Status::InvalidArgument, "RemoveItem: object type out of range");

        auto base = static_cast<uint8_t*>(proj) + treeOffset_;
        TreeNode* head = *reinterpret_cast<TreeNode**>(base);
        size_t    size = *reinterpret_cast<size_t*>(base + sizeof(void*));
        size_t walked = 0;
        for (TreeNode* n = head->left; n != head; n = TreeNext(n)) {
            if (++walked > size) return Fail(Status::Unsupported, "item tree walk exceeded size");
            auto item = static_cast<uint8_t*>(n->value);
            if (!item || *reinterpret_cast<int*>(item) != want.objectType) continue;
            if (Vtbl(item + kItemObjectIdOffset) != oidVtbl_) continue;
            ProjectItem cur;
            ReadItem(item, cur, false);
            if (!SameItem(cur, want)) continue;
            if (cur.status == RemovedUnsaved) return Status::Ok;

            // psprj: MarkRemoved(node) sets item->status = 1; then the per-type count
            // (doc + typeCountOffset_)[objectType] is decremented; then SetModifiedFlag(TRUE).
            *reinterpret_cast<int32_t*>(item + statusOffset_) = RemovedUnsaved;
            void* doc = static_cast<uint8_t*>(proj) - ColOf(proj)->offset;   // CPSPrjDoc
            auto counts = reinterpret_cast<int32_t*>(static_cast<uint8_t*>(doc) + typeCountOffset_);
            --counts[want.objectType];
            changed = true;
            reinterpret_cast<PfnSetModifiedFlag>(Vtbl(doc)[kDoc_SetModifiedFlag])(doc, 1);
            return Status::Ok;
        }
        return Fail(Status::NotApplied, "RemoveItem: item not in the project");
    }

    // The document's per-object-type item count array, derived once from App Designer's
    // own remove code:
    //   1. the "mark removed" helper - "mov rax,[rcx+8]; mov dword [rax+status],1;
    //      mov dword [rcx+1Ch],0; ret" - unique in psprj, its status displacement equal to
    //      the status offset already derived;
    //   2. its only caller, the tree view's remove, which next calls the count update;
    //   3. that function's shape gives the offset:
    //        8.60/8.61: movsxd rax,edx; lea rdx,[rcx+rax*4]; mov eax,[rdx+X]; dec eax; mov [rdx+X],eax; ret
    //        8.62:      movsxd rax,edx; dec dword [rcx+rax*4+X]; mov eax,[rcx+rax*4+X]; ret
    // (statically checked: 0xF28 on 8.60.09, 0xF3C on 8.61.06, 0x10DC on 8.62.03).
    bool ResolveRemove() {
        if (!removeResolved_) {
            removeResolved_ = true;
            removeError_ = DeriveTypeCountOffset();
        }
        // Not FailWrite: an unknown remove shape mustn't disable insert/restore.
        if (removeError_) { Fail(Status::Unsupported, removeError_); return false; }
        return true;
    }

    const char* DeriveTypeCountOffset() {
        using namespace detail;
        auto base = reinterpret_cast<const uint8_t*>(psprj_);
        auto nt   = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + reinterpret_cast<const IMAGE_DOS_HEADER*>(base)->e_lfanew);
        auto sec  = IMAGE_FIRST_SECTION(nt);
        static const uint8_t markHead[] = {0x48, 0x8B, 0x41, 0x08, 0xC7, 0x80};
        static const uint8_t markTail[] = {0x01, 0x00, 0x00, 0x00, 0xC7, 0x41, 0x1C, 0x00, 0x00, 0x00, 0x00, 0xC3};

        for (int si = 0; si < nt->FileHeader.NumberOfSections; ++si) {
            if (!(sec[si].Characteristics & IMAGE_SCN_MEM_EXECUTE)) continue;
            const uint8_t* t = base + sec[si].VirtualAddress;
            const size_t   n = sec[si].Misc.VirtualSize;
            if (n < 64) continue;

            const uint8_t* mark = nullptr;
            int marks = 0;
            for (size_t i = 0; i + 22 <= n; ++i) {
                if (std::memcmp(t + i, markHead, sizeof(markHead)) != 0) continue;
                if (std::memcmp(t + i + 10, markTail, sizeof(markTail)) != 0) continue;
                mark = t + i;
                ++marks;
            }
            if (marks == 0) continue;
            if (marks != 1) return "remove: mark-removed helper isn't unique";
            if (*reinterpret_cast<const int32_t*>(mark + 6) != statusOffset_)
                return "remove: mark-removed helper uses a different status offset";

            for (size_t i = 0; i + 5 <= n; ++i) {
                if (t[i] != 0xE8 || t + i + 5 + *reinterpret_cast<const int32_t*>(t + i + 1) != mark) continue;
                for (size_t j = i + 5; j < i + 40 && j + 5 <= n; ++j) {
                    if (t[j] != 0xE8) continue;
                    const uint8_t* fn = t + j + 5 + *reinterpret_cast<const int32_t*>(t + j + 1);
                    if (fn < t || fn + 24 > t + n) continue;
                    int32_t off = 0;
                    if (DecodeTypeCountUpdate(fn, off) && off > 0 && off < 0x10000) {
                        typeCountOffset_ = off;
                        return nullptr;
                    }
                }
            }
            return "remove: per-type item count update not found";
        }
        return "remove: mark-removed helper not found";
    }

    static bool DecodeTypeCountUpdate(const uint8_t* f, int32_t& off) {
        static const uint8_t a0[] = {0x48, 0x63, 0xC2, 0x48, 0x8D, 0x14, 0x81, 0x8B, 0x82};
        static const uint8_t a1[] = {0xFF, 0xC8, 0x89, 0x82};
        static const uint8_t b0[] = {0x48, 0x63, 0xC2, 0xFF, 0x8C, 0x81};
        static const uint8_t b1[] = {0x8B, 0x84, 0x81};
        if (std::memcmp(f, a0, sizeof(a0)) == 0 && std::memcmp(f + 13, a1, sizeof(a1)) == 0 && f[21] == 0xC3 &&
            std::memcmp(f + 9, f + 17, 4) == 0) {
            off = *reinterpret_cast<const int32_t*>(f + 9);
            return true;
        }
        if (std::memcmp(f, b0, sizeof(b0)) == 0 && std::memcmp(f + 10, b1, sizeof(b1)) == 0 && f[17] == 0xC3 &&
            std::memcmp(f + 6, f + 13, 4) == 0) {
            off = *reinterpret_cast<const int32_t*>(f + 6);
            return true;
        }
        return false;
    }

    Status InsertImpl(const std::vector<ProjectKey>& keys, int flag, int* appResult) {
        using namespace detail;
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;
        if (!ValidateWritePath(proj)) return Status::Unsupported;

        void* oid = MakeObjectId(keys);
        if (!oid) return Fail(Status::Fault, "IPSObjectID::Create returned null");
        const char* tn = TypeName(oid);
        if (!tn || std::strcmp(tn, ".?AVCPSObjectID@@") != 0 ||
            VCall<int>(oid, kOid_GetKeyCount) != static_cast<int>(keys.size())) {
            ReleaseObjectId(oid);
            return FailWrite("created object id failed validation");
        }
        const int r = VCall<int>(proj, kProj_InsertItem, static_cast<const void*>(oid), flag);
        ReleaseObjectId(oid);
        if (appResult) *appResult = r;
        return Status::Ok;
    }

    // Live tree item matching (objectType + keys), or nullptr. Caller is on the UI thread.
    uint8_t* FindItemInTree(void* proj, const ProjectItem& want) {
        using namespace detail;
        auto base = static_cast<uint8_t*>(proj) + treeOffset_;
        TreeNode* head = *reinterpret_cast<TreeNode**>(base);
        size_t    size = *reinterpret_cast<size_t*>(base + sizeof(void*));
        if (!head || !head->isNil || size > kMaxItems) return nullptr;
        size_t walked = 0;
        for (TreeNode* n = head->left; n != head; n = TreeNext(n)) {
            if (++walked > size) return nullptr;
            auto item = static_cast<uint8_t*>(n->value);
            if (!item || *reinterpret_cast<int*>(item) != want.objectType) continue;
            if (Vtbl(item + kItemObjectIdOffset) != oidVtbl_) continue;
            ProjectItem cur;
            ReadItem(item, cur, false);
            if (SameItem(cur, want)) return item;
        }
        return nullptr;
    }

    Status InsertTypedImpl(int objectType, const std::vector<ProjectKey>& keys,
                           const UpgradeAttrs* attrs, int* appResult) {
        using namespace detail;
        if (appResult) *appResult = 0;
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;
        if (!ValidateWritePath(proj)) return Status::Unsupported;
        if (!ResolveTypedInsert(proj)) return Status::Unsupported;
        if (objectType < 0 || objectType >= objTypeCount_)
            return Fail(Status::InvalidArgument, "InsertItemTyped: object type out of range");

        void* doc = static_cast<uint8_t*>(proj) - ColOf(proj)->offset;   // CPSPrjDoc
        ProjectItem want;
        want.objectType = objectType;
        want.keys       = keys;
        if (attrs && attrs->valid) want.attrs = *attrs;

        // Already in the set? The set is ordered by (objectType, keys), so an item with
        // this type and these keys is a distinct entry we must reconcile rather than
        // re-insert (re-inserting would not adopt our heap item -> a leak via AddReconcile's
        // match path). Handle the cases App Designer's insert does, without the classifier.
        if (uint8_t* existing = FindItemInTree(proj, want)) {
            int32_t* status = reinterpret_cast<int32_t*>(existing + statusOffset_);
            if (*status == RemovedUnsaved) {
                // Un-remove, mirroring AddReconcile's status-1 path: status 1 -> 2 and bump
                // the per-object-type count; then mark modified.
                if (!ResolveRemove()) return Status::Unsupported;   // provides typeCountOffset_
                *status = AddedUnsaved;
                auto counts = reinterpret_cast<int32_t*>(static_cast<uint8_t*>(doc) + typeCountOffset_);
                ++counts[objectType];
                reinterpret_cast<PfnSetModifiedFlag>(Vtbl(doc)[kDoc_SetModifiedFlag])(doc, 1);
            }
            if (attrs && attrs->valid) WriteAttrsImpl(want);
            RefreshViewsImpl(attrs && attrs->valid ? 2 : 1);
            if (appResult) *appResult = 0;
            return Status::Ok;
        }

        // Not present: build a PrjItem that carries the explicit object type and let
        // AddReconcile insert it. This is exactly what vfn[2] does, minus the classifier.
        void* oid = MakeObjectId(keys);
        if (!oid) return Fail(Status::Fault, "IPSObjectID::Create returned null");
        const char* tn = TypeName(oid);
        if (!tn || std::strcmp(tn, ".?AVCPSObjectID@@") != 0 ||
            VCall<int>(oid, kOid_GetKeyCount) != static_cast<int>(keys.size())) {
            ReleaseObjectId(oid);
            return FailWrite("created object id failed validation");
        }

        auto item = static_cast<uint8_t*>(psprjNew_(0xE8));   // psprj's operator new (MFC heap; matches its delete)
        if (!item) { ReleaseObjectId(oid); return Fail(Status::Fault, "PrjItem allocation failed"); }
        prjItemCtor_(item);                                   // type=0x83, empty CPSObjectID @+8, attrs default (status 2)
        *reinterpret_cast<int*>(item) = objectType;           // the explicit type AddReconcile keys on
        copyObjectId_(item + kItemObjectIdOffset, oid, 1);    // copy the keys into the embedded CPSObjectID
        ReleaseObjectId(oid);                                 // the embedded copy is independent

        int existed = 0;
        const int r = addReconcile_(doc, item, &existed, 1);  // reconcile/insert by (type, keys); adopts `item` on insert
        if (appResult) *appResult = r;
        // AddReconcile is App Designer's own add/reconcile primitive, and a normal return
        // means the (objectType, keys) item IS in the set now: r==1 it inserted a new node
        // (and took ownership of `item`); r==0 it was already present and reconciled/
        // un-removed (our absence pre-check can transiently miss an item, and AddReconcile
        // handles that - in that case `item` is unreferenced and reclaimed when the document
        // is cleared; we don't free it, psprj owns its operator delete). That return is the
        // authoritative success signal. We deliberately do NOT re-walk the tree to "confirm"
        // here: the SetModifiedFlag/RefreshViews that follow can rebuild the project document
        // (especially for a Document, whose insert refreshes document views), leaving `proj`
        // and the node pointers stale and a walk falsely reporting the item missing. A caller
        // that needs end-to-end confirmation takes a fresh snapshot afterward - RestoreItem
        // does, and verifies there.
        reinterpret_cast<PfnSetModifiedFlag>(Vtbl(doc)[kDoc_SetModifiedFlag])(doc, 1);
        if (attrs && attrs->valid) WriteAttrsImpl(want);
        RefreshViewsImpl(attrs && attrs->valid ? 2 : 1);
        return Status::Ok;
    }

    // Resolve the four psprj internals a typed insert needs, out of IPSProject::vfn[2]'s
    // body (the classify-based InsertItem). vfn[2] allocates a 0xE8 PrjItem, builds a
    // template with the key classes and calls AddReconcile; we reuse the same callees but
    // set the object type ourselves instead of letting the classifier derive it. Resolved
    // once; a failure disables ONLY the typed insert (not Snapshot or the other writes).
    bool ResolveTypedInsert(void* proj) {
        if (!typedResolved_) { typedResolved_ = true; typedError_ = DeriveTypedInsert(proj); }
        if (typedError_) { lastError_ = typedError_; return false; }
        // Belt-and-suspenders: a fault mid-derivation (caught by Guarded) could leave
        // typedResolved_ set with null pointers; never call through those.
        if (!psprjNew_ || !prjItemCtor_ || !copyObjectId_ || !addReconcile_) {
            lastError_ = "typed insert: resolution incomplete"; return false;
        }
        return true;
    }

    // Each callee is identified by its own prologue (so caller-side stack offsets, which
    // move between builds, don't matter), reached through vfn[2]'s direct calls:
    //   psprjNew     : operator new - target of "mov ecx,0E8h ; call" (a jmp thunk).
    //   prjItemCtor  : PrjItem default ctor - "push rbx; sub rsp,20h; mov rbx,rcx; ..."
    //                  and it writes status 2 at +0xD8 (confirms it's the PrjItem ctor).
    //   copyObjectId : CPSObjectID copy/assign (saves rbx/rsi/rdi/rcx, pushes r14).
    //   addReconcile : add/reconcile a PrjItem into the doc's item set by (type, keys).
    const char* DeriveTypedInsert(void* proj) {
        using namespace detail;
        auto fn = static_cast<const uint8_t*>(Vtbl(proj)[kProj_InsertItem]);
        if (!AddressInModule(fn, psprj_)) return "typed insert: InsertItem not in psprj";
        constexpr size_t kScan = 0x1000;

        // operator new via the 0xE8 (PrjItem) allocation site: "B9 E8 00 00 00  E8 rel32".
        static const uint8_t allocAnchor[] = {0xB9, 0xE8, 0x00, 0x00, 0x00, 0xE8};
        const uint8_t* psprjNew = nullptr;
        for (size_t i = 0; i + 10 <= kScan; ++i) {
            if (std::memcmp(fn + i, allocAnchor, sizeof(allocAnchor)) != 0) continue;
            const uint8_t* e8 = fn + i + 5;
            psprjNew = e8 + 5 + *reinterpret_cast<const int32_t*>(e8 + 1);
            break;
        }
        if (!psprjNew || !AddressInModule(psprjNew, psprj_)) return "typed insert: operator new not found";

        static const uint8_t ctorSig[]  = {0x40,0x53,0x48,0x83,0xEC,0x20,0x48,0x8B,0xD9};
        static const uint8_t ctorMark[] = {0xC7,0x83,0xD8,0x00,0x00,0x00,0x02,0x00,0x00,0x00};  // mov [rbx+0D8h],2
        static const uint8_t copySig[]  = {0x48,0x89,0x5C,0x24,0x10,0x48,0x89,0x74,0x24,0x18,
                                           0x48,0x89,0x7C,0x24,0x20};
        static const uint8_t reconSig[] = {0x48,0x89,0x5C,0x24,0x20,0x55,0x56,0x57,0x41,0x54,
                                           0x41,0x55,0x41,0x56,0x41,0x57,0x48,0x8D,0xAC,0x24};
        const uint8_t* ctor = nullptr, * copy = nullptr, * recon = nullptr;
        for (size_t i = 0; i + 5 <= kScan; ++i) {
            if (fn[i] != 0xE8) continue;
            const uint8_t* t = fn + i + 5 + *reinterpret_cast<const int32_t*>(fn + i + 1);
            if (!AddressInModule(t, psprj_)) continue;
            if (!ctor && std::memcmp(t, ctorSig, sizeof(ctorSig)) == 0 && Contains(t, 0x40, ctorMark, sizeof(ctorMark)))
                ctor = t;
            else if (!copy && std::memcmp(t, copySig, sizeof(copySig)) == 0)
                copy = t;
            else if (!recon && std::memcmp(t, reconSig, sizeof(reconSig)) == 0)
                recon = t;
        }
        if (!ctor)  return "typed insert: PrjItem ctor not found";
        if (!copy)  return "typed insert: CPSObjectID copy not found";
        if (!recon) return "typed insert: AddReconcile not found";

        psprjNew_     = reinterpret_cast<PfnPsprjNew>(const_cast<uint8_t*>(psprjNew));
        prjItemCtor_  = reinterpret_cast<PfnPrjItemCtor>(const_cast<uint8_t*>(ctor));
        copyObjectId_ = reinterpret_cast<PfnCopyObjectId>(const_cast<uint8_t*>(copy));
        addReconcile_ = reinterpret_cast<PfnAddReconcile>(const_cast<uint8_t*>(recon));
        return nullptr;
    }

    Status OpenImpl(const std::wstring& name, int* appResult) {
        using namespace detail;
        void* proj = nullptr;
        Status st = GetProject(proj);
        if (st != Status::Ok) return st;
        if (!ValidateWritePath(proj)) return Status::Unsupported;

        std::vector<ProjectKey> keys(1);
        keys[0].classId = projectClassId_;
        keys[0].value   = name;
        void* tool = CastToBase(proj, ".?AUIPSTool@@");
        if (!tool) return FailWrite("CPSPrjDoc has no IPSTool");
        void* oid = MakeObjectId(keys);
        if (!oid) return Fail(Status::Fault, "IPSObjectID::Create returned null");
        const int r = VCall<int>(tool, kTool_Open, static_cast<const void*>(oid), 0);
        ReleaseObjectId(oid);
        if (appResult) *appResult = r;
        return Status::Ok;
    }

    Status      state_ = Status::NotInitialized;
    const char* lastError_ = "not initialized";
    bool        docEnumMgrOk_ = false;
    bool        docEnumTmplOk_ = false;
    HMODULE     psprj_ = nullptr;
    HMODULE     pstls_ = nullptr;
    HMODULE     mfc_ = nullptr;
    bool        viewsResolved_ = false;
    void**      prjHintVtbl_ = nullptr;
    bool        projectValidated_ = false;
    bool        itemValidated_ = false;
    bool        writeValidated_ = false;
    bool        writeUnsupported_ = false;
    void**      oidVtbl_ = nullptr;
    int32_t     treeOffset_ = 0;
    int32_t     statusOffset_ = 0;
    int32_t     nameOffset_ = 0;
    int         objTypeCount_ = 0;
    int         projectClassId_ = 0;
    bool        removeResolved_ = false;
    const char* removeError_ = nullptr;
    int32_t     typeCountOffset_ = 0;

    // Typed insert (InsertItemTyped): psprj internals resolved out of vfn[2]'s body.
    using PfnPsprjNew     = void* (*)(size_t);                       // operator new(size_t)
    using PfnPrjItemCtor  = void* (*)(void* item);                   // PrjItem default ctor
    using PfnCopyObjectId = void* (*)(void* dstOid, void* srcOid, int construct);  // CPSObjectID copy
    using PfnAddReconcile = int   (*)(void* doc, void* item, int* existed, int report);
    bool            typedResolved_ = false;
    const char*     typedError_ = nullptr;
    PfnPsprjNew     psprjNew_ = nullptr;
    PfnPrjItemCtor  prjItemCtor_ = nullptr;
    PfnCopyObjectId copyObjectId_ = nullptr;
    PfnAddReconcile addReconcile_ = nullptr;

    PfnAfxGetModuleState    afxGetModuleState_ = nullptr;
    PfnPjmGetCurrentProject pjmGetCurrentProject_ = nullptr;
    PfnGetObjectTypeName    getObjectTypeName_ = nullptr;
    PfnFree                 free_ = nullptr;
    PfnAtomFind             atomFind_ = nullptr;
    void* const*            atomNull_ = nullptr;
    PfnClassIdFromString    classIdFromString_ = nullptr;
    PfnCreateObjectId       createObjectId_ = nullptr;
    PfnUpdateAllViews       updateAllViews_ = nullptr;
    const uint8_t*          insertHook_ = nullptr;
};

}  // namespace psproj
