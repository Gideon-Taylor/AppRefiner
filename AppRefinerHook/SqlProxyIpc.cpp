#include "SqlProxyIpc.h"
#include "SqlProxySam.h"
#include "PeopleCodeRunner.h"
#include "Common.h"

#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <string>
#include <vector>

namespace ArSqlProxy {

namespace {

struct WorkItem {
    uint32_t requestId = 0;
    MsgType msgType = MsgType::Ping;
    ExecRequest execRequest;
    ExecResult execResult;
    PeopleCodeRequest pcRequest;
    PeopleCodeResult pcResult;
    Status status = Status::Ok;
    std::wstring errorMessage;
    HANDLE doneEvent = nullptr;
};

CRITICAL_SECTION g_cs;
bool g_csInit = false;
HANDLE g_requestRead = nullptr;
HANDLE g_responseWrite = nullptr;
HANDLE g_ioThread = nullptr;
DWORD g_uiThreadId = 0;
volatile LONG g_running = 0;
volatile LONG g_inPump = 0;
std::deque<std::shared_ptr<WorkItem>> g_queue;
void (*g_onDisconnected)() = nullptr;
void (*g_logSink)(const char*) = nullptr;

void Trace(const char* text) {
    OutputDebugStringA(text);
    if (auto sink = g_logSink) sink(text);
}

void EnsureCs() {
    if (!g_csInit) {
        InitializeCriticalSection(&g_cs);
        g_csInit = true;
    }
}

// Wake the UI thread to drain the SAM work queue via GetMsgHook.
// PostThreadMessage only — never SendMessage. Synchronous SendMessage(PUMP) nested into the
// main window caused UI cursor jitter (pointer/spinner flicker). Trade-off: posted thread
// messages are not dispatched while the UI thread is blocked inside SendMessage, so paths
// that may run catalog SQL must PostMessage (not SendMessage) into AppRefiner — see
// HookManager SCN_DWELLSTART / package suggest / etc.
void SchedulePump() {
    DWORD tid = 0;
    EnterCriticalSection(&g_cs);
    tid = g_uiThreadId;
    LeaveCriticalSection(&g_cs);

    if (tid != 0) {
        if (!PostThreadMessageW(tid, WM_AR_SQLPROXY_PUMP, 0, 0)) {
            Trace("SqlProxyIpc: PostThreadMessage(PUMP) failed\n");
        }
    }
}

bool WriteAll(HANDLE h, const void* data, DWORD size) {
    const uint8_t* p = static_cast<const uint8_t*>(data);
    DWORD remaining = size;
    while (remaining > 0) {
        DWORD written = 0;
        if (!WriteFile(h, p, remaining, &written, nullptr) || written == 0) {
            return false;
        }
        p += written;
        remaining -= written;
    }
    return true;
}

bool ReadAll(HANDLE h, void* data, DWORD size) {
    uint8_t* p = static_cast<uint8_t*>(data);
    DWORD remaining = size;
    while (remaining > 0) {
        DWORD read = 0;
        if (!ReadFile(h, p, remaining, &read, nullptr) || read == 0) {
            return false;
        }
        p += read;
        remaining -= read;
    }
    return true;
}

bool WriteFrame(HANDLE h, MsgType type, uint32_t requestId, const std::vector<uint8_t>& payload) {
    if (payload.size() > kMaxFrameBytes - sizeof(FrameHeader)) {
        return false;
    }
    FrameHeader hdr{};
    hdr.magic = kMagic;
    hdr.version = kVersion;
    hdr.msgType = static_cast<uint32_t>(type);
    hdr.requestId = requestId;
    hdr.flags = 0;
    hdr.payloadLen = static_cast<uint32_t>(payload.size());
    if (!WriteAll(h, &hdr, sizeof(hdr))) {
        return false;
    }
    if (!payload.empty() && !WriteAll(h, payload.data(), static_cast<DWORD>(payload.size()))) {
        return false;
    }
    return true;
}

bool ReadFrame(HANDLE h, FrameHeader& hdr, std::vector<uint8_t>& payload) {
    if (!ReadAll(h, &hdr, sizeof(hdr))) {
        return false;
    }
    if (hdr.magic != kMagic || hdr.version != kVersion) {
        char why[128];
        sprintf_s(why, "SqlProxyIpc: bad frame magic/version (0x%08X v%u)\n", hdr.magic, hdr.version);
        Trace(why);
        return false;
    }
    if (hdr.payloadLen > kMaxFrameBytes - sizeof(FrameHeader)) {
        Trace("SqlProxyIpc: frame too large\n");
        return false;
    }
    payload.resize(hdr.payloadLen);
    if (hdr.payloadLen > 0 && !ReadAll(h, payload.data(), hdr.payloadLen)) {
        return false;
    }
    return true;
}

class PayloadReader {
public:
    explicit PayloadReader(const std::vector<uint8_t>& data) : m_data(data) {}

