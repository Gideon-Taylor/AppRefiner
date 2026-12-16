#include "../AppRefinerHook/PeopleCodeRunner.h"
#include "../AppRefinerHook/ArPcExecApi.h"

// Compile and run a PeopleCode program inside App Designer, on its UI thread, using
// App Designer's own signed-on session. Used to drive %Metadata (create/update/delete
// definitions). Reached over the SQL proxy pipe (MsgType::ExecPeopleCode) and executed by
// HandlePump, exactly like ExecSql.
//
// Recipe (live-verified in the PcRun harness, 8.61/8.63; see 861/docs/Metadata-Research.md §9):
//   PCMPROG = FixedGlobalLock(FixedGlobalAlloc(0x42, 0x8C0)), +0x80 = 1
//   PcmParseEdit(text, 0, ..., prog, errBuf, &errStart, &errEnd, 0, NULL)   -> 0 = compile error
//   CPCHost(NULL, name); PcmEvalEdit(host, NULL, NULL, prog, 0x1B, &result, NULL, NULL)
//
// Result: the program must leave its outcome in a string variable named &result. The runner
// appends an epilogue that writes &result to a temp file (UTF-8), then reads it back, so callers
// get a string without any host-specific plumbing in the PeopleCode.
//
// Commit: %Metadata saves (SaveNewDefn/UpdateDefn/DeleteDefn) do not commit, and CommitWork()
// fails under a bare CPCHost. With kPcFlagCommitOnOk the runner commits on the CPCHost's own SAM
// transaction (CPCHost::GetSamTran -> SamCommit) when &result starts with "OK", and rolls back
// otherwise, so a failed or partial run never leaves writes pending. The host is then destroyed
// (~CPCHost), so its cursor does not linger: a lingering host cursor triggers App Designer's
// "Illegal uncommitted SQL cursor detected" (message 22,3).

//
// Patch mode: with kPcFlagPatchMode the runner switches the definition managers into the mode
// Change Assistant uses (psmgr StartPatch: MgrGetCntrl(2)->vfn[18](1)) for the run, then puts the
// previous mode back. In that mode an application package save (pssys apmupd) replaces only the
// saved package's own PSPACKAGEDEFN row and classes; in the normal mode it first deletes every
// row under the PACKAGEROOT, so saving a subpackage (or a root) on its own loses the rest of the
// tree. Live-checked on 8.63 (2026-12-10); vtable slots 11/18/19 are the same in 8.60-8.63.

#include <windows.h>
#include <cstring>
#include <string>
#include <vector>

