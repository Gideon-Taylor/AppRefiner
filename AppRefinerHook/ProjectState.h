#pragma once

#include "Common.h"

// Live project state for AppRefiner (WM_AR_GET_PROJECT_STATE).
//
// The snapshot is serialized into a hook-owned region in App Designer's address space.
// The region is kept and reused across requests and grows when a snapshot doesn't fit.
// AppRefiner reads it with ReadProcessMemory right after the SendMessage returns; the
// next request (or detach) may overwrite, move, or free it.
//
// Wire format v2 (little-endian, strings are UTF-16 without terminators):
//
//   Header (80 bytes)
//     +0  uint32 magic          'ARPS' (0x53505241)
//     +4  uint32 version        2
//     +8  uint32 totalSize      bytes used in the region, header included
//     +12 int32  status         ArProjectState::Status
//     +16 uint32 itemCount
//     +20 uint32 nameChars      project name length (0 = new, never-saved project)
//     +24 uint32 errorChars     diagnostic length (0 when status == Ok)
//     +28 uint32 reserved       0
//     +32 int32  treeOffset     derived layout (0 = not derived yet)
//     +36 int32  statusOffset
//     +40 int32  objectTypeCount
//     +44 uint32 reserved       0
//     +48 Fingerprint psprj.dll
//     +64 Fingerprint pside.exe
//   Fingerprint (16 bytes): uint16 version[4], uint32 timeDateStamp, uint32 sizeOfImage
//                           (all zero when the module isn't loaded)
//   wchar_t name[nameChars]
//   wchar_t error[errorChars]
//   Item[itemCount]           tree order (sorted by object type)
//     int32  objectType       EPJMOBJTYP (= PSPROJECTITEM.OBJECTTYPE)
//     int32  status           raw PrjItem status; meaning not confirmed yet, not filtered
//     uint32 typeNameChars
//     wchar_t typeName[typeNameChars]   App Designer's localized display name (may be empty)
//     uint32 keyCount
//     Key[keyCount]
//       int32  classId        PSCLASSID
//       uint32 valueChars
//       wchar_t value[valueChars]

namespace ArProjectState {

constexpr uint32_t kMagic      = 0x53505241; // 'ARPS'
constexpr uint32_t kVersion    = 2;
constexpr uint32_t kHeaderSize = 80;

enum Status : int32_t {
    Ok             = 0,
    NotInitialized = 1, // PeopleTools modules not loaded yet / no app yet
    NoProject      = 2, // no project document
    Unsupported    = 3, // a layout/shape check failed on this build
    Fault          = 4, // access violation while reading
};

// Handles WM_AR_GET_PROJECT_STATE on App Designer's UI thread. wParam is reserved
// (pass 0). Returns the region address, or 0 if the region couldn't be allocated.
LRESULT HandleRequest(WPARAM wParam);

// Frees the region. Called from TearDownAndUnload.
void Shutdown();

} // namespace ArProjectState