    bool ReadU32(uint32_t& v) {
        if (m_pos + 4 > m_data.size()) return false;
        std::memcpy(&v, m_data.data() + m_pos, 4);
        m_pos += 4;
        return true;
    }

    bool ReadI32(int32_t& v) {
        uint32_t u = 0;
        if (!ReadU32(u)) return false;
        v = static_cast<int32_t>(u);
        return true;
    }

    bool ReadWString(std::wstring& s, uint32_t maxChars = kMaxSqlChars) {
        uint32_t cch = 0;
        if (!ReadU32(cch)) return false;
        if (cch > maxChars) return false;
        const size_t bytes = static_cast<size_t>(cch) * sizeof(wchar_t);
        if (m_pos + bytes > m_data.size()) return false;
        s.assign(reinterpret_cast<const wchar_t*>(m_data.data() + m_pos), cch);
        m_pos += bytes;
        return true;
    }

private:
    const std::vector<uint8_t>& m_data;
    size_t m_pos = 0;
};

class PayloadWriter {
public:
    void WriteU32(uint32_t v) {
        const size_t o = m_data.size();
        m_data.resize(o + 4);
        std::memcpy(m_data.data() + o, &v, 4);
    }

    void WriteI32(int32_t v) {
        WriteU32(static_cast<uint32_t>(v));
    }

    void WriteWString(const std::wstring& s) {
        WriteU32(static_cast<uint32_t>(s.size()));
        const size_t o = m_data.size();
        const size_t bytes = s.size() * sizeof(wchar_t);
        m_data.resize(o + bytes);
        if (bytes) {
            std::memcpy(m_data.data() + o, s.data(), bytes);
        }
    }

    void WriteBytes(const std::vector<uint8_t>& b) {
        WriteU32(static_cast<uint32_t>(b.size()));
        if (!b.empty()) {
            const size_t o = m_data.size();
            m_data.resize(o + b.size());
            std::memcpy(m_data.data() + o, b.data(), b.size());
        }
    }