namespace ArSqlProxy {

namespace {

using HSAMTRAN = intptr_t;

// pspcm
using PFN_PcmParseEdit = int (*)(wchar_t* text, int level, wchar_t* buf1, wchar_t* buf2, int zero,
                                 void* prog, wchar_t* errBuf, int* errStart, int* errEnd, int zero2, void* reserved);
using PFN_CPCHostCtor = void* (*)(void* self, void* samTran, const wchar_t* name);
using PFN_CPCHostDtor = void (*)(void* self);
using PFN_CPCHostGetSamTran = HSAMTRAN (*)(void* self);
using PFN_PcmEvalEdit = int (*)(void* host, void* bufContext, const wchar_t* p3, void* prog, int progType,
                                long* result, void* resume, void** resumeOut);
// pscmnutils64
using PFN_FixedGlobalAlloc = void* (*)(unsigned int flags, unsigned long size, wchar_t* file, int line);
using PFN_FixedGlobalLock = void* (*)(void* handle, wchar_t* file, int line);
// pssam
using PFN_SamTran = int (*)(HSAMTRAN hTran);
// psmgr: IMgrCntrl* MgrGetCntrl(EMGRCONNECT, SAMPARMS*); vfn[18] int SetMode(int) returns the old mode, vfn[19] int GetMode()
using PFN_MgrGetCntrl = void* (*)(int connect, void* samParms);
using PFN_MgrSetMode = int (*)(void* self, int mode);
using PFN_MgrGetMode = int (*)(void* self);
constexpr int kMgrConnect = 2;      // what pssys passes when it asks for the mode (apmupd)
constexpr int kMgrModePatch = 1;    // set by StartPatch

constexpr size_t kSizeofPcmProg = 0x8C0;  // pssys CPcm::GetEmptyDefn; NOT 0x868 (that's the line number)
constexpr size_t kSizeofHost = 0x1000;    // CPCHost; generous, as in PcRun
constexpr int kProgTypeAppEngine = 0x1B;
constexpr size_t kErrChars = 8192;

struct PcApi {
    PFN_PcmParseEdit PcmParseEdit = nullptr;
    PFN_CPCHostCtor CPCHostCtor = nullptr;
    PFN_CPCHostDtor CPCHostDtor = nullptr;
    PFN_CPCHostGetSamTran CPCHostGetSamTran = nullptr;
    PFN_PcmEvalEdit PcmEvalEdit = nullptr;
    PFN_FixedGlobalAlloc FixedGlobalAlloc = nullptr;
    PFN_FixedGlobalLock FixedGlobalLock = nullptr;
    PFN_SamTran SamCommit = nullptr;
    PFN_SamTran SamRollback = nullptr;
    PFN_MgrGetCntrl MgrGetCntrl = nullptr;  // optional: only needed for kPcFlagPatchMode
    bool resolved = false;
    bool attempted = false;
    std::wstring missing;
};

PcApi g_pc;
wchar_t g_srcName[] = L"AppRefinerPeopleCode";

HMODULE ModuleFor(const wchar_t* name) {
    HMODULE m = GetModuleHandleW(name);
    if (!m) {
        // pspcm is normally loaded by App Designer at startup; load it (from App Designer's
        // own bin directory, via the normal search order) if it is not yet.
        m = LoadLibraryW(name);
    }
    return m;
}

template <typename T>
T Resolve(HMODULE mod, const char* name, std::wstring& missing) {
    T p = mod ? reinterpret_cast<T>(GetProcAddress(mod, name)) : nullptr;
    if (!p) {
        if (!missing.empty()) missing += L", ";
        missing += std::wstring(name, name + strlen(name));
    }
    return p;
}

bool ResolveApi() {
    if (g_pc.attempted) {
        return g_pc.resolved;
    }
    g_pc.attempted = true;

    HMODULE pspcm = ModuleFor(L"pspcm.dll");
    HMODULE utils = ModuleFor(L"pscmnutils64.dll");
    HMODULE sam = GetModuleHandleW(L"pssam.dll");
    std::wstring& miss = g_pc.missing;

    g_pc.PcmParseEdit = Resolve<PFN_PcmParseEdit>(pspcm, "PcmParseEdit", miss);
    g_pc.CPCHostCtor = Resolve<PFN_CPCHostCtor>(pspcm, "??0CPCHost@@QEAA@PEAVCPCSamTran@@PEB_W@Z", miss);
    g_pc.CPCHostDtor = Resolve<PFN_CPCHostDtor>(pspcm, "??1CPCHost@@UEAA@XZ", miss);
    g_pc.CPCHostGetSamTran = Resolve<PFN_CPCHostGetSamTran>(pspcm, "?GetSamTran@CPCHost@@UEAAPEAUHSAMTRAN__@@XZ", miss);
    g_pc.PcmEvalEdit = Resolve<PFN_PcmEvalEdit>(pspcm,
        "?PcmEvalEdit@@YAHPEAVIPCHost@@PEAVCPSBufContext@@PEB_WPEAUPCMPROG@@W4ERDMPROGTYPE@@PEAJPEAVCPcmResume@@PEAPEAV5@@Z", miss);
    g_pc.FixedGlobalAlloc = Resolve<PFN_FixedGlobalAlloc>(utils, "?FixedGlobalAlloc@@YAPEAXIKPEA_WH@Z", miss);
    g_pc.FixedGlobalLock = Resolve<PFN_FixedGlobalLock>(utils, "?FixedGlobalLock@@YAPEAXPEAXPEA_WH@Z", miss);
    g_pc.SamCommit = Resolve<PFN_SamTran>(sam, "SamCommit", miss);
    g_pc.SamRollback = Resolve<PFN_SamTran>(sam, "SamRollback", miss);

    {
        HMODULE mgr = GetModuleHandleW(L"psmgr.dll");
        g_pc.MgrGetCntrl = mgr ? reinterpret_cast<PFN_MgrGetCntrl>(
            GetProcAddress(mgr, "?MgrGetCntrl@@YAPEAUIMgrCntrl@@W4EMGRCONNECT@@PEAUSAMPARMS@@@Z")) : nullptr;
    }

    g_pc.resolved = miss.empty();
    if (!g_pc.resolved) {
        OutputDebugStringW((L"PeopleCodeRunner: missing exports: " + miss + L"\n").c_str());
    }
    return g_pc.resolved;
}

// --- SEH-guarded native calls (no C++ objects with destructors in these frames) ---

void* SehNewProg(DWORD* exc) {
    *exc = 0;
    __try {
        void* h = g_pc.FixedGlobalAlloc(0x42, static_cast<unsigned long>(kSizeofPcmProg), g_srcName, 1);
        if (!h) return nullptr;
        auto* p = static_cast<unsigned char*>(g_pc.FixedGlobalLock(h, g_srcName, 2));
        if (p) *reinterpret_cast<int*>(p + 0x80) = 1;
        return p;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *exc = GetExceptionCode();
        return nullptr;
    }
}

int SehParse(wchar_t* text, wchar_t* buf1, wchar_t* buf2, void* prog, wchar_t* errBuf,
             int* errStart, int* errEnd, DWORD* exc) {
    *exc = 0;
    __try {
        return g_pc.PcmParseEdit(text, 0, buf1, buf2, 0, prog, errBuf, errStart, errEnd, 0, nullptr);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *exc = GetExceptionCode();
        return 0;
    }
}

int SehRun(void* host, void* prog, long* evalResult, DWORD* exc) {
    *exc = 0;
    __try {
        g_pc.CPCHostCtor(host, nullptr, g_srcName);
        return g_pc.PcmEvalEdit(host, nullptr, nullptr, prog, kProgTypeAppEngine, evalResult, nullptr, nullptr);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *exc = GetExceptionCode();
        return -1;
    }
}

// End the program's transaction on the CPCHost's OWN SAM tran: that is the cursor the PeopleCode
// (SQLExec, %Metadata) ran under. Committing through a separate cursor commits the data (commit is
// per connection) but leaves the host's cursor open in a transaction, which App Designer later
// reports as "Illegal uncommitted SQL cursor detected" (message 22,3). Live-confirmed: the host
// holds its own tran after PcmEvalEdit and SamCommit on it returns 0.
// Returns SAM rc, or -1 on fault / no tran.
int SehEndHostTran(void* host, bool commit, DWORD* exc) {
    *exc = 0;
    __try {
        HSAMTRAN h = g_pc.CPCHostGetSamTran(host);
        if (h == 0) return -1;
        return commit ? g_pc.SamCommit(h) : g_pc.SamRollback(h);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *exc = GetExceptionCode();
        return -1;
    }
}

// Run ~CPCHost (releases its SAM tran). Do not call GetSamTran afterwards: it would create a new one.
// Sets the manager mode; returns the previous mode in *old. False (nothing changed) if the controller
// isn't there, faults, or doesn't read back the new mode.
bool SehSetMgrMode(int mode, int* old, DWORD* exc) {
    *exc = 0;
    __try {
        if (!g_pc.MgrGetCntrl) return false;
        void* cntrl = g_pc.MgrGetCntrl(kMgrConnect, nullptr);
        if (!cntrl) return false;
        void** vt = *reinterpret_cast<void***>(cntrl);
        *old = reinterpret_cast<PFN_MgrSetMode>(vt[18])(cntrl, mode);
        if (reinterpret_cast<PFN_MgrGetMode>(vt[19])(cntrl) != mode) {
            reinterpret_cast<PFN_MgrSetMode>(vt[18])(cntrl, *old);
            return false;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *exc = GetExceptionCode();
        return false;
    }
}

void SehDestroyHost(void* host, DWORD* exc) {
    *exc = 0;
    __try {
        g_pc.CPCHostDtor(host);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *exc = GetExceptionCode();
    }
}

std::wstring Hex(DWORD v) {
    wchar_t buf[16];
    swprintf_s(buf, L"0x%08X", v);
    return buf;
}

std::wstring MakeResultPath() {
    wchar_t dir[MAX_PATH + 1] = {};
    DWORD n = GetTempPathW(MAX_PATH, dir);
    if (n == 0 || n > MAX_PATH) return L"";
    static LONG s_seq = 0;
    wchar_t name[96];
    swprintf_s(name, L"AppRefiner_pc_%lu_%lu_%ld.txt", GetCurrentProcessId(), GetTickCount(),
               InterlockedIncrement(&s_seq));
    return std::wstring(dir) + name;
}

// PeopleCode string literal: double any embedded quote.
std::wstring PcLiteral(const std::wstring& s) {
    std::wstring out = L"\"";
    for (wchar_t c : s) {
        out += c;
        if (c == L'"') out += L'"';
    }
    out += L"\"";
    return out;
}

// Normalise to CRLF (the compiler is happiest with App Designer's own line endings).
std::wstring ToCrLf(const std::wstring& s) {
    std::wstring out;
    out.reserve(s.size() + s.size() / 16);
    for (size_t i = 0; i < s.size(); ++i) {
        wchar_t c = s[i];
        if (c == L'\r') continue;
        if (c == L'\n') out += L"\r\n";
        else out += c;
    }
    return out;
}

bool ReadResultFile(const std::wstring& path, std::wstring& text) {
    HANDLE f = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(f, &size) || size.QuadPart > 16 * 1024 * 1024) {
        CloseHandle(f);
        return false;
    }
    std::vector<char> bytes(static_cast<size_t>(size.QuadPart));
    DWORD read = 0;
    BOOL ok = bytes.empty() || ReadFile(f, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr);
    CloseHandle(f);
    if (!ok) return false;
    bytes.resize(read);

    size_t start = 0;
    if (bytes.size() >= 3 && (unsigned char)bytes[0] == 0xEF && (unsigned char)bytes[1] == 0xBB &&
        (unsigned char)bytes[2] == 0xBF) {
        start = 3;  // UTF-8 BOM
    }
    const int cb = static_cast<int>(bytes.size() - start);
    text.clear();
    if (cb > 0) {
        int cch = MultiByteToWideChar(CP_UTF8, 0, bytes.data() + start, cb, nullptr, 0);
        text.resize(cch);
        MultiByteToWideChar(CP_UTF8, 0, bytes.data() + start, cb, text.data(), cch);
    }
    return true;
}

bool StartsWithOk(const std::wstring& s) {
    return s.size() >= 2 && s[0] == L'O' && s[1] == L'K';
}

} // namespace

PeopleCodeResult ExecutePeopleCode(const PeopleCodeRequest& request) {
    PeopleCodeResult r;

    if (request.program.empty()) {
        r.status = Status::BadRequest;
        r.stage = PcStage::Compile;
        r.message = L"Empty program";
        return r;
    }

    if (!ResolveApi()) {
        r.status = Status::NotSignedOn;
        r.stage = PcStage::Resolve;
        r.message = L"PeopleCode runtime exports not available: " + g_pc.missing;
        return r;
    }

    const std::wstring resultPath = MakeResultPath();
    if (resultPath.empty()) {
        r.status = Status::SamError;
        r.stage = PcStage::Result;
        r.message = L"GetTempPath failed";
        return r;
    }
    DeleteFileW(resultPath.c_str());

    // Epilogue: hand &result back through a temp file. Runs only if the program reaches its end;
    // a runtime error before that leaves no file (reported as stage Result).
    std::wstring text = ToCrLf(request.program);
    if (!text.empty() && text.back() != L'\n') text += L"\r\n";
    text += L"Local File &AR_RESULT_FILE = GetFile(" + PcLiteral(resultPath) +
            L", \"W\", \"UTF8\", %FilePath_Absolute);\r\n"
            L"&AR_RESULT_FILE.WriteString(&result);\r\n"
            L"&AR_RESULT_FILE.Close();\r\n";

    // The compiler may write back into its string arguments: give it generous buffers.
    std::vector<wchar_t> textBuf((text.size() * 4 > 65536 ? text.size() * 4 : 65536) + 1, L'\0');
    wmemcpy(textBuf.data(), text.data(), text.size());
    std::vector<wchar_t> buf1(1024, L'\0'), buf2(1024, L'\0'), errBuf(kErrChars, L'\0');

    DWORD exc = 0;
    // NOTE: the PCMPROG and the compiled program it owns are not freed (no verified free path yet;
    // pssys PcmFree's signature is unconfirmed). ~0x8C0 bytes + code per run; acceptable for the
    // debug commands that use this today.
    void* prog = SehNewProg(&exc);
    if (!prog) {
        r.status = Status::SamError;
        r.stage = PcStage::Compile;
        r.message = exc ? L"PCMPROG allocation faulted " + Hex(exc) : L"PCMPROG allocation failed";
        return r;
    }

    int errStart = 0, errEnd = 0;
    int ok = SehParse(textBuf.data(), buf1.data(), buf2.data(), prog, errBuf.data(), &errStart, &errEnd, &exc);
    if (exc) {
        r.status = Status::SamError;
        r.stage = PcStage::Compile;
        r.message = L"PcmParseEdit faulted " + Hex(exc);
        return r;
    }
    if (ok == 0) {
        r.status = Status::BadRequest;
        r.stage = PcStage::Compile;
        r.message = std::wstring(errBuf.data()) + L" (offset " + std::to_wstring(errStart) + L")";
        return r;
    }

    // CPCHost is constructed in place in this block; ~CPCHost runs at the end, then the block is freed.
    void* host = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, kSizeofHost);
    if (!host) {
        r.status = Status::SamError;
        r.stage = PcStage::Run;
        r.message = L"CPCHost allocation failed";
        return r;
    }
    // Patch mode for the run only (see the header): set before, restored after commit/rollback.
    int oldMode = 0;
    bool modeSet = false;
    if (request.flags & kPcFlagPatchMode) {
        DWORD modeExc = 0;
        modeSet = SehSetMgrMode(kMgrModePatch, &oldMode, &modeExc);
        if (!modeSet) {
            HeapFree(GetProcessHeap(), 0, host);
            r.status = Status::SamError;
            r.stage = PcStage::Mode;
            r.message = L"Couldn't switch the definition managers to patch mode" +
                        (modeExc ? L" (fault " + Hex(modeExc) + L")" : std::wstring(g_pc.MgrGetCntrl ? L"" : L" (psmgr MgrGetCntrl not found)")) +
                        L"; nothing was run.";
            return r;
        }
    }

