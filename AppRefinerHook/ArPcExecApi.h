#pragma once

#include <stdint.h>

// C ABI between AppRefinerHook.dll and the optional ArPcExec.dll, which runs PeopleCode programs in
// App Designer (MsgType::ExecPeopleCode). The hook loads ArPcExec.dll from its own folder when it is
// there; without it the hook still serves SQL and reports no PeopleCode capability in Hello.
//
// ArPcExecAbiVersion() must return ARPCEXEC_ABI_VERSION, or the hook ignores the DLL.
// ArPcExecute fills *result (strings allocated by ArPcExec.dll); ArPcFreeResult frees them.
// Both run on App Designer's UI thread (HandlePump).

#define ARPCEXEC_ABI_VERSION 1u

struct ArPcExecRequest {
    uint32_t structSize;      // sizeof(ArPcExecRequest)
    uint32_t flags;           // kPcFlag* (PeopleCodeRunner.h)
    const wchar_t* program;
    uint32_t programChars;
};

struct ArPcExecResult {
    uint32_t structSize;      // sizeof(ArPcExecResult), set by the caller
    uint32_t status;          // ArSqlProxy::Status
    uint32_t stage;           // ArSqlProxy::PcStage
    int32_t evalRc;
    uint32_t committed;       // 1 = committed, 2 = rolled back, 0 = neither
    wchar_t* message;         // may be null
    wchar_t* resultText;      // may be null
};

typedef uint32_t (*ArPcExecAbiVersionFn)();
typedef void (*ArPcExecuteFn)(const ArPcExecRequest* request, ArPcExecResult* result);
typedef void (*ArPcFreeResultFn)(ArPcExecResult* result);