    const std::vector<uint8_t>& Data() const { return m_data; }

private:
    std::vector<uint8_t> m_data;
};

bool ParseExecSql(const std::vector<uint8_t>& payload, ExecRequest& req, std::wstring& err) {
    PayloadReader r(payload);
    uint32_t flags = 0;
    if (!r.ReadU32(flags)) {
        err = L"ExecSql: missing flags";
        return false;
    }
    if (!r.ReadWString(req.sql)) {
        err = L"ExecSql: bad sql";
        return false;
    }

    uint32_t bindCount = 0;
    if (!r.ReadU32(bindCount) || bindCount > kMaxBinds) {
        err = L"ExecSql: bad bindCount";
        return false;
    }
    req.binds.clear();
    req.binds.reserve(bindCount);
    for (uint32_t i = 0; i < bindCount; ++i) {
        uint32_t bt = 0;
        if (!r.ReadU32(bt)) {
            err = L"ExecSql: bad bind type";
            return false;
        }
        BindValue b;
        b.type = static_cast<ValueType>(bt);
        if (b.type == ValueType::Int32) {
            if (!r.ReadI32(b.intValue)) {
                err = L"ExecSql: bad bind int";
                return false;
            }
        } else {
            // String (and Null as empty string)
            if (!r.ReadWString(b.strValue)) {
                err = L"ExecSql: bad bind string";
                return false;
            }
            if (b.type != ValueType::String && b.type != ValueType::Null) {
                b.type = ValueType::String;
            }
        }
        req.binds.push_back(std::move(b));
    }

    // colCount == 0 → hook uses SamNumResultCols / SamDescribeCol (preferred ad-hoc path)
    uint32_t colCount = 0;
    if (!r.ReadU32(colCount) || colCount > kMaxColumns) {
        err = L"ExecSql: bad colCount";
        return false;
    }
    req.columns.clear();
    if (colCount > 0) {
        req.columns.reserve(colCount);
        for (uint32_t i = 0; i < colCount; ++i) {
            uint32_t ct = 0, maxSize = 0;
            if (!r.ReadU32(ct) || !r.ReadU32(maxSize)) {
                err = L"ExecSql: bad column spec";
                return false;
            }
            ColumnSpec spec;
            spec.type = static_cast<ValueType>(ct);
            spec.maxSize = maxSize;
            req.columns.push_back(spec);
        }
    }

    if (!r.ReadU32(req.maxRows)) {
        err = L"ExecSql: missing maxRows";
        return false;
    }
    // Optional trailing defaultStringCch (older clients may omit — treat as 512)
    uint32_t defCch = 512;
    if (r.ReadU32(defCch)) {
        req.defaultStringCch = defCch;
    } else {
        req.defaultStringCch = 512;
    }
    return true;
}

bool ParseExecPeopleCode(const std::vector<uint8_t>& payload, PeopleCodeRequest& req, std::wstring& err) {
    PayloadReader r(payload);
    if (!r.ReadU32(req.flags)) {
        err = L"ExecPeopleCode: missing flags";
        return false;
    }
    if (!r.ReadWString(req.program, kMaxProgramChars)) {
        err = L"ExecPeopleCode: bad program text";
        return false;
    }
    return true;
}

std::vector<uint8_t> BuildPeopleCodeResult(const PeopleCodeResult& r) {
    PayloadWriter w;
    w.WriteU32(static_cast<uint32_t>(r.status));
    w.WriteU32(static_cast<uint32_t>(r.stage));
    w.WriteI32(r.evalRc);
    w.WriteU32(r.committed);
    w.WriteWString(r.message);
    w.WriteWString(r.resultText);
    return w.Data();
}

std::vector<uint8_t> BuildPong(Status status) {
    PayloadWriter w;
    w.WriteU32(static_cast<uint32_t>(status));
    w.WriteWString(L"");
    w.WriteU32(PeopleCodeAvailable() ? kCapPeopleCode : 0u);
    return w.Data();
}

std::vector<uint8_t> BuildExecResult(const ExecResult& r) {
    PayloadWriter w;
    w.WriteU32(static_cast<uint32_t>(r.status));
    w.WriteI32(r.samRc);
    w.WriteWString(r.errorMessage);
    w.WriteU32(r.columnCount);
    // Column metadata (from SamDescribeCol or override) before row data
    for (uint32_t i = 0; i < r.columnCount; ++i) {
        if (i < r.columns.size()) {
            w.WriteWString(r.columns[i].name);
            w.WriteU32(static_cast<uint32_t>(r.columns[i].type));
            w.WriteI32(r.columns[i].samTypeId);
        } else {
            w.WriteWString(L"");
            w.WriteU32(static_cast<uint32_t>(ValueType::String));
            w.WriteI32(0);
        }
    }
    w.WriteU32(r.rowCount);
    const size_t expected = static_cast<size_t>(r.columnCount) * static_cast<size_t>(r.rowCount);
    for (size_t i = 0; i < expected; ++i) {
        if (i >= r.cells.size()) {
            w.WriteU32(static_cast<uint32_t>(ValueType::Null));
            continue;
        }
        const CellValue& c = r.cells[i];
        w.WriteU32(static_cast<uint32_t>(c.type));
        switch (c.type) {
        case ValueType::String:
        case ValueType::LongText:
            // LongText also carries strValue when decodable
            w.WriteWString(c.strValue);
            if (c.type == ValueType::LongText) {
                w.WriteBytes(c.bytes);
            }
            break;
        case ValueType::Int32:
            w.WriteI32(c.intValue);
            break;
        case ValueType::LongRaw:
            w.WriteBytes(c.bytes);
            break;
        default:
            break; // Null: type only
        }
    }
    // SAM's return codes (older hooks stop before these, older clients don't read them)
    w.WriteU32(r.fetchFlags);
    w.WriteI32(r.execRc);
    w.WriteI32(r.lastFetchRc);
    return w.Data();
}

std::vector<uint8_t> BuildError(Status status, const std::wstring& message) {
    PayloadWriter w;
    w.WriteU32(static_cast<uint32_t>(status));
    w.WriteWString(message);
    return w.Data();
}

void FailAllPending(Status status, const std::wstring& message) {
    EnsureCs();
    EnterCriticalSection(&g_cs);
    while (!g_queue.empty()) {
        auto item = g_queue.front();
        g_queue.pop_front();
        item->status = status;
        item->errorMessage = message;
        item->execResult.status = status;
        item->execResult.errorMessage = message;
        item->pcResult.status = status;
        item->pcResult.message = message;
        if (item->doneEvent) {
            SetEvent(item->doneEvent);
        }
    }
    LeaveCriticalSection(&g_cs);
}

void CloseHandles_NoLock() {
    if (g_requestRead) {
        CloseHandle(g_requestRead);
        g_requestRead = nullptr;
    }
    if (g_responseWrite) {
        CloseHandle(g_responseWrite);
        g_responseWrite = nullptr;
    }
}

DWORD WINAPI IoThreadProc(LPVOID) {
    Trace("SqlProxyIpc: IO thread started\n");

    while (InterlockedCompareExchange(&g_running, 1, 1) == 1) {
        FrameHeader hdr{};
        std::vector<uint8_t> payload;
        HANDLE reqHandle = nullptr;
        HANDLE respHandle = nullptr;

        EnterCriticalSection(&g_cs);
        reqHandle = g_requestRead;
        respHandle = g_responseWrite;
        LeaveCriticalSection(&g_cs);

        if (!reqHandle || !respHandle) {
            break;
        }

        if (!ReadFrame(reqHandle, hdr, payload)) {
            char why[96];
            sprintf_s(why, "SqlProxyIpc: ReadFrame failed (Win32 %lu)\n", GetLastError());
            Trace(why);
            break;
        }

        const MsgType type = static_cast<MsgType>(hdr.msgType);

        if (type == MsgType::Ping || type == MsgType::Hello) {
            if (!WriteFrame(respHandle, type == MsgType::Hello ? MsgType::Hello : MsgType::Pong,
                            hdr.requestId, BuildPong(Status::Ok))) {
                char why[96];
                sprintf_s(why, "SqlProxyIpc: WriteFrame (pong) failed (Win32 %lu)\n", GetLastError());
                Trace(why);
                break;
            }
            continue;
        }

        if (type != MsgType::ExecSql && type != MsgType::ExecPeopleCode) {
            WriteFrame(respHandle, MsgType::Error, hdr.requestId,
                       BuildError(Status::BadRequest, L"Unknown message type"));
            continue;
        }

        auto item = std::make_shared<WorkItem>();
        item->requestId = hdr.requestId;
        item->msgType = type;
        item->doneEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!item->doneEvent) {
            WriteFrame(respHandle, MsgType::Error, hdr.requestId,
                       BuildError(Status::SamError, L"CreateEvent failed"));
            continue;
        }

        std::wstring parseErr;
        const bool parsed = type == MsgType::ExecPeopleCode
            ? ParseExecPeopleCode(payload, item->pcRequest, parseErr)
            : ParseExecSql(payload, item->execRequest, parseErr);
        if (!parsed) {
            WriteFrame(respHandle, MsgType::Error, hdr.requestId,
                       BuildError(Status::BadRequest, parseErr));
            CloseHandle(item->doneEvent);
            continue;
        }

        EnterCriticalSection(&g_cs);
        g_queue.push_back(item);
        LeaveCriticalSection(&g_cs);

        SchedulePump();

        WaitForSingleObject(item->doneEvent, INFINITE);

        std::vector<uint8_t> resultPayload;
        MsgType resultType;
        if (type == MsgType::ExecPeopleCode) {
            resultPayload = BuildPeopleCodeResult(item->pcResult);
            resultType = MsgType::ExecPeopleCodeResult;
        } else {
            if (item->status != Status::Ok && item->execResult.status == Status::Ok) {
                item->execResult.status = item->status;
                item->execResult.errorMessage = item->errorMessage;
            }
            resultPayload = BuildExecResult(item->execResult);
            resultType = MsgType::ExecSqlResult;
        }

        CloseHandle(item->doneEvent);
        item->doneEvent = nullptr;

        if (!WriteFrame(respHandle, resultType, hdr.requestId, resultPayload)) {
            Trace("SqlProxyIpc: WriteFrame (result) failed\n");
            break;
        }
    }

