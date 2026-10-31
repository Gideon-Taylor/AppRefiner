// PsProjectState.hpp
//
// Read App Designer's *live* project (name + every item, including items added
// but not yet saved, and brand-new unsaved projects) from inside pside.exe.
//
// See docs/Project-State-Research.md for the reverse-engineering behind this.
//
// How it works
//   app --(RTTI cast)--> IPSDevEnv --vfn[3]--> IPSProject (inside CPSPrjDoc)
//   then walks CPSPrjDoc's live item tree (std::set<PrjItem*>) directly.
//   Each PrjItem = { int objectType; CPSObjectID id; ...; int status @+0xD8 }.
//
//   NOTE: IPSProject's own "items by PSCLASSID" methods (vfn 6/7) are NOT a
//   full enumeration - they return items of the *first* object type whose
//   class matches (e.g. App Package hides App Package PeopleCode). Don't use
//   them for listing.
//
// Version independence (verified on 8.60.09, 8.61.06, 8.62.03)
//   * Named exports: pssys!PjmGetCurrentProject, psprj!GetObjectTypeName.
//   * MSVC RTTI for the IPSDevEnv cast and for type checks.
//   * Interface vtable slots (IPSDevEnv 3, IPSProject 7, IPSObjectID 9/12/13).
//   * Per-build data offsets are *derived from code* at runtime:
//       - item-tree offset  : "mov r64,[reg+X] ; cmp [reg+X+10h],r64" in IPSProject vfn[7]
//                             (8.60 0xB68, 8.61 0xB78, 8.62 0xD18 - relative to IPSProject*)
//       - item status offset: "cmp dword [reg+X],1" in IPSProject vfn[7] (0xD8 on all three)
//       - object-type count : "cmp r32,imm32 ; jl" in IPSProject vfn[7] (0x82 / 0x83 / 0x83)
//   * Everything is validated (RTTI names, tree invariants) before use;
//     unknown build => Status::Unsupported, never a crash.
//
// Requirements / caveats
//   * x64, MSVC (uses __try/__except and the MSVC x64 RTTI + std::_Tree layout).
//   * Call ONLY on App Designer's UI thread. The doc is not synchronized.
//   * Snapshot copies everything out; no pointers into App Designer are kept.
//
// Usage
//   psproj::ProjectSnapshot snap;
//   if (psproj::Reader::Instance().Snapshot(snap) == psproj::Status::Ok) { ... }

#pragma once

#include <windows.h>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

#pragma comment(lib, "version.lib")

