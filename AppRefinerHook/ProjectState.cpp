#include "ProjectState.h"

#include <cstdio>
#include <winver.h> // PsProjectState.hpp uses the version APIs; WIN32_LEAN_AND_MEAN drops them
#include "PsProjectState.hpp"

namespace ArProjectState {

namespace {

// Hook-owned result region. Touched only on App Designer's UI thread.
void*  g_region = nullptr;
size_t g_regionCapacity = 0;

constexpr size_t kRegionGranularity = 64 * 1024;

// Module fingerprints don't change while the process runs; read them once.
const psproj::ModuleFingerprint& PsprjFingerprint() {
    static const psproj::ModuleFingerprint fp = psproj::Fingerprint(L"psprj.dll");
    return fp;
}
const psproj::ModuleFingerprint& PsideFingerprint() {
    static const psproj::ModuleFingerprint fp = psproj::Fingerprint(L"pside.exe");
    return fp;
}

class Writer {
public:
    void U16(uint16_t v) { Raw(&v, sizeof(v)); }
    void U32(uint32_t v) { Raw(&v, sizeof(v)); }
    void I32(int32_t v) { Raw(&v, sizeof(v)); }
    void Chars(const std::wstring& s) { Raw(s.data(), s.size() * sizeof(wchar_t)); }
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

int32_t MapStatus(psproj::Status s) {
    switch (s) {
    case psproj::Status::Ok:             return Ok;
    case psproj::Status::NotInitialized: return NotInitialized;
    case psproj::Status::NoProject:      return NoProject;
    case psproj::Status::Unsupported:    return Unsupported;
    default:                             return Fault;
    }
}

std::vector<uint8_t> Serialize(psproj::Status status, const psproj::ProjectSnapshot& snap) {
    auto& reader = psproj::Reader::Instance();

    std::wstring error;
    if (status != psproj::Status::Ok) {
        // LastError is ASCII.
        for (const char* p = reader.LastError(); p && *p; ++p)
            error.push_back(static_cast<wchar_t>(static_cast<unsigned char>(*p)));
    }

    Writer w;
    w.U32(kMagic);
    w.U32(kVersion);
    w.U32(0); // totalSize, patched below
    w.I32(MapStatus(status));
    w.U32(static_cast<uint32_t>(snap.items.size()));
    w.U32(static_cast<uint32_t>(snap.name.size()));
    w.U32(static_cast<uint32_t>(error.size()));
    w.U32(0);
    w.I32(reader.TreeOffset());
    w.I32(reader.StatusOffset());
    w.I32(reader.ObjectTypeCount());
    w.U32(0);
    w.Fingerprint(PsprjFingerprint());
    w.Fingerprint(PsideFingerprint());
    // Header is fixed-size; keep the writer and the documented layout in step.
    if (w.Size() != kHeaderSize) OutputDebugStringA("ProjectState: header size mismatch\n");

    w.Chars(snap.name);
    w.Chars(error);

    for (const auto& item : snap.items) {
        w.I32(item.objectType);
        w.I32(item.status);
        w.U32(static_cast<uint32_t>(item.objectTypeName.size()));
        w.Chars(item.objectTypeName);
        w.U32(static_cast<uint32_t>(item.keys.size()));
        for (const auto& key : item.keys) {
            w.I32(key.classId);
            w.U32(static_cast<uint32_t>(key.value.size()));
            w.Chars(key.value);
        }
    }

    w.Patch32(8, static_cast<uint32_t>(w.Size()));
    return w.Bytes();
}

// Makes sure the region holds at least `needed` bytes. Grows by replacing it: AppRefiner
// reads the region right after each request, so nobody holds the old address.
bool EnsureCapacity(size_t needed) {
    if (g_region && g_regionCapacity >= needed) return true;

    const size_t capacity = (needed + kRegionGranularity - 1) / kRegionGranularity * kRegionGranularity;
    void* fresh = VirtualAlloc(nullptr, capacity, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!fresh) {
        char msg[128];
        sprintf_s(msg, "ProjectState: VirtualAlloc(%zu) failed, error %lu\n", capacity, GetLastError());
        OutputDebugStringA(msg);
        return false;
    }
    if (g_region) VirtualFree(g_region, 0, MEM_RELEASE);
    g_region = fresh;
    g_regionCapacity = capacity;
    return true;
}

} // namespace

LRESULT HandleRequest(WPARAM /*wParam reserved: future object-type filter*/) {
    psproj::ProjectSnapshot snap;
    const psproj::Status status = psproj::Reader::Instance().Snapshot(snap);

    const std::vector<uint8_t> bytes = Serialize(status, snap);
    if (!EnsureCapacity(bytes.size())) return 0;
    memcpy(g_region, bytes.data(), bytes.size());

    char msg[160];
    sprintf_s(msg, "ProjectState: status=%d items=%zu bytes=%zu region=%p\n",
              static_cast<int>(status), snap.items.size(), bytes.size(), g_region);
    OutputDebugStringA(msg);

    return reinterpret_cast<LRESULT>(g_region);
}

void Shutdown() {
    if (g_region) {
        VirtualFree(g_region, 0, MEM_RELEASE);
        g_region = nullptr;
        g_regionCapacity = 0;
    }
}

} // namespace ArProjectState