    InterlockedExchange(&g_running, 0);
    FailAllPending(Status::Disconnected, L"SQL proxy IO thread exiting");

    EnterCriticalSection(&g_cs);
    CloseHandles_NoLock();
    LeaveCriticalSection(&g_cs);

    Trace("SqlProxyIpc: IO thread exiting\n");
    if (auto notify = g_onDisconnected) {
        notify();
    }
    return 0;
}

} // namespace

BOOL HandleAttach(const AttachInfo* attach, uint32_t cb) {
    if (!attach || cb < sizeof(AttachInfo)) {
        Trace("SqlProxyIpc: Attach bad pointer/size\n");
        return FALSE;
    }

    AttachInfo info{};
    std::memcpy(&info, attach, sizeof(info));

    if (info.magic != kMagic || info.version != kVersion ||
        info.structSize < sizeof(AttachInfo) ||
        info.requestReadHandle == 0 || info.responseWriteHandle == 0) {
        Trace("SqlProxyIpc: Attach validation failed\n");
        return FALSE;
    }

    // HandleAttach runs on the UI thread (GetMsgHook / main-window subclass), which runs SAM.
    return AttachHandles(reinterpret_cast<HANDLE>(static_cast<uintptr_t>(info.requestReadHandle)),
                         reinterpret_cast<HANDLE>(static_cast<uintptr_t>(info.responseWriteHandle)),
                         GetCurrentThreadId());
}