namespace psproj {

// ---------------------------------------------------------------------------
// Public types
// ---------------------------------------------------------------------------

struct ProjectKey {
    int          classId = 0;   // PSCLASSID
    std::wstring value;         // becomes PSPROJECTITEM.OBJECTVALUEn on save
};

struct ProjectItem {
    int                     objectType = -1;  // EPJMOBJTYP == PSPROJECTITEM.OBJECTTYPE (e.g. 57 App Package, 58 App Package PeopleCode)
    std::wstring            objectTypeName;   // localized display name from psprj!GetObjectTypeName
    int                     status = 0;       // raw PrjItem status (+0xD8). App Designer's own enumeration
                                              // skips 1; save skips 3. Meaning not yet confirmed - see doc.
    std::vector<ProjectKey> keys;             // IPSObjectID keys, in order
};

struct ProjectSnapshot {
    std::wstring             name;   // empty for a new, never-saved project
    std::vector<ProjectItem> items;  // tree order (sorted by object type)
};

struct ModuleFingerprint {
    std::wstring module;
    uint32_t     timeDateStamp = 0;  // IMAGE_FILE_HEADER.TimeDateStamp
    uint32_t     sizeOfImage   = 0;  // IMAGE_OPTIONAL_HEADER.SizeOfImage
    uint16_t     version[4]    = {}; // VS_FIXEDFILEINFO, e.g. 8.61.6.0
    bool         loaded        = false;
};

enum class Status {
    Ok,
    NotInitialized,  // a required PeopleTools module is not loaded yet / no app yet
    NoProject,       // no project document
    Unsupported,     // a layout/shape check failed -> unknown build, refuse
    Fault            // access violation while reading (should never happen)
};

// ---------------------------------------------------------------------------
// Implementation details
// ---------------------------------------------------------------------------
namespace detail {

// Interface vtable slots. Verified identical on 8.60.09, 8.61.06, 8.62.03.
constexpr size_t kDevEnv_GetProject = 3;   // IPSDevEnv  -> IPSProject*
constexpr size_t kProj_ItemsByClass = 7;   // IPSProject: only used as a code anchor (offset derivation)
constexpr size_t kOid_GetKeyCount   = 9;   // IPSObjectID () -> int
constexpr size_t kOid_GetClassID    = 12;  // IPSObjectID (int i) -> PSCLASSID
constexpr size_t kOid_GetKeyValue   = 13;  // IPSObjectID (int i) -> const wchar_t* (never null)

constexpr uint32_t kAfxGetModuleStateOrdinal = 2212;  // mfc140u; same in 14.16 and 14.32
constexpr size_t   kItemObjectIdOffset       = 0x08;  // PrjItem: CPSObjectID follows the int object type
constexpr size_t   kMaxItems                 = 200000; // sanity cap on tree size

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
// Version-independent: e.g. IPSDevEnv sits at +0x968 in 8.60/8.61 and +0xB00 in 8.62.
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

// Item tree head offset (relative to IPSProject*):
//   mov r64,[base+X] ; cmp [base+X+10h],r64        (REX.W 8B /r disp32 ; REX.W 39 /r disp32)
// The +10h field is the doc's tree cursor (iterator) that sits after {head, size}.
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

// Item status offset: "cmp dword [reg+X], 1"   (83 /7 disp32 01), X in a plausible range.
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

}  // namespace detail

// ---------------------------------------------------------------------------
// Build fingerprint (for logging / telemetry / an optional override table)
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
// Reader
// ---------------------------------------------------------------------------
class Reader {
public:
    static Reader& Instance() { static Reader r; return r; }

    // Last diagnostic (which check failed). ASCII, for logs.
    const char* LastError() const { return lastError_; }

    // Derived layout, for logging alongside Fingerprint().
    int32_t TreeOffset() const { return treeOffset_; }
    int32_t StatusOffset() const { return statusOffset_; }
    int     ObjectTypeCount() const { return objTypeCount_; }

    Status Snapshot(ProjectSnapshot& out) {
        out = ProjectSnapshot{};
        if (!Init()) return state_;
        Status st = Status::Fault;
        SnapshotSeh(out, st);
        return st;
    }

private:
    using PfnAfxGetModuleState    = void* (*)();
    using PfnPjmGetCurrentProject = wchar_t* (*)();
    using PfnGetObjectTypeName    = const wchar_t* (*)(int);
    using PfnFree                 = void (*)(void*);

    Status Fail(Status s, const char* why) { state_ = s; lastError_ = why; return s; }

    bool Init() {
        if (state_ == Status::Ok) return true;
        if (state_ == Status::Unsupported) return false;  // don't retry a bad build

        HMODULE pssys = GetModuleHandleW(L"pssys.dll");
        HMODULE psprj = GetModuleHandleW(L"psprj.dll");
        HMODULE mfc   = GetModuleHandleW(L"mfc140u.dll");
        HMODULE ucrt  = GetModuleHandleW(L"ucrtbase.dll");
        if (!pssys || !psprj || !mfc || !ucrt) {
            Fail(Status::NotInitialized, "PeopleTools modules not loaded yet");
            return false;
        }
        psprj_ = psprj;

        pjmGetCurrentProject_ = reinterpret_cast<PfnPjmGetCurrentProject>(
            GetProcAddress(pssys, "?PjmGetCurrentProject@@YAPEA_WXZ"));
        getObjectTypeName_ = reinterpret_cast<PfnGetObjectTypeName>(
            GetProcAddress(psprj, "GetObjectTypeName"));
        free_ = reinterpret_cast<PfnFree>(GetProcAddress(ucrt, "free"));
        if (!pjmGetCurrentProject_ || !free_) {
            Fail(Status::Unsupported, "missing pssys/ucrt export");
            return false;
        }

        // AfxGetModuleState: take it from the first call inside PjmGetCurrentProject
        // (exactly what pssys itself uses); fall back to the mfc140u ordinal.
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

    // One-time validation of the live IPSProject object + derivation of offsets.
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
        if (!treeOffset_)   { Fail(Status::Unsupported, "item tree offset not found"); return false; }
        if (!statusOffset_) { Fail(Status::Unsupported, "item status offset not found"); return false; }
        if (!objTypeCount_) { Fail(Status::Unsupported, "object type count not found"); return false; }

        projectValidated_ = true;
        return true;
    }

