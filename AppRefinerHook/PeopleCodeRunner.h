#pragma once

#include "SqlProxyProtocol.h"
#include <cstdint>
#include <string>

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

} // namespace ArSqlProxy
