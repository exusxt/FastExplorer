// FastExplorer copy engine — path and file primitives.
// MIT License. Copyright (c) FastExplorer contributors.

#pragma once

#include "common.h"

#include <string>
#include <vector>

namespace fe::fs {

// Adds the extended-length prefix for long paths (and for UNC paths).
std::wstring Extended(const std::wstring& path);
// Removes the extended-length prefix (display, child process command line).
std::wstring Display(const std::wstring& path);

std::wstring TrimTrailingSeparators(const std::wstring& path);
// Joins with a separator unless left already ends with one.
std::wstring Join(const std::wstring& left, const std::wstring& right);
std::wstring Parent(const std::wstring& path);
std::wstring FileName(const std::wstring& path);
std::wstring Upper(const std::wstring& text);
bool IsWildcard(const std::wstring& path);

// "C:", "\\server\share", or empty.
std::wstring VolumeRoot(const std::wstring& path);
bool IsSameVolume(const std::wstring& a, const std::wstring& b);

bool Exists(const std::wstring& path);
bool IsDirectory(const std::wstring& path);
bool IsReparsePoint(const std::wstring& path);
bool GetAttributes(const std::wstring& path, DWORD& attributes);

// Stats any path (times, size, attributes) into a find-data record.
bool Stat(const std::wstring& path, WIN32_FIND_DATAW& data);
// Same, but only for directories.
bool FindDirectory(const std::wstring& path, WIN32_FIND_DATAW& data);

// Recursive directory creation. Returns false and sets code on failure.
bool EnsureDirectory(const std::wstring& path, DWORD& code);
// Ensures the copy destination exists and is a directory.
bool EnsureTargetRoot(const std::wstring& path, DWORD& code);

// Opens a directory with backup semantics for enumeration.
HANDLE OpenDirectory(const std::wstring& path);

// Stateful directory enumeration. GetFileInformationByHandleEx returns a whole
// batch of entries per call and advances the directory past that batch, so the
// cursor has to live across calls instead of being re-derived from the handle.
struct DirectoryEnumeration
{
    HANDLE handle = INVALID_HANDLE_VALUE;
    std::vector<unsigned char> buffer;
    size_t cursor = 0;     // byte offset of the current entry inside `buffer`
    bool hasBatch = false; // `buffer` holds an unexhausted batch
    bool done = false;     // the directory has been fully consumed
};

// Opens `path` for enumeration. Returns false on failure (code in GetLastError).
bool OpenEnumeration(const std::wstring& path, DirectoryEnumeration& state);

// Reads the next entry into `data` and `name`. Returns false at the end of the
// directory (ERROR_NO_MORE_FILES) or on error (code in GetLastError).
bool EnumerateNext(DirectoryEnumeration& state, WIN32_FIND_DATAW& data, std::wstring& name);

// Closes the enumeration's handle. Safe on a never-opened state.
void CloseEnumeration(DirectoryEnumeration& state);

// Reads a whole directory in one go. Returns false when the directory itself
// cannot be opened.
bool ListDirectory(const std::wstring& path, const std::wstring& pattern, std::vector<WIN32_FIND_DATAW>& entries);

bool DeleteEntry(const std::wstring& path, bool directory, DWORD& code);

} // namespace fe::fs