BOOL AttachHandles(HANDLE requestRead, HANDLE responseWrite, DWORD pumpThreadId,
                   void (*onDisconnected)()) {
    EnsureCs();
    if (!requestRead || !responseWrite || pumpThreadId == 0) {
        return FALSE;
    }

    EnterCriticalSection(&g_cs);
    if (InterlockedCompareExchange(&g_running, 0, 0) == 1) {
        LeaveCriticalSection(&g_cs);
        Shutdown();
        EnterCriticalSection(&g_cs);
    }

    g_requestRead = requestRead;
    g_responseWrite = responseWrite;
    g_uiThreadId = pumpThreadId;
    g_onDisconnected = onDisconnected;

    InterlockedExchange(&g_running, 1);
    g_ioThread = CreateThread(nullptr, 0, IoThreadProc, nullptr, 0, nullptr);
    if (!g_ioThread) {
        CloseHandles_NoLock();
        InterlockedExchange(&g_running, 0);
        LeaveCriticalSection(&g_cs);
        return FALSE;
    }

    LeaveCriticalSection(&g_cs);
    Trace("SqlProxyIpc: attached successfully\n");
    return TRUE;
}

void HandlePump() {
    if (InterlockedCompareExchange(&g_inPump, 1, 0) != 0) {
        return;
    }

    EnsureCs();

    for (;;) {
        std::shared_ptr<WorkItem> item;
        EnterCriticalSection(&g_cs);
        if (!g_queue.empty()) {
            item = g_queue.front();
            g_queue.pop_front();
        }
        LeaveCriticalSection(&g_cs);

        if (!item) {
            break;
        }

        if (item->msgType == MsgType::ExecSql) {
            item->execResult = ExecuteSelect(item->execRequest);
            item->status = item->execResult.status;
        } else if (item->msgType == MsgType::ExecPeopleCode) {
            item->pcResult = ExecutePeopleCode(item->pcRequest);
            item->status = item->pcResult.status;
        } else {
            item->status = Status::Ok;
        }

        if (item->doneEvent) {
            SetEvent(item->doneEvent);
        }
    }

    InterlockedExchange(&g_inPump, 0);

    EnterCriticalSection(&g_cs);
    const bool more = !g_queue.empty();
    LeaveCriticalSection(&g_cs);
    if (more) {
        // Queue grew while we drained; schedule another UI-thread pump.
        SchedulePump();
    }
}

void Shutdown() {
    EnsureCs();
    InterlockedExchange(&g_running, 0);

    EnterCriticalSection(&g_cs);
    if (g_requestRead) {
        CancelIoEx(g_requestRead, nullptr);
        CloseHandle(g_requestRead);
        g_requestRead = nullptr;
    }
    if (g_responseWrite) {
        CancelIoEx(g_responseWrite, nullptr);
        CloseHandle(g_responseWrite);
        g_responseWrite = nullptr;
    }
    HANDLE thread = g_ioThread;
    g_ioThread = nullptr;
    g_uiThreadId = 0;
    LeaveCriticalSection(&g_cs);

    FailAllPending(Status::Disconnected, L"SQL proxy shut down");

    if (thread) {
        WaitForSingleObject(thread, 5000);
        CloseHandle(thread);
    }

    Trace("SqlProxyIpc: shutdown complete\n");
}

void SetLogSink(void (*sink)(const char* text)) {
    g_logSink = sink;
}

bool IsAttached() {
    return InterlockedCompareExchange(&g_running, 0, 0) == 1;
}

} // namespace ArSqlProxy
