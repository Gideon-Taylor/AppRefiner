#include "PeopleCodeRunner.h"
#include "ArPcExecApi.h"

#include <windows.h>
#include <string>

// Loads the optional ArPcExec.dll (beside this DLL) and forwards ExecPeopleCode to it.

namespace ArSqlProxy {

namespace {

struct PcExec {
    bool tried = false;
    HMODULE module = nullptr;
    ArPcExecuteFn execute = nullptr;
    ArPcFreeResultFn freeResult = nullptr;
};

PcExec g_exec;
SRWLOCK g_lock = SRWLOCK_INIT;

std::wstring BesideThisDll(const wchar_t* fileName) {
    HMODULE self = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(&BesideThisDll), &self)) {
        return L"";
    }
    wchar_t path[MAX_PATH];
    DWORD n = GetModuleFileNameW(self, path, MAX_PATH);
    if (n == 0 || n >= MAX_PATH) return L"";
    std::wstring dir(path, n);
    size_t slash = dir.find_last_of(L"\\/");
    if (slash == std::wstring::npos) return L"";
    return dir.substr(0, slash + 1) + fileName;
}

const PcExec& Load() {
    AcquireSRWLockExclusive(&g_lock);
    if (!g_exec.tried) {
        g_exec.tried = true;
        const std::wstring path = BesideThisDll(L"ArPcExec.dll");
        HMODULE m = path.empty() || GetFileAttributesW(path.c_str()) == INVALID_FILE_ATTRIBUTES
            ? nullptr
            : LoadLibraryExW(path.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
        if (m) {
            auto version = reinterpret_cast<ArPcExecAbiVersionFn>(GetProcAddress(m, "ArPcExecAbiVersion"));
            auto execute = reinterpret_cast<ArPcExecuteFn>(GetProcAddress(m, "ArPcExecute"));
            auto freeResult = reinterpret_cast<ArPcFreeResultFn>(GetProcAddress(m, "ArPcFreeResult"));
            if (version && execute && freeResult && version() == ARPCEXEC_ABI_VERSION) {
                g_exec.module = m;
                g_exec.execute = execute;
                g_exec.freeResult = freeResult;
                OutputDebugStringW(L"AppRefinerHook: ArPcExec.dll loaded; PeopleCode execution available\n");
            } else {
                OutputDebugStringW(L"AppRefinerHook: ArPcExec.dll has the wrong ABI version or exports; ignored\n");
                FreeLibrary(m);
            }
        }
    }
    ReleaseSRWLockExclusive(&g_lock);
    return g_exec;
}

} // namespace

bool PeopleCodeAvailable() {
    return Load().execute != nullptr;
}

PeopleCodeResult ExecutePeopleCode(const PeopleCodeRequest& request) {
    PeopleCodeResult r;
    const PcExec& exec = Load();
    if (!exec.execute) {
        r.status = Status::Rejected;
        r.stage = PcStage::Resolve;
        r.message = L"PeopleCode execution isn't installed (ArPcExec.dll isn't beside AppRefinerHook.dll).";
        return r;
    }

    ArPcExecRequest req{};
    req.structSize = sizeof(req);
    req.flags = request.flags;
    req.program = request.program.c_str();
    req.programChars = static_cast<uint32_t>(request.program.size());

    ArPcExecResult res{};
    res.structSize = sizeof(res);
    res.status = static_cast<uint32_t>(Status::SamError);
    res.stage = static_cast<uint32_t>(PcStage::None);
    exec.execute(&req, &res);

    r.status = static_cast<Status>(res.status);
    r.stage = static_cast<PcStage>(res.stage);
    r.evalRc = res.evalRc;
    r.committed = res.committed;
    if (res.message) r.message = res.message;
    if (res.resultText) r.resultText = res.resultText;
    exec.freeResult(&res);
    return r;
}

} // namespace ArSqlProxy
