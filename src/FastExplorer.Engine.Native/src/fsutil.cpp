// FastExplorer copy engine - path and file primitives.
// MIT License. Copyright (c) FastExplorer contributors.

#include "fsutil.h"

#include <cwchar>
#include <shlwapi.h>

namespace fe::fs {

namespace {

bool IsSeparator(wchar_t c) { return c == L'\\' || c == L'/'; }

std::wstring StripExtended(const std::wstring& path)
{
    if (path.rfind(L"\\\\?\\UNC\\", 0) == 0)
    {
        return L"\\\\" + path.substr(8);
    }
    if (path.rfind(L"\\\\?\\", 0) == 0)
    {
        return path.substr(4);
    }
    if (path.rfind(L"\\??\\", 0) == 0)
    {
        return path.substr(4);
    }
    return path;
}

std::wstring UncShareRoot(const std::wstring& path)
{
    if (path.size() < 3 || path[0] != L'\\' || path[1] != L'\\')
    {
        return {};
    }
    const size_t server_end = path.find_first_of(L"\\/", 2);
    if (server_end == std::wstring::npos)
    {
        return path;
    }
    const size_t share_end = path.find_first_of(L"\\/", server_end + 1);
    if (share_end == std::wstring::npos)
    {
        return path;
    }
    return path.substr(0, share_end);
}

// Windows-aware test for "." / ".." (dot-only names mean next / parent).
bool DotsOnly(const wchar_t* name)
{
    if (name == nullptr || name[0] != L'.')
    {
        return false;
    }
    size_t dots = 0;
    while (name[dots] == L'.')
    {
        ++dots;
    }
    const wchar_t trailing = name[dots];
    return dots <= 2 && (trailing == L'\0' || trailing == L' ' || trailing == L'.');
}

void AssignName(std::wstring& name, const wchar_t* text, ULONG bytes)
{
    name.assign(text, bytes / sizeof(wchar_t));
}

bool Matches(const std::wstring& name, const std::wstring& pattern)
{
    if (pattern.empty() || pattern == L"*" || pattern == L"*.*")
    {
        return true;
    }
    return ::PathMatchSpecW(name.c_str(), pattern.c_str()) != FALSE;
}

void CopyTimes(WIN32_FIND_DATAW& data, const FILE_BASIC_INFO& basic)
{
    data.ftCreationTime.dwLowDateTime = basic.CreationTime.LowPart;
    data.ftCreationTime.dwHighDateTime = basic.CreationTime.HighPart;
    data.ftLastAccessTime.dwLowDateTime = basic.LastAccessTime.LowPart;
    data.ftLastAccessTime.dwHighDateTime = basic.LastAccessTime.HighPart;
    data.ftLastWriteTime.dwLowDateTime = basic.LastWriteTime.LowPart;
    data.ftLastWriteTime.dwHighDateTime = basic.LastWriteTime.HighPart;
}

} // namespace

std::wstring Display(const std::wstring& path) { return StripExtended(path); }

std::wstring Extended(const std::wstring& path)
{
    if (path.rfind(L"\\\\?\\", 0) == 0 || path.rfind(L"\\??\\", 0) == 0)
    {
        return path;
    }
    if (path.rfind(L"\\\\", 0) == 0)
    {
        return L"\\\\?\\UNC\\" + path.substr(2);
    }
    if (path.size() >= MAX_PATH)
    {
        return L"\\\\?\\" + path;
    }
    return path;
}

std::wstring TrimTrailingSeparators(const std::wstring& path)
{
    std::wstring result = path;
    while (result.size() > 3 && IsSeparator(result.back()) && result[result.size() - 2] != L':')
    {
        result.pop_back();
    }
    if (result.size() == 2 && result[1] == L':')
    {
        result.push_back(L'\\');
    }
    return result;
}

std::wstring Join(const std::wstring& left, const std::wstring& right)
{
    if (left.empty())
    {
        return right;
    }
    if (right.empty())
    {
        return left;
    }
    if (IsSeparator(left.back()))
    {
        return left + right;
    }
    return left + L"\\" + right;
}

std::wstring Parent(const std::wstring& path)
{
    const std::wstring trimmed = TrimTrailingSeparators(path);
    const size_t pos = trimmed.find_last_of(L"\\/");
    if (pos == std::wstring::npos)
    {
        return {};
    }
    if (pos == 2 && trimmed[1] == L':')
    {
        return trimmed.substr(0, 3);
    }
    if (pos == 0)
    {
        return trimmed.substr(0, 1);
    }
    return trimmed.substr(0, pos);
}

std::wstring FileName(const std::wstring& path)
{
    const std::wstring trimmed = TrimTrailingSeparators(path);
    const size_t pos = trimmed.find_last_of(L"\\/");
    if (pos == std::wstring::npos)
    {
        return trimmed;
    }
    return trimmed.substr(pos + 1);
}

std::wstring Upper(const std::wstring& text)
{
    std::wstring result = text;
    if (!result.empty())
    {
        ::CharUpperBuffW(result.data(), static_cast<DWORD>(result.size()));
    }
    return result;
}

bool IsWildcard(const std::wstring& path) { return path.find_first_of(L"*?") != std::wstring::npos; }

std::wstring VolumeRoot(const std::wstring& path)
{
    const std::wstring p = StripExtended(path);
    if (p.empty())
    {
        return {};
    }
    if (p.rfind(L"\\\\", 0) == 0)
    {
        return UncShareRoot(p);
    }
    if (p.size() >= 2 && p[1] == L':')
    {
        return p.substr(0, 2);
    }
    return {};
}

bool IsSameVolume(const std::wstring& a, const std::wstring& b)
{
    const std::wstring va = VolumeRoot(a);
    const std::wstring vb = VolumeRoot(b);
    if (va.empty() || vb.empty())
    {
        return false;
    }
    return _wcsicmp(va.c_str(), vb.c_str()) == 0;
}

bool GetAttributes(const std::wstring& path, DWORD& attributes)
{
    attributes = ::GetFileAttributesW(Extended(path).c_str());
    return attributes != INVALID_FILE_ATTRIBUTES;
}

bool Exists(const std::wstring& path)
{
    DWORD attributes = 0;
    return GetAttributes(path, attributes);
}

bool IsDirectory(const std::wstring& path)
{
    DWORD attributes = 0;
    return GetAttributes(path, attributes) && (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

bool IsReparsePoint(const std::wstring& path)
{
    DWORD attributes = 0;
    return GetAttributes(path, attributes) && (attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
}

HANDLE OpenDirectory(const std::wstring& path)
{
    return ::CreateFileW(Extended(path).c_str(), FILE_READ_ATTRIBUTES | FILE_LIST_DIRECTORY | SYNCHRONIZE,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
}

bool Stat(const std::wstring& path, WIN32_FIND_DATAW& data)
{
    data = {};
    DWORD attributes = 0;
    if (!GetAttributes(path, attributes))
    {
        // GetFileAttributesW has no documented error codes, but ERROR_ACCESS_DENIED
        // and ERROR_FILE_NOT_FOUND are what callers show; normalise "missing".
        const DWORD code = ::GetLastError();
        ::SetLastError(code == ERROR_SUCCESS ? ERROR_FILE_NOT_FOUND : code);
        return false;
    }
    data.dwFileAttributes = attributes;
    wcsncpy_s(data.cFileName, FileName(path).c_str(), _TRUNCATE);

    const HANDLE handle = ::CreateFileW(Extended(path).c_str(), FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (handle == INVALID_HANDLE_VALUE)
    {
        return true; // attributes alone are enough for most callers
    }
    FILE_BASIC_INFO basic{};
    if (::GetFileInformationByHandleEx(handle, FileBasicInfo, &basic, sizeof(basic)) != FALSE)
    {
        CopyTimes(data, basic);
    }
    FILE_STANDARD_INFO standard{};
    if (::GetFileInformationByHandleEx(handle, FileStandardInfo, &standard, sizeof(standard)) != FALSE)
    {
        data.nFileSizeLow = standard.EndOfFile.LowPart;
        data.nFileSizeHigh = standard.EndOfFile.HighPart;
    }
    ::CloseHandle(handle);
    return true;
}

bool FindDirectory(const std::wstring& path, WIN32_FIND_DATAW& data)
{
    if (!Stat(path, data))
    {
        return false;
    }
    return (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

bool EnsureDirectory(const std::wstring& path, DWORD& code)
{
    if (path.empty())
    {
        return true;
    }
    if (::CreateDirectoryW(Extended(path).c_str(), nullptr) != FALSE)
    {
        return true;
    }
    const DWORD result = ::GetLastError();
    if (result == ERROR_ALREADY_EXISTS)
    {
        return true;
    }
    if (result == ERROR_PATH_NOT_FOUND)
    {
        const std::wstring parent = Parent(path);
        if (!parent.empty() && parent != path)
        {
            DWORD parent_code = 0;
            if (!EnsureDirectory(parent, parent_code))
            {
                code = parent_code;
                return false;
            }
            if (::CreateDirectoryW(Extended(path).c_str(), nullptr) != FALSE)
            {
                return true;
            }
            code = ::GetLastError();
            return code == ERROR_ALREADY_EXISTS;
        }
    }
    code = result;
    return false;
}

bool EnsureTargetRoot(const std::wstring& path, DWORD& code)
{
    if (path.empty())
    {
        return true;
    }
    DWORD attributes = 0;
    if (GetAttributes(path, attributes))
    {
        // Copying into an existing file is a mistake better reported up front.
        if ((attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
        {
            code = ERROR_DIRECTORY;
            return false;
        }
        return true;
    }
    return EnsureDirectory(path, code);
}

bool OpenEnumeration(const std::wstring& path, DirectoryEnumeration& state)
{
    state.handle = OpenDirectory(path);
    if (state.handle == INVALID_HANDLE_VALUE)
    {
        return false;
    }
    // One batch holds a few hundred short names, so a directory usually costs a
    // single syscall instead of one per entry.
    state.buffer.assign(64 * 1024, 0);
    state.cursor = 0;
    state.hasBatch = false;
    state.done = false;
    return true;
}

void CloseEnumeration(DirectoryEnumeration& state)
{
    if (state.handle != INVALID_HANDLE_VALUE)
    {
        ::CloseHandle(state.handle);
        state.handle = INVALID_HANDLE_VALUE;
    }
    state.hasBatch = false;
    state.done = true;
}

bool EnumerateNext(DirectoryEnumeration& state, WIN32_FIND_DATAW& data, std::wstring& name)
{
    if (state.done || state.handle == INVALID_HANDLE_VALUE)
    {
        ::SetLastError(ERROR_NO_MORE_FILES);
        return false;
    }

    for (;;)
    {
        if (!state.hasBatch)
        {
            const BOOL ok = ::GetFileInformationByHandleEx(state.handle, FileIdBothDirectoryInfo,
                state.buffer.data(), static_cast<DWORD>(state.buffer.size()));
            if (ok == FALSE)
            {
                const DWORD code = ::GetLastError();
                if (code == ERROR_NO_MORE_FILES || code == ERROR_SUCCESS)
                {
                    state.done = true;
                    ::SetLastError(ERROR_NO_MORE_FILES);
                    return false;
                }
                ::SetLastError(code);
                return false;
            }
            state.hasBatch = true;
            state.cursor = 0;
        }

        const auto* info = reinterpret_cast<const FILE_ID_BOTH_DIR_INFO*>(state.buffer.data() + state.cursor);
        const DWORD next = info->NextEntryOffset;

        AssignName(name, info->FileName, info->FileNameLength);

        // Advance within this batch before yielding. The OS has already moved
        // the directory past the whole batch, so the cursor must walk the
        // NextEntryOffset chain or every entry after the first is lost.
        if (next == 0 || state.cursor + next >= state.buffer.size())
        {
            state.hasBatch = false; // last entry, or a defensive stop on a bad offset
        }
        else
        {
            state.cursor += next;
        }

        if (name.empty() || DotsOnly(name.c_str()))
        {
            continue;
        }

        data = {};
        data.dwFileAttributes = info->FileAttributes;
        data.ftCreationTime.dwLowDateTime = info->CreationTime.LowPart;
        data.ftCreationTime.dwHighDateTime = info->CreationTime.HighPart;
        data.ftLastAccessTime.dwLowDateTime = info->LastAccessTime.LowPart;
        data.ftLastAccessTime.dwHighDateTime = info->LastAccessTime.HighPart;
        data.ftLastWriteTime.dwLowDateTime = info->LastWriteTime.LowPart;
        data.ftLastWriteTime.dwHighDateTime = info->LastWriteTime.HighPart;
        data.nFileSizeLow = info->EndOfFile.LowPart;
        data.nFileSizeHigh = info->EndOfFile.HighPart;
        // FILE_ID_BOTH_DIR_INFO does not carry the reparse tag; dwReserved0 is
        // left 0 and the caller infers placeholders from the attributes.
        data.dwReserved0 = 0;
        data.dwReserved1 = info->EaSize;
        wcsncpy_s(data.cFileName, name.c_str(), _TRUNCATE);
        ::SetLastError(ERROR_SUCCESS);
        return true;
    }
}

bool ListDirectory(const std::wstring& path, const std::wstring& pattern, std::vector<WIN32_FIND_DATAW>& entries)
{
    DirectoryEnumeration state;
    if (!OpenEnumeration(path, state))
    {
        return false;
    }
    WIN32_FIND_DATAW data{};
    std::wstring name;
    while (EnumerateNext(state, data, name))
    {
        if (Matches(name, pattern))
        {
            entries.push_back(data);
        }
    }
    CloseEnumeration(state);
    return true;
}

bool DeleteEntry(const std::wstring& path, bool directory, DWORD& code)
{
    const std::wstring extended = Extended(path);
    DWORD attributes = 0;
    if (!GetAttributes(path, attributes))
    {
        code = ::GetLastError();
        return false;
    }
    if ((attributes & FILE_ATTRIBUTE_READONLY) != 0)
    {
        ::SetFileAttributesW(extended.c_str(), attributes & ~FILE_ATTRIBUTE_READONLY);
    }
    const BOOL ok = directory ? ::RemoveDirectoryW(extended.c_str()) : ::DeleteFileW(extended.c_str());
    if (ok == FALSE)
    {
        code = ::GetLastError();
        return false;
    }
    return true;
}

} // namespace fe::fs