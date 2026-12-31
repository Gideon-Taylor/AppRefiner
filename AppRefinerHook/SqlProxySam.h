#pragma once

#include "SqlProxyProtocol.h"
#include <cstdint>
#include <string>
#include <vector>

namespace ArSqlProxy {

struct BindValue {
    ValueType type = ValueType::String;
    std::wstring strValue;
    int32_t intValue = 0;
};

// Optional override; empty = describe via SAM.
struct ColumnSpec {
    ValueType type = ValueType::String;
    uint32_t maxSize = 256;
    std::wstring name; // optional display name when overriding
};

struct CellValue {
    ValueType type = ValueType::Null;
    std::wstring strValue;
    int32_t intValue = 0;
    std::vector<uint8_t> bytes;
};

struct ColumnMeta {
    std::wstring name;
    ValueType type = ValueType::String;
    int samTypeId = 0; // raw SAM field type from describe
    int precision = 0;
};

struct ExecRequest {
    std::wstring sql;
    std::vector<BindValue> binds;
    std::vector<ColumnSpec> columns; // empty → SamDescribeCol path
    uint32_t maxRows = 100;
    uint32_t defaultStringCch = 512; // when describe gives weak precision
};

struct ExecResult {
    Status status = Status::Ok;
    int32_t samRc = 0;
    std::wstring errorMessage;
    std::vector<ColumnMeta> columns;
    uint32_t columnCount = 0;
    uint32_t rowCount = 0;
    std::vector<CellValue> cells; // row-major
    // What SAM returned at each step (see kSamNoRow). samRc above is the first fetch's (SamFetch, or SamExecFetch when
    // fetchFlags lacks kFetchAfterExec).
    int32_t execRc = 0;      // SamExec, when it ran before the first fetch
    int32_t lastFetchRc = 0; // the last SamFetch after the first row: the code that ended the rows
    uint32_t fetchFlags = 0;
};

// A fetch's codes, undocumented: 0 is a row and 3 is no (more) rows, as every one of 16,900 queries gave on PeopleTools
// 8.63.4 (5,926 of them matched nothing). Any other code is taken for a failure.
constexpr int kSamRow = 0;
constexpr int kSamNoRow = 3;

constexpr uint32_t kFetchAfterExec = 0x1;  // SamExec ran first (execRc)
constexpr uint32_t kFetchedFirst = 0x2;    // the first fetch ran (samRc)
constexpr uint32_t kFetchedMore = 0x4;     // a SamFetch after the first row ran (lastFetchRc)

// Must run on App Designer UI thread only.
ExecResult ExecuteSelect(const ExecRequest& request);

} // namespace ArSqlProxy
