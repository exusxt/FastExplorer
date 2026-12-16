// FastExplorer copy engine — data transfer strategies.
// MIT License. Copyright (c) FastExplorer contributors.
//
// Evidence behind the defaults (docs/BENCHMARK-RESULTS.md):
//   * CopyFile2 called from 8 threads was 2.6x faster than one caller on 13,500
//     small files and best for the mixed corpus too.
//   * COPY_FILE_NO_BUFFERING halved large-file throughput on the test device.
//   * COPY_FILE_DISABLE_PRE_ALLOCATION hurt every corpus.
// So: buffered, preallocated CopyFile2 with a parallel scheduler, and a custom
// stream loop for the cases CopyFile2 cannot serve.

#include "transfer.h"

#include "fsutil.h"

namespace fe::fs {

namespace {

std::vector<u8>& Buffer()
{
    static thread_local std::vector<u8> buffer(static_cast<size_t>(1) << 20);
    return buffer;
}

bool StreamCopyInner(const std::wstring& source, const std::wstring& target, u64 size, std::atomic<u64>* progress,
    DWORD& code)
{
    const HANDLE in = ::CreateFileW(Extended(source).c_str(), GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN,
        nullptr);
    if (in == INVALID_HANDLE_VALUE)
    {
        code = ::GetLastError();
        return false;
    }

    const HANDLE out = ::CreateFileW(Extended(target).c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS,
        FILE_ATTRIBUTE_NORMAL, nullptr);
    if (out == INVALID_HANDLE_VALUE)
    {
        code = ::GetLastError();
        ::CloseHandle(in);
        return false;
    }

    // Preallocate so the file system can place the extents in one go.
    if (size > 0)
    {
        FILE_ALLOCATION_INFO info{};
        info.AllocationSize.QuadPart = static_cast<LONGLONG>(size);
        (void)::SetFileInformationByHandle(out, FileAllocationInfo, &info, sizeof(info));
    }

    std::vector<u8>& buffer = Buffer();
    bool ok = true;
    code = 0;
    for (;;)
    {
        DWORD read = 0;
        if (::ReadFile(in, buffer.data(), static_cast<DWORD>(buffer.size()), &read, nullptr) == FALSE)
        {
            ok = false;
            code = ::GetLastError();
            break;
        }
        if (read == 0)
        {
            break;
        }
        DWORD offset = 0;
        while (offset < read)
        {
            DWORD written = 0;
            if (::WriteFile(out, buffer.data() + offset, read - offset, &written, nullptr) == FALSE)
            {
                ok = false;
                code = ::GetLastError();
                break;
            }
            offset += written;
        }
        if (!ok)
        {
            break;
        }
        if (progress != nullptr)
        {
            progress->fetch_add(read, std::memory_order_relaxed);
        }
    }

    ::CloseHandle(in);
    ::CloseHandle(out);
    return ok;
}

} // namespace

Method ChooseMethod(u64 size)
{
    (void)size;
    return Method::CopyFile2;
}

bool CopyFile(const std::wstring& source, const std::wstring& target, u64 size, std::atomic<u64>* progress,
    DWORD& code)
{
    COPYFILE2_EXTENDED_PARAMETERS params{};
    params.dwSize = sizeof(params);
    params.dwCopyFlags = 0; // buffered, preallocated, server-side offload allowed
    const HRESULT hr = ::CopyFile2(Extended(source).c_str(), Extended(target).c_str(), &params);
    if (SUCCEEDED(hr))
    {
        // CopyFile2 reports completion per file. That is enough for the shelf's
        // ~10 Hz throughput meter; per-chunk reporting for huge files is a
        // phase-2 refinement (see docs/COPY-ENGINE.md).
        if (progress != nullptr)
        {
            progress->fetch_add(size, std::memory_order_relaxed);
        }
        return true;
    }

    code = HRESULT_CODE(hr);

    // CopyFile2 refuses a handful of legitimate cases (encrypted files copied
    // without the owner's key, some virtual/cloud files). The plain stream loop
    // gets those, and it surfaces the real Win32 error when it cannot either.
    if (code == ERROR_ACCESS_DENIED || code == ERROR_INVALID_FUNCTION || code == ERROR_NOT_SUPPORTED ||
        code == ERROR_CANT_ACCESS_FILE)
    {
        DWORD stream_code = 0;
        if (StreamCopyInner(source, target, size, progress, stream_code))
        {
            return true;
        }
        if (stream_code != 0)
        {
            code = stream_code;
        }
    }
    return false;
}

bool CopyDirectoryMetadata(const std::wstring& source, const std::wstring& target, bool times)
{
    if (!times)
    {
        return true;
    }
    const HANDLE in = ::CreateFileW(Extended(source).c_str(), FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (in == INVALID_HANDLE_VALUE)
    {
        return true;
    }
    FILE_BASIC_INFO info{};
    if (::GetFileInformationByHandleEx(in, FileBasicInfo, &info, sizeof(info)) != FALSE)
    {
        const HANDLE out = ::CreateFileW(Extended(target).c_str(), FILE_WRITE_ATTRIBUTES,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        if (out != INVALID_HANDLE_VALUE)
        {
            FILE_BASIC_INFO update{};
            update.CreationTime = info.CreationTime;
            update.LastWriteTime = info.LastWriteTime;
            update.LastAccessTime = info.LastAccessTime;
            update.ChangeTime.QuadPart = 0;
            (void)::SetFileInformationByHandle(out, FileBasicInfo, &update, sizeof(update));
            ::CloseHandle(out);
        }
    }
    ::CloseHandle(in);
    return true;
}

void FinalizeMetadata(const std::wstring& source, const std::wstring& target, bool times, bool attributes)
{
    if (!times && !attributes)
    {
        return;
    }

    const HANDLE in = ::CreateFileW(Extended(source).c_str(), FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (in == INVALID_HANDLE_VALUE)
    {
        return;
    }

    const HANDLE out = ::CreateFileW(Extended(target).c_str(), FILE_WRITE_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (out == INVALID_HANDLE_VALUE)
    {
        ::CloseHandle(in);
        return;
    }

    // One handle-based round trip instead of GetFileTime/SetFileTime pairs.
    if (times)
    {
        FILE_BASIC_INFO info{};
        if (::GetFileInformationByHandleEx(in, FileBasicInfo, &info, sizeof(info)) != FALSE)
        {
            FILE_BASIC_INFO update{};
            update.CreationTime = info.CreationTime;
            update.LastWriteTime = info.LastWriteTime;
            update.LastAccessTime = info.LastAccessTime;
            update.ChangeTime.QuadPart = 0; // 0 means "leave alone"
            (void)::SetFileInformationByHandle(out, FileBasicInfo, &update, sizeof(update));
        }
    }

    if (attributes)
    {
        // Copy only plain flags; compression, encryption and reparse tags are not
        // attributes and must not be written back.
        constexpr DWORD kPlain = FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_HIDDEN | FILE_ATTRIBUTE_SYSTEM |
                                 FILE_ATTRIBUTE_ARCHIVE | FILE_ATTRIBUTE_NOT_CONTENT_INDEXED | FILE_ATTRIBUTE_TEMPORARY;
        FILE_BASIC_INFO info{};
        if (::GetFileInformationByHandleEx(in, FileBasicInfo, &info, sizeof(info)) != FALSE)
        {
            const DWORD masked = info.FileAttributes & kPlain;
            FILE_BASIC_INFO update{};
            update.FileAttributes = masked == 0 ? FILE_ATTRIBUTE_NORMAL : masked;
            (void)::SetFileInformationByHandle(out, FileBasicInfo, &update, sizeof(update));
        }
    }

    ::CloseHandle(in);
    ::CloseHandle(out);
}

} // namespace fe::fs
