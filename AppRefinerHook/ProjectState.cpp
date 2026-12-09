#include "ProjectState.h"

#include <cstdio>
#include <winver.h> // PsProjectState.hpp uses the version APIs; WIN32_LEAN_AND_MEAN drops them
#include "PsProjectState.hpp"

namespace ArProjectState {

namespace {

constexpr size_t kRegionGranularity = 64 * 1024;
constexpr size_t kMaxRequestBytes   = 64 * 1024;
constexpr uint32_t kMaxRequestKeys  = 7;

// A hook-owned block of memory that AppRefiner reads with ReadProcessMemory. Kept and
// reused; grows by replacing it, which is safe because AppRefiner reads it right after
// each request and never holds the address. Touched only on App Designer's UI thread.
struct Region {
    void*  ptr = nullptr;
    size_t capacity = 0;

    // Copies bytes in; returns the address, or nullptr if the region couldn't grow.
    void* Store(const std::vector<uint8_t>& bytes) {
        if (!ptr || capacity < bytes.size()) {
            const size_t want = (bytes.size() + kRegionGranularity - 1) / kRegionGranularity * kRegionGranularity;
            void* fresh = VirtualAlloc(nullptr, want, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (!fresh) {
                char msg[128];
                sprintf_s(msg, "ProjectState: VirtualAlloc(%zu) failed, error %lu\n", want, GetLastError());
                OutputDebugStringA(msg);
                return nullptr;
            }
            Free();
            ptr = fresh;
            capacity = want;
        }
        memcpy(ptr, bytes.data(), bytes.size());
        return ptr;
    }

    void Free() {
        if (ptr) VirtualFree(ptr, 0, MEM_RELEASE);
        ptr = nullptr;
        capacity = 0;
    }
};

Region g_snapshotRegion;
Region g_resultRegion;
Region g_openDefsRegion;

// AppRefiner window that receives WM_AR_PROJECT_CHANGED while watching.
HWND g_watchTarget = nullptr;

// Module fingerprints don't change while the process runs; read them once.
const psproj::ModuleFingerprint& CachedFingerprint(int which) {
    static const psproj::ModuleFingerprint psprj = psproj::Fingerprint(L"psprj.dll");
    static const psproj::ModuleFingerprint pside = psproj::Fingerprint(L"pside.exe");
    static const psproj::ModuleFingerprint pcu   = psproj::Fingerprint(L"pscmnutils64.dll");
    return which == 0 ? psprj : which == 1 ? pside : pcu;
}

// ---- project operations ----------------------------------------------------

enum class OpState { Idle, Queued, Running, Done };

struct PendingOp {
    uint32_t                       id = 0;
    uint32_t                       op = 0;
    int32_t                        flag = 0;
    int32_t                        objectType = -1;
    psproj::UpgradeAttrs           attrs;
    std::wstring                   name;
    std::vector<psproj::ProjectKey> keys;
};

OpState   g_opState = OpState::Idle;
PendingOp g_op;
uint32_t  g_nextOpId = 1;
void*     g_opResult = nullptr;  // result block in g_resultRegion once the op is Done

class Writer {
public:
    void U16(uint16_t v) { Raw(&v, sizeof(v)); }
    void U32(uint32_t v) { Raw(&v, sizeof(v)); }
    void I32(int32_t v) { Raw(&v, sizeof(v)); }
    void Chars(const std::wstring& s) { Raw(s.data(), s.size() * sizeof(wchar_t)); }
    void Attrs(const psproj::UpgradeAttrs& a) {
        U32(a.valid ? 1 : 0);
        I32(a.sourceStatus);
        I32(a.targetStatus);
        I32(a.upgradeAction);
        I32(a.takeAction);
        I32(a.copyDone);
        I32(a.attr5);
        for (uint16_t f : a.flags) U16(f);
    }
    // Item layout shared by the snapshot and the op result (see ProjectState.h).
    void Item(const psproj::ProjectItem& item) {
        I32(item.objectType);
        I32(item.status);
        Attrs(item.attrs);
        U32(static_cast<uint32_t>(item.objectTypeName.size()));
        Chars(item.objectTypeName);
        U32(static_cast<uint32_t>(item.keys.size()));
        for (const auto& key : item.keys) {
            I32(key.classId);
            U32(static_cast<uint32_t>(key.value.size()));
            Chars(key.value);
        }
    }
    void Fingerprint(const psproj::ModuleFingerprint& fp) {
        for (uint16_t part : fp.version) U16(part);
        U32(fp.timeDateStamp);
        U32(fp.sizeOfImage);
    }
    void Patch32(size_t offset, uint32_t v) { memcpy(buf_.data() + offset, &v, sizeof(v)); }
    size_t Size() const { return buf_.size(); }
    const std::vector<uint8_t>& Bytes() const { return buf_; }

private:
    void Raw(const void* p, size_t n) {
        auto b = static_cast<const uint8_t*>(p);
        buf_.insert(buf_.end(), b, b + n);
    }
    std::vector<uint8_t> buf_;
};

// Bounds-checked reader over a copied request.
class RequestReader {
public:
    RequestReader(const uint8_t* data, size_t size) : data_(data), size_(size) {}
    bool U16(uint16_t& v) { return Raw(&v, sizeof(v)); }
    bool U32(uint32_t& v) { return Raw(&v, sizeof(v)); }
    bool I32(int32_t& v) { return Raw(&v, sizeof(v)); }
    bool Attrs(psproj::UpgradeAttrs& a) {
        uint32_t valid = 0;
        if (!U32(valid) || !I32(a.sourceStatus) || !I32(a.targetStatus) || !I32(a.upgradeAction) ||
            !I32(a.takeAction) || !I32(a.copyDone) || !I32(a.attr5)) return false;
        for (uint16_t& f : a.flags) if (!U16(f)) return false;
        a.valid = valid != 0;
        return true;
    }
    bool Chars(uint32_t count, std::wstring& out) {
        if (count > (size_ - pos_) / sizeof(wchar_t)) return false;
        out.assign(reinterpret_cast<const wchar_t*>(data_ + pos_), count);
        pos_ += count * sizeof(wchar_t);
        return true;
    }

private:
    bool Raw(void* dst, size_t n) {
        if (n > size_ - pos_) return false;
        memcpy(dst, data_ + pos_, n);
        pos_ += n;
        return true;
    }
    const uint8_t* data_;
    size_t size_;
    size_t pos_ = 0;
};

int32_t MapStatus(psproj::Status s) {
    switch (s) {
    case psproj::Status::Ok:              return Ok;
    case psproj::Status::NotInitialized:  return NotInitialized;
    case psproj::Status::NoProject:       return NoProject;
    case psproj::Status::Unsupported:     return Unsupported;
    case psproj::Status::InvalidArgument: return InvalidArgument;
    case psproj::Status::NotApplied:      return NotApplied;
    default:                              return Fault;
    }
}

std::wstring Widen(const char* ascii) {
    std::wstring out;
    for (const char* p = ascii; p && *p; ++p)
        out.push_back(static_cast<wchar_t>(static_cast<unsigned char>(*p)));
    return out;
}

std::vector<uint8_t> SerializeSnapshot(int32_t status, const std::wstring& error,
                                       const psproj::ProjectSnapshot& snap) {
    auto& reader = psproj::Reader::Instance();

    Writer w;
    w.U32(kMagic);
    w.U32(kVersion);
    w.U32(0); // totalSize, patched below
    w.I32(status);
    w.U32(static_cast<uint32_t>(snap.items.size()));
    w.U32(static_cast<uint32_t>(snap.name.size()));
    w.U32(static_cast<uint32_t>(error.size()));
    w.U32(0);
    w.I32(reader.TreeOffset());
    w.I32(reader.StatusOffset());
    w.I32(reader.ObjectTypeCount());
    w.I32(reader.NameOffset());
    w.Fingerprint(CachedFingerprint(0));
    w.Fingerprint(CachedFingerprint(1));
    w.Fingerprint(CachedFingerprint(2));
    // Header is fixed-size; keep the writer and the documented layout in step.
    if (w.Size() != kHeaderSize) OutputDebugStringA("ProjectState: header size mismatch\n");

    w.Chars(snap.name);
    w.Chars(error);
    for (const auto& item : snap.items) w.Item(item);

    w.Patch32(8, static_cast<uint32_t>(w.Size()));
    return w.Bytes();
}

std::vector<uint8_t> SerializeResult(uint32_t opId, int32_t status, int32_t appResult,
                                     const std::wstring& error,
                                     const std::vector<psproj::ProjectItem>& collateral) {
    Writer w;
    w.U32(kResultMagic);
    w.U32(kResultVersion);
    w.U32(0); // totalSize, patched below
    w.U32(opId);
    w.I32(status);
    w.I32(appResult);
    w.U32(static_cast<uint32_t>(error.size()));
    w.U32(static_cast<uint32_t>(collateral.size()));
    if (w.Size() != kResultHeaderSize) OutputDebugStringA("ProjectState: result header size mismatch\n");

    w.Chars(error);
    for (const auto& item : collateral) w.Item(item);

    w.Patch32(8, static_cast<uint32_t>(w.Size()));
    return w.Bytes();
}

std::vector<uint8_t> SerializeOpenDefinitions(int32_t status, const std::wstring& error,
                                              const std::vector<psproj::OpenDefinition>& defs) {
    Writer w;
    w.U32(kOpenDefsMagic);
    w.U32(kOpenDefsVersion);
    w.U32(0); // totalSize, patched below
    w.I32(status);
    w.U32(static_cast<uint32_t>(defs.size()));
    w.U32(static_cast<uint32_t>(error.size()));
    if (w.Size() != kOpenDefsHeaderSize) OutputDebugStringA("ProjectState: open-definitions header size mismatch\n");

    w.Chars(error);
    for (const auto& d : defs) {
        w.U32((d.modified ? 1u : 0u) | (d.isProject ? 2u : 0u));
        w.U32(static_cast<uint32_t>(d.title.size()));
        w.Chars(d.title);
        const std::wstring docClass = Widen(d.docClass.c_str());
        w.U32(static_cast<uint32_t>(docClass.size()));
        w.Chars(docClass);
        w.U32(static_cast<uint32_t>(d.keys.size()));
        for (const auto& key : d.keys) {
            w.I32(key.classId);
            w.U32(static_cast<uint32_t>(key.value.size()));
            w.Chars(key.value);
        }
    }

    w.Patch32(8, static_cast<uint32_t>(w.Size()));
    return w.Bytes();
}

bool ParseRequest(const uint8_t* data, size_t size, PendingOp& op) {
    RequestReader r(data, size);
    uint32_t magic = 0, version = 0, nameChars = 0, keyCount = 0;
    if (!r.U32(magic) || magic != kRequestMagic) return false;
    if (!r.U32(version) || version != kRequestVersion) return false;
    if (!r.U32(op.op) ||
        (op.op != OpInsertItem && op.op != OpOpenProject && op.op != OpRestoreItem &&
         op.op != OpRemoveItem && op.op != OpInsertItemTyped)) return false;
    if (!r.I32(op.flag) || !r.I32(op.objectType) || !r.Attrs(op.attrs)) return false;
    if (!r.U32(nameChars) || !r.U32(keyCount) || keyCount > kMaxRequestKeys) return false;
    if (!r.Chars(nameChars, op.name)) return false;
    op.keys.clear();
    for (uint32_t k = 0; k < keyCount; ++k) {
        psproj::ProjectKey key;
        uint32_t valueChars = 0;
        if (!r.I32(key.classId) || !r.U32(valueChars) || !r.Chars(valueChars, key.value)) return false;
        op.keys.push_back(std::move(key));
    }
    return true;
}

void LogOp(const PendingOp& op, int32_t status, int32_t appResult, const char* error, size_t collateral) {
    char msg[1024];
    const char* opName = op.op == OpInsertItem ? "InsertItem"
                       : op.op == OpInsertItemTyped ? "InsertItemTyped"
                       : op.op == OpRestoreItem ? "RestoreItem"
                       : op.op == OpRemoveItem ? "RemoveItem" : "OpenProject";
    int len = sprintf_s(msg, "ProjectState: op %u %s status=%d appResult=%d collateral=%zu error=\"%s\"",
                        op.id, opName, status, appResult, collateral, error ? error : "");
    if (op.op == OpOpenProject) {
        len += sprintf_s(msg + len, sizeof(msg) - len, " name=\"%ls\"", op.name.c_str());
    } else {
        len += sprintf_s(msg + len, sizeof(msg) - len, " flag=%d objectType=%d attrs=%s keys=",
                         op.flag, op.objectType, op.attrs.valid ? "yes" : "no");
        for (const auto& k : op.keys) {
            if (len > static_cast<int>(sizeof(msg)) - 80) break;
            len += sprintf_s(msg + len, sizeof(msg) - len, "%d=%.40ls;", k.classId, k.value.c_str());
        }
    }
    sprintf_s(msg + len, sizeof(msg) - len, "\n");
    OutputDebugStringA(msg);
}

} // namespace

LRESULT HandleRequest(WPARAM /*wParam reserved: future object-type filter*/) {
    psproj::ProjectSnapshot snap;
    int32_t status;
    std::wstring error;

    if (g_opState == OpState::Running) {
        // We're nested inside an Insert/Open (its dialog is pumping messages). The project
        // may be half-loaded, so don't walk it.
        status = Busy;
        error = L"a project operation is in progress";
    } else {
        const psproj::Status st = psproj::Reader::Instance().Snapshot(snap);
        status = MapStatus(st);
        if (st != psproj::Status::Ok) error = Widen(psproj::Reader::Instance().LastError());
    }

    const std::vector<uint8_t> bytes = SerializeSnapshot(status, error, snap);
    void* region = g_snapshotRegion.Store(bytes);

    char msg[160];
    sprintf_s(msg, "ProjectState: status=%d items=%zu bytes=%zu region=%p\n",
              static_cast<int>(status), snap.items.size(), bytes.size(), region);
    OutputDebugStringA(msg);

    return reinterpret_cast<LRESULT>(region);
}

LRESULT HandleOpRequest(HWND mainWindow, WPARAM wParam, LPARAM lParam) {
    if (g_opState == OpState::Queued || g_opState == OpState::Running) return kOpRejectedBusy;

    const auto data = reinterpret_cast<const uint8_t*>(wParam);
    const size_t size = static_cast<size_t>(lParam);
    if (!data || size == 0 || size > kMaxRequestBytes) return kOpRejectedInvalid;

    // Copy out of AppRefiner's buffer first; it may be reused once we return.
    std::vector<uint8_t> copy(data, data + size);
    PendingOp op;
    if (!ParseRequest(copy.data(), copy.size(), op)) {
        OutputDebugStringA("ProjectState: rejected malformed operation request\n");
        return kOpRejectedInvalid;
    }

    op.id = g_nextOpId++;
    if (g_nextOpId == 0) g_nextOpId = 1;  // 0 means "unknown id" to WM_AR_PROJECT_OP_RESULT
    if (!PostMessage(mainWindow, WM_AR_PROJECT_OP_RUN, 0, 0)) {
        OutputDebugStringA("ProjectState: failed to post operation\n");
        return kOpRejectedInvalid;
    }
    g_op = std::move(op);
    g_opResult = nullptr;
    g_opState = OpState::Queued;
    return static_cast<LRESULT>(g_op.id);
}

LRESULT HandleOpRun() {
    if (g_opState != OpState::Queued) return 0;
    g_opState = OpState::Running;

    auto& reader = psproj::Reader::Instance();
    int appResult = 0;
    std::vector<psproj::ProjectItem> collateral;
    psproj::Status st;
    if (g_op.op == OpInsertItem) {
        st = reader.InsertItem(g_op.keys, g_op.flag, &appResult);
    } else if (g_op.op == OpInsertItemTyped) {
        const psproj::UpgradeAttrs* attrs = g_op.attrs.valid ? &g_op.attrs : nullptr;
        st = reader.InsertItemTyped(g_op.objectType, g_op.keys, attrs, &appResult);
    } else if (g_op.op == OpRestoreItem) {
        psproj::ProjectItem item;
        item.objectType = g_op.objectType;
        item.keys = g_op.keys;
        item.attrs = g_op.attrs;  // valid = false skips the target's write-back
        st = reader.RestoreItem(item, &appResult, &collateral);
    } else if (g_op.op == OpRemoveItem) {
        psproj::ProjectItem item;
        item.objectType = g_op.objectType;
        item.keys = g_op.keys;
        st = reader.RemoveItem(item);
    } else {
        st = reader.OpenProject(g_op.name, &appResult);
    }

    const char* error = st == psproj::Status::Ok ? "" : reader.LastError();
    const int32_t status = MapStatus(st);
    g_opResult = g_resultRegion.Store(SerializeResult(g_op.id, status, appResult, Widen(error), collateral));
    LogOp(g_op, status, appResult, error, collateral.size());
    g_opState = OpState::Done;
    return 1;
}

LRESULT HandleOpResult(WPARAM wParam) {
    const uint32_t id = static_cast<uint32_t>(wParam);
    if (id == 0 || id != g_op.id) return kOpResultUnknown;
    if (g_opState != OpState::Done) return kOpResultPending;
    // A result that couldn't be stored reads as "unknown"; AppRefiner reports it as lost.
    return g_opResult ? reinterpret_cast<LRESULT>(g_opResult) : kOpResultUnknown;
}

LRESULT HandleWatch(HWND mainWindow, WPARAM wParam, LPARAM lParam) {
    auto& reader = psproj::Reader::Instance();
    if (wParam == 0) {
        g_watchTarget = nullptr;
        reader.UninstallChangeHook();
        OutputDebugStringA("ProjectState: change watch stopped\n");
        return Ok;
    }

    const HWND target = reinterpret_cast<HWND>(lParam);
    if (!target || !IsWindow(target)) return InvalidArgument;

    const psproj::Status st = reader.InstallChangeHook(mainWindow, WM_AR_PROJECT_CHANGED_INTERNAL);
    char msg[256];
    sprintf_s(msg, "ProjectState: change watch start status=%d error=\"%s\"\n",
              static_cast<int>(st), st == psproj::Status::Ok ? "" : reader.LastError());
    OutputDebugStringA(msg);
    if (st != psproj::Status::Ok) return MapStatus(st);

    g_watchTarget = target;
    // Let the first change after (re)starting through even if an earlier notification
    // was never acknowledged.
    reader.AcknowledgeChange();
    return Ok;
}

LRESULT HandleChangeNotification(HWND mainWindow, WPARAM wParam) {
    // Re-arm before forwarding: a change made from here on posts a fresh notification,
    // so AppRefiner's snapshot (taken after this) can't miss it.
    psproj::Reader::Instance().AcknowledgeChange();
    if (g_watchTarget && IsWindow(g_watchTarget)) {
        PostMessage(g_watchTarget, WM_AR_PROJECT_CHANGED, wParam, reinterpret_cast<LPARAM>(mainWindow));
    }
    return 0;
}

bool IsOperationRunning() {
    return g_opState == OpState::Running;
}

LRESULT HandleOpenDefinitions(WPARAM wParam) {
    std::vector<psproj::OpenDefinition> defs;
    int32_t status;
    std::wstring error;

    if (g_opState == OpState::Running) {
        // Nested inside an Insert/Open; windows may be opening or closing.
        status = Busy;
        error = L"a project operation is in progress";
    } else {
        const psproj::Status st = psproj::Reader::Instance().ListOpenDefinitions(defs, wParam != 0);
        status = MapStatus(st);
        if (st != psproj::Status::Ok) error = Widen(psproj::Reader::Instance().LastError());
    }

    const std::vector<uint8_t> bytes = SerializeOpenDefinitions(status, error, defs);
    void* region = g_openDefsRegion.Store(bytes);

    char msg[160];
    sprintf_s(msg, "ProjectState: open definitions status=%d count=%zu bytes=%zu region=%p\n",
              static_cast<int>(status), defs.size(), bytes.size(), region);
    OutputDebugStringA(msg);

    return reinterpret_cast<LRESULT>(region);
}

void Shutdown() {
    g_watchTarget = nullptr;
    psproj::Reader::Instance().UninstallChangeHook();
    g_snapshotRegion.Free();
    g_resultRegion.Free();
    g_openDefsRegion.Free();
    g_opResult = nullptr;
}

} // namespace ArProjectState
