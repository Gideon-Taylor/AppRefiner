#pragma once

#include "SqlProxyProtocol.h"
#include <cstdint>
#include <string>

// Compile and run a PeopleCode program inside App Designer, on its UI thread, using its signed-on
// session (MsgType::ExecPeopleCode, executed by HandlePump like ExecSql). The runner itself is in the
// optional ArPcExec.dll beside this DLL (C ABI in ArPcExecApi.h); PeopleCodeExec.cpp loads it. Without
// it, ExecutePeopleCode answers Status::Rejected and Hello reports no kCapPeopleCode.

namespace ArSqlProxy {

constexpr uint32_t kPcFlagCommitOnOk = 0x1;
constexpr uint32_t kPcFlagPatchMode = 0x2;

enum class PcStage : uint32_t {
    None = 0,
    Resolve = 1,  // exports not found
    Compile = 2,  // PcmParseEdit reported an error
    Run = 3,      // PcmEvalEdit faulted or returned non-zero
    Result = 4,   // &result file missing / unreadable
    Commit = 5,   // SamCommit / SamRollback failed
    Mode = 7,     // patch mode requested but couldn't be set
    Done = 6,
};

struct PeopleCodeRequest {
    uint32_t flags = 0;
    std::wstring program;
};

struct PeopleCodeResult {
    Status status = Status::Ok;
    PcStage stage = PcStage::None;
    int32_t evalRc = 0;
    uint32_t committed = 0;    // 1 = committed, 2 = rolled back, 0 = neither
    std::wstring message;      // compile error / failure description
    std::wstring resultText;   // value of &result
};

// Must run on App Designer's UI thread (HandlePump).
PeopleCodeResult ExecutePeopleCode(const PeopleCodeRequest& request);

// True when ArPcExec.dll is present and loaded (loads it on first call).
bool PeopleCodeAvailable();

} // namespace ArSqlProxy