    // First item seen: its CPSObjectID must really be a CPSObjectID.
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

    // Plain C++ work; may raise an SEH exception that SnapshotSeh catches.
    Status SnapshotImpl(ProjectSnapshot& out) {
        using namespace detail;

        // 1) app -> IPSDevEnv -> IPSProject   (mirrors pssys!PjmGetCurrentProject)
        void* moduleState = afxGetModuleState_();
        void* app = moduleState ? *reinterpret_cast<void**>(static_cast<uint8_t*>(moduleState) + 8)  // m_pCurrentWinApp
                                : nullptr;
        if (!app) return Fail(Status::NotInitialized, "no CWinApp (wrong thread or too early?)");
        void* devEnv = CastToBase(app, ".?AUIPSDevEnv@@");
        if (!devEnv) return Fail(Status::Unsupported, "app does not implement IPSDevEnv");
        void* proj = VCall<void*>(devEnv, kDevEnv_GetProject);
        if (!proj) return Status::NoProject;
        if (!ValidateProject(proj)) return state_;

        // 2) name  (malloc'd copy; empty for an unsaved new project)
        if (wchar_t* nm = pjmGetCurrentProject_()) { out.name = nm; free_(nm); }

        // 3) items: in-order walk of the doc's live std::set<PrjItem*>
        auto base = static_cast<uint8_t*>(proj) + treeOffset_;
        TreeNode* head  = *reinterpret_cast<TreeNode**>(base);
        size_t    size  = *reinterpret_cast<size_t*>(base + sizeof(void*));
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
            pi.objectType = *reinterpret_cast<int*>(item);
            pi.status     = *reinterpret_cast<int*>(item + statusOffset_);
            if (getObjectTypeName_ && pi.objectType >= 0 && pi.objectType < objTypeCount_)
                if (const wchar_t* tn = getObjectTypeName_(pi.objectType)) pi.objectTypeName = tn;

            const int keys = VCall<int>(oid, kOid_GetKeyCount);
            for (int k = 0; k < keys; ++k) {
                ProjectKey key;
                key.classId = VCall<int>(oid, kOid_GetClassID, k);
                key.value   = VCall<const wchar_t*>(oid, kOid_GetKeyValue, k);
                pi.keys.push_back(std::move(key));
            }
            out.items.push_back(std::move(pi));
        }
        if (walked != size) return Fail(Status::Unsupported, "item tree size mismatch");
        return Status::Ok;
    }

    // No C++ objects with destructors in this frame (C2712).
    void SnapshotSeh(ProjectSnapshot& out, Status& st) {
        __try {
            st = SnapshotImpl(out);
        } __except (GetExceptionCode() == EXCEPTION_ACCESS_VIOLATION ? EXCEPTION_EXECUTE_HANDLER
                                                                      : EXCEPTION_CONTINUE_SEARCH) {
            st = Status::Fault;
            lastError_ = "access violation while reading project";
        }
    }

    Status      state_ = Status::NotInitialized;
    const char* lastError_ = "not initialized";
    HMODULE     psprj_ = nullptr;
    bool        projectValidated_ = false;
    bool        itemValidated_ = false;
    void**      oidVtbl_ = nullptr;
    int32_t     treeOffset_ = 0;
    int32_t     statusOffset_ = 0;
    int         objTypeCount_ = 0;

    PfnAfxGetModuleState    afxGetModuleState_ = nullptr;
    PfnPjmGetCurrentProject pjmGetCurrentProject_ = nullptr;
    PfnGetObjectTypeName    getObjectTypeName_ = nullptr;
    PfnFree                 free_ = nullptr;
};

}  // namespace psproj