    long evalResult = 0;
    r.evalRc = SehRun(host, prog, &evalResult, &exc);
    if (exc) {
        r.status = Status::SamError;
        r.stage = PcStage::Run;
        r.message = L"PcmEvalEdit faulted " + Hex(exc);
    } else if (!ReadResultFile(resultPath, r.resultText)) {
        r.status = Status::SamError;
        r.stage = PcStage::Result;
        r.message = L"Program did not produce &result (runtime error before the end?) evalRc=" +
                    std::to_wstring(r.evalRc);
    } else {
        r.stage = PcStage::Done;
    }
    DeleteFileW(resultPath.c_str());

    if (request.flags & kPcFlagCommitOnOk) {
        const bool commit = r.stage == PcStage::Done && StartsWithOk(r.resultText);
        DWORD tranExc = 0;
        int trc = SehEndHostTran(host, commit, &tranExc);
        if (trc == 0) {
            r.committed = commit ? 1u : 2u;
        } else {
            r.status = Status::SamError;
            r.stage = PcStage::Commit;
            r.message = std::wstring(commit ? L"SamCommit" : L"SamRollback") + L" on the host transaction failed rc=" +
                        std::to_wstring(trc) + (tranExc ? L" fault " + Hex(tranExc) : L"");
        }
    }

