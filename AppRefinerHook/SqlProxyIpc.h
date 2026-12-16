#pragma once

#include "SqlProxyProtocol.h"
#include <windows.h>

namespace ArSqlProxy {

// Called on UI thread from GetMsgHook / MainWindowSubclassProc.
// attach points at AttachInfo in this process (written by AppRefiner).
// Starts the pipe IO thread (pipe only — SAM still runs on the UI thread via HandlePump).
// Returns TRUE on success.
BOOL HandleAttach(const AttachInfo* attach, uint32_t cb);

// Attaches to pipe handles this process already owns (ArPcHost: its stdin and stdout), with
// pumpThreadId as the thread that runs SAM: it gets WM_AR_SQLPROXY_PUMP and must call HandlePump.
// Takes ownership of both handles. onDisconnected (optional) runs on the IO thread when the
// pipe closes. Returns TRUE on success.
BOOL AttachHandles(HANDLE requestRead, HANDLE responseWrite, DWORD pumpThreadId,
                   void (*onDisconnected)() = nullptr);

// Called on UI thread from GetMsgHook(WM_AR_SQLPROXY_PUMP): drain private work queue
// and run SAM. Message params ignored (never carry SQL).
void HandlePump();

// Stop pipe thread, fail pending work, close handles. Safe to call multiple times.
void Shutdown();

// Also send the pipe code's diagnostics (normally OutputDebugString only) to sink, e.g. ArPcHost's stderr.
void SetLogSink(void (*sink)(const char* text));

// True if a proxy session is currently attached.
bool IsAttached();

} // namespace ArSqlProxy
