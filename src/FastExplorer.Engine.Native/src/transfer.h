// FastExplorer copy engine — data transfer strategies.
// MIT License. Copyright (c) FastExplorer contributors.

#pragma once

#include "common.h"

namespace fe::fs {

// I/O strategy chosen for a file. v1 always takes the CopyFile2 fast path; the
// other shapes are reserved for the tuning work in docs/COPY-ENGINE.md.
enum class Method { CopyFile2, BufferedStream, OverlappedDirect };

// Picks the transfer method for a file of the given size.
Method ChooseMethod(u64 size);

// Copies one file. Returns true on success; on failure `code` holds a Win32
// error (CopyFile2 HRESULTs are mapped with HRESULT_CODE). `progress` may be
// null; when given it is advanced by the bytes that landed.
bool CopyFile(const std::wstring& source, const std::wstring& target, u64 size, std::atomic<u64>* progress,
    DWORD& code);

// Copies a directory itself (no children): creates it and, optionally, gives it
// the source's timestamps. Always returns true; per-directory stamping is a
// best-effort nicety that never fails a job.
bool CopyDirectoryMetadata(const std::wstring& source, const std::wstring& target, bool times);

// Applies creation/modification times (and plain attributes) from source to
// target. Both flags off is free.
void FinalizeMetadata(const std::wstring& source, const std::wstring& target, bool times, bool attributes);

} // namespace fe::fs