    if (modeSet) {
        int ignored = 0;
        DWORD modeExc = 0;
        if (!SehSetMgrMode(oldMode, &ignored, &modeExc)) {
            OutputDebugStringW(L"PeopleCodeRunner: couldn't restore the manager mode\n");
        }
    }

    // Always tear the host down so its cursor does not outlive the run. Without kPcFlagCommitOnOk
    // the transaction is neither committed nor rolled back here.
    DWORD dtorExc = 0;
    SehDestroyHost(host, &dtorExc);
    if (dtorExc) {
        // Leave the block allocated: a faulting destructor may have left it half torn down.
        OutputDebugStringW((L"PeopleCodeRunner: ~CPCHost faulted " + Hex(dtorExc) + L"\n").c_str());
    } else {
        HeapFree(GetProcessHeap(), 0, host);
    }
    return r;
}

} // namespace ArSqlProxy

// ---- C ABI (ArPcExecApi.h): what AppRefinerHook.dll calls ----

namespace {

wchar_t* CopyOut(const std::wstring& s) {
    auto* p = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), 0, (s.size() + 1) * sizeof(wchar_t)));
    if (p) {
        wmemcpy(p, s.c_str(), s.size());
        p[s.size()] = L'\0';
    }
    return p;
}

} // namespace

extern "C" __declspec(dllexport) uint32_t ArPcExecAbiVersion() {
    return ARPCEXEC_ABI_VERSION;
}

extern "C" __declspec(dllexport) void ArPcExecute(const ArPcExecRequest* request, ArPcExecResult* result) {
    if (!request || !result || request->structSize < sizeof(ArPcExecRequest) || result->structSize < sizeof(ArPcExecResult)) {
        return;
    }
    ArSqlProxy::PeopleCodeRequest req;
    req.flags = request->flags;
    if (request->program && request->programChars) req.program.assign(request->program, request->programChars);

    const ArSqlProxy::PeopleCodeResult r = ArSqlProxy::ExecutePeopleCode(req);
    result->status = static_cast<uint32_t>(r.status);
    result->stage = static_cast<uint32_t>(r.stage);
    result->evalRc = r.evalRc;
    result->committed = r.committed;
    result->message = CopyOut(r.message);
    result->resultText = CopyOut(r.resultText);
}

extern "C" __declspec(dllexport) void ArPcFreeResult(ArPcExecResult* result) {
    if (!result) return;
    if (result->message) HeapFree(GetProcessHeap(), 0, result->message);
    if (result->resultText) HeapFree(GetProcessHeap(), 0, result->resultText);
    result->message = nullptr;
    result->resultText = nullptr;
}
