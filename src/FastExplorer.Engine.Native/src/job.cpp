// FastExplorer copy engine — planner and worker pool.
// MIT License. Copyright (c) FastExplorer contributors.
//
// The planner walks each source tree once and records every directory and file
// as an Item. The executor then creates all directories first (parents before
// children, single threaded, no per-file existence check) and hands the files
// to a fixed pool of workers, each issuing one file system call at a time.
//
// That shape comes straight out of the harness in bench/FastExplorer.Bench:
// CopyFile2 from 8 parallel callers moved 13,500 small files 2.6x faster than a
// single caller, and more workers only got slower.

#include "job.h"

#include "fsutil.h"

#include <algorithm>
#include <thread>

namespace fe {

namespace {

constexpr u8 kItemDir = 0x01;
constexpr u8 kItemRoot = 0x02;
constexpr u8 kItemDelete = 0x04;

constexpr int kMaxWorkers = 32;
constexpr int kDefaultWorkers = 8;

std::wstring Trim(const std::wstring& value)
{
    const size_t first = value.find_first_not_of(L" \t\r\n");
    if (first == std::wstring::npos)
    {
        return {};
    }
    const size_t last = value.find_last_not_of(L" \t\r\n");
    return value.substr(first, last - first + 1);
}

std::wstring FormatError(DWORD code)
{
    wchar_t* message = nullptr;
    const DWORD length = ::FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM |
                                              FORMAT_MESSAGE_IGNORE_INSERTS,
        nullptr, code, 0, reinterpret_cast<wchar_t*>(&message), 0, nullptr);
    std::wstring text;
    if (length > 0 && message != nullptr)
    {
        text.assign(message, length);
        while (!text.empty() && (text.back() == L'\r' || text.back() == L'\n' || text.back() == L' '))
        {
            text.pop_back();
        }
    }
    if (message != nullptr)
    {
        ::LocalFree(message);
    }
    if (text.empty())
    {
        text = L"error " + std::to_wstring(code);
    }
    return text;
}

} // namespace

std::vector<std::wstring> SplitList(const std::wstring& text)
{
    std::vector<std::wstring> parts;
    size_t start = 0;
    while (start <= text.size())
    {
        size_t end = text.find(L'|', start);
        if (end == std::wstring::npos)
        {
            end = text.size();
        }
        std::wstring part = Trim(text.substr(start, end - start));
        if (!part.empty())
        {
            parts.push_back(std::move(part));
        }
        if (end == text.size())
        {
            break;
        }
        start = end + 1;
    }
    return parts;
}

std::wstring JoinList(const std::vector<std::wstring>& parts, wchar_t separator)
{
    std::wstring result;
    for (const auto& part : parts)
    {
        if (!result.empty())
        {
            result.push_back(separator);
        }
        result.append(part);
    }
    return result;
}

bool ParseRoots(const std::wstring& text, std::vector<Root>& roots, std::wstring& error)
{
    for (auto part : SplitList(text))
    {
        Root root;
        if (part.size() >= 2 && part.back() == L'*' && (part[part.size() - 2] == L'\\' || part[part.size() - 2] == L'/'))
        {
            root.source = fs::TrimTrailingSeparators(part.substr(0, part.size() - 2));
            root.contents = true;
        }
        else
        {
            root.source = fs::TrimTrailingSeparators(part);
        }
        if (root.source.empty())
        {
            error = L"empty source path";
            return false;
        }
        if (fs::IsWildcard(root.source))
        {
            error = L"wildcards are not supported: " + root.source;
            return false;
        }
        roots.push_back(std::move(root));
    }
    if (roots.empty())
    {
        error = L"no source specified";
        return false;
    }
    return true;
}

Job::Job(std::wstring id, Op op, std::wstring destination, std::vector<Root> roots, Options options)
    : id_(std::move(id)), op_(op), destination_(std::move(destination)), roots_(std::move(roots)), options_(options)
{
    if (options_.workers <= 0)
    {
        options_.workers = kDefaultWorkers;
    }
    options_.workers = std::clamp(options_.workers, 1, kMaxWorkers);
}

std::wstring Job::operation() const
{
    switch (op_)
    {
    case Op::Copy: return L"copy";
    case Op::Move: return L"move";
    case Op::Delete: return L"delete";
    case Op::CopyVerify: return L"copy-verify";
    }
    return L"copy";
}

void Job::WaitWhilePaused()
{
    while (paused_.load(std::memory_order_relaxed) && !cancel_.load(std::memory_order_relaxed))
    {
        ::Sleep(20);
    }
}

void Job::SetActive(const std::wstring& name, bool add)
{
    std::lock_guard lock(mutex_);
    if (add)
    {
        if (active_.size() < 8)
        {
            active_.push_back(name);
        }
        return;
    }
    const auto it = std::find(active_.begin(), active_.end(), name);
    if (it != active_.end())
    {
        active_.erase(it);
    }
}

std::wstring Job::CurrentItems() const
{
    std::lock_guard lock(mutex_);
    std::wstring result;
    for (size_t i = 0; i < active_.size() && i < 3; ++i)
    {
        if (!result.empty())
        {
            result.push_back(L'|');
        }
        result.append(active_[i]);
    }
    return result;
}

void Job::RecordError(const std::wstring& path, const wchar_t* stage, DWORD code)
{
    RecordErrorText(path, std::wstring(stage) + L": " + FormatError(code) + L" (" + std::to_wstring(code) + L")");
}

void Job::RecordErrorText(const std::wstring& path, const std::wstring& message)
{
    errors_count_.fetch_add(1, std::memory_order_relaxed);
    std::lock_guard lock(mutex_);
    // Keep memory bounded on pathologically broken trees; the count still grows.
    if (errors_.size() < 1000)
    {
        errors_.emplace_back(fs::Display(path), message);
    }
}

void Job::TakeErrors(std::vector<std::pair<std::wstring, std::wstring>>& sink)
{
    std::lock_guard lock(mutex_);
    for (auto& entry : errors_)
    {
        sink.push_back(std::move(entry));
    }
    errors_.clear();
}

void Job::AddPendingSample(u64 files, u64 bytes)
{
    std::lock_guard lock(mutex_);
    pending_.push_back(Sample{files, bytes});
    // A client that stops reading must not grow this without bound.
    if (pending_.size() > 4096)
    {
        pending_.erase(pending_.begin(), pending_.begin() + 2048);
    }
}

std::string Job::TakeSamples()
{
    std::lock_guard lock(mutex_);
    std::string out;
    for (const auto& sample : pending_)
    {
        if (!out.empty())
        {
            out.push_back(',');
        }
        char text[64];
        std::snprintf(text, sizeof(text), "{\"b\":%llu,\"f\":%llu}", sample.bytes, sample.files);
        out += text;
    }
    pending_.clear();
    return out;
}

// ---------------------------------------------------------------------------
// Planner
// ---------------------------------------------------------------------------

void Job::Plan()
{
    items_.clear();
    directory_targets_.clear();
    items_.reserve(4096);

    if (op_ != Op::Delete && !destination_.empty())
    {
        DWORD code = 0;
        if (!fs::EnsureTargetRoot(destination_, code))
        {
            RecordError(destination_, L"cannot use destination", code);
            return;
        }
    }

    for (const auto& root : roots_)
    {
        if (cancel_.load(std::memory_order_relaxed))
        {
            return;
        }
        WalkRoot(root);
    }

    // Deletion runs deepest first so parents are empty by the time they go.
    if (op_ == Op::Delete)
    {
        std::reverse(items_.begin(), items_.end());
    }
}

void Job::WalkRoot(const Root& root)
{
    const std::wstring& source = root.source;
    WIN32_FIND_DATAW data{};
    if (!fs::Stat(source, data))
    {
        DWORD code = ::GetLastError();
        RecordError(source, code == ERROR_ACCESS_DENIED ? L"source access denied" : L"source not found", code);
        return;
    }

    const bool is_directory = (data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;

    if (root.contents)
    {
        if (!is_directory)
        {
            RecordError(source, L"source is not a directory", ERROR_DIRECTORY);
            return;
        }
        Walk(source, destination_);
        return;
    }

    const std::wstring target = destination_.empty() ? source : fs::Join(destination_, fs::FileName(source));

    if (is_directory)
    {
        QueueDirectory(source, target, true);
        if (options_.recursive)
        {
            Walk(source, target);
        }
        return;
    }

    QueueFile(source, target, data);
}

void Job::QueueDirectory(const std::wstring& source, const std::wstring& target, bool root)
{
    Item item;
    item.flags = static_cast<u8>(kItemDir | (root ? kItemRoot : 0));
    item.source = source;
    item.target = target;
    item.name = fs::FileName(target);
    items_.push_back(std::move(item));
    if (op_ != Op::Delete)
    {
        // Creating an existing folder is a no-op, but a duplicate target (copying
        // "a\x" and "b\x" into one place) must not be queued twice either.
        if (std::find(directory_targets_.begin(), directory_targets_.end(), target) == directory_targets_.end())
        {
            directory_targets_.push_back(target);
        }
    }
}

void Job::QueueFile(const std::wstring& source, const std::wstring& target, const WIN32_FIND_DATAW& data)
{
    Item item;
    item.flags = op_ == Op::Delete ? kItemDelete : 0;
    item.size = (static_cast<u64>(data.nFileSizeHigh) << 32) | data.nFileSizeLow;
    item.source = source;
    item.target = target;
    item.name = fs::FileName(source);
    items_.push_back(std::move(item));
    files_total_.fetch_add(1, std::memory_order_relaxed);
    if (op_ != Op::Delete)
    {
        bytes_total_.fetch_add(item.size, std::memory_order_relaxed);
    }
}

void Job::Walk(const std::wstring& sourceDir, const std::wstring& targetDir)
{
    if (cancel_.load(std::memory_order_relaxed))
    {
        return;
    }

    fs::DirectoryEnumeration state;
    if (!fs::OpenEnumeration(sourceDir, state))
    {
        RecordError(sourceDir, L"cannot open directory", ::GetLastError());
        return;
    }

    std::vector<std::wstring> subdirectories;
    WIN32_FIND_DATAW data{};
    std::wstring name;
    for (;;)
    {
        if (!fs::EnumerateNext(state, data, name))
        {
            const DWORD code = ::GetLastError();
            if (code != ERROR_NO_MORE_FILES)
            {
                RecordError(sourceDir, L"directory enumeration failed", code);
            }
            break;
        }

        if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0)
        {
            QueueDirectory(fs::Join(sourceDir, name), fs::Join(targetDir, name), false);
            if ((data.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
            {
                // Junctions and symlinks are recreated as empty folders but not
                // followed, like Explorer does; that also keeps a link pointing
                // at an ancestor from recursing forever.
                subdirectories.push_back(name);
            }
        }
        else
        {
            QueueFile(fs::Join(sourceDir, name), fs::Join(targetDir, name), data);
        }
    }
    fs::CloseEnumeration(state);

    for (const auto& dir : subdirectories)
    {
        if (cancel_.load(std::memory_order_relaxed))
        {
            return;
        }
        Walk(fs::Join(sourceDir, dir), fs::Join(targetDir, dir));
    }
}

// ---------------------------------------------------------------------------
// Executor
// ---------------------------------------------------------------------------

void Job::MarkDone(const Item& item)
{
    if ((item.flags & kItemDir) != 0)
    {
        return;
    }
    files_done_.fetch_add(1, std::memory_order_relaxed);
    if (op_ != Op::Delete)
    {
        bytes_done_.fetch_add(item.size, std::memory_order_relaxed);
    }
}

bool Job::Run()
{
    if (op_ != Op::Delete && !cancel_.load(std::memory_order_relaxed))
    {
        // One pass, parents first: workers never race to create the same folder
        // and never pay for an existence check per file.
        DWORD code = 0;
        for (const auto& directory : directory_targets_)
        {
            if (cancel_.load(std::memory_order_relaxed))
            {
                break;
            }
            if (!fs::EnsureDirectory(directory, code))
            {
                RecordError(directory, L"cannot create directory", code);
            }
        }
    }

    if (files_total_.load(std::memory_order_relaxed) == 0)
    {
        if (op_ == Op::Delete && !cancel_.load(std::memory_order_relaxed))
        {
            // Planned children-first, so a single reverse pass is enough.
            for (size_t i = items_.size(); i > 0; --i)
            {
                const Item& item = items_[i - 1];
                if ((item.flags & kItemDir) != 0)
                {
                    ExecuteDirectory(item);
                }
            }
        }
        else if (op_ != Op::Delete && options_.preserve_times)
        {
            for (size_t i = items_.size(); i > 0; --i)
            {
                const Item& item = items_[i - 1];
                if ((item.flags & kItemDir) != 0)
                {
                    fs::CopyDirectoryMetadata(item.source, item.target, true);
                }
            }
        }
        return errors_count_.load(std::memory_order_relaxed) == 0;
    }

    std::atomic<size_t> next{0};
    const size_t workers = static_cast<size_t>(options_.workers);

    auto worker = [this, &next]() {
        for (;;)
        {
            if (cancel_.load(std::memory_order_relaxed))
            {
                return;
            }
            WaitWhilePaused();
            if (cancel_.load(std::memory_order_relaxed))
            {
                return;
            }

            const size_t index = next.fetch_add(1, std::memory_order_relaxed);
            if (index >= items_.size())
            {
                return;
            }

            const Item& item = items_[index];
            if ((item.flags & kItemDir) != 0)
            {
                if (op_ == Op::Delete && (item.flags & kItemRoot) == 0)
                {
                    ExecuteDirectory(item);
                }
                continue;
            }

            SetActive(item.name, true);
            if ((item.flags & kItemDelete) != 0)
            {
                ExecuteDelete(item);
            }
            else if (op_ == Op::Move)
            {
                ExecuteMove(item);
            }
            else
            {
                ExecuteCopy(item);
            }
            SetActive(item.name, false);
        }
    };

    std::vector<std::thread> threads;
    threads.reserve(workers - 1);
    for (size_t i = 1; i < workers; ++i)
    {
        threads.emplace_back(worker);
    }
    worker();
    for (auto& thread : threads)
    {
        thread.join();
    }

    // Folders get their timestamps last, deepest first: writing a file into a
    // folder touches that folder's own timestamp.
    if (op_ != Op::Delete && options_.preserve_times)
    {
        for (size_t i = items_.size(); i > 0; --i)
        {
            const Item& item = items_[i - 1];
            if ((item.flags & kItemDir) != 0)
            {
                fs::CopyDirectoryMetadata(item.source, item.target, true);
            }
        }
    }

    if (op_ == Op::Move && !cancel_.load(std::memory_order_relaxed))
    {
        CleanupEmptyDirectories();
    }

    return errors_count_.load(std::memory_order_relaxed) == 0;
}

void Job::ExecuteDirectory(const Item& item)
{
    DWORD code = 0;
    if (!fs::DeleteEntry(item.source, true, code))
    {
        // Folders that still hold something a copy could not take are a normal
        // outcome of a partial move, not an error of their own.
        if (code != ERROR_DIR_NOT_EMPTY && code != ERROR_FILE_NOT_FOUND && code != ERROR_PATH_NOT_FOUND)
        {
            RecordError(item.source, L"cannot remove directory", code);
        }
    }
}

void Job::ExecuteDelete(const Item& item)
{
    DWORD code = 0;
    if (!fs::DeleteEntry(item.source, false, code))
    {
        RecordError(item.source, L"cannot delete", code);
        return;
    }
    MarkDone(item);
}

void Job::ExecuteCopy(const Item& item)
{
    if (!options_.overwrite)
    {
        DWORD existing = 0;
        if (fs::GetAttributes(item.target, existing))
        {
            skipped_.fetch_add(1, std::memory_order_relaxed);
            MarkDone(item);
            return;
        }
    }

    DWORD code = 0;
    if (!fs::CopyFile(item.source, item.target, item.size, &bytes_done_, code))
    {
        RecordError(item.target, L"copy failed", code);
        return;
    }

    fs::FinalizeMetadata(item.source, item.target, options_.preserve_times, options_.preserve_attributes);
    files_done_.fetch_add(1, std::memory_order_relaxed);
}

void Job::ExecuteMove(const Item& item)
{
    // overwrite=false must mean "leave existing targets alone" for moves too:
    // the same-volume path below is MoveFileExW with REPLACE_EXISTING, which
    // would otherwise replace the target silently while copy skips it.
    if (!options_.overwrite && (item.flags & kItemDir) == 0)
    {
        DWORD existing = 0;
        if (fs::GetAttributes(item.target, existing))
        {
            skipped_.fetch_add(1, std::memory_order_relaxed);
            MarkDone(item);
            return;
        }
    }

    if (fs::IsSameVolume(item.source, item.target) &&
        ::MoveFileExW(fs::Extended(item.source).c_str(), fs::Extended(item.target).c_str(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != FALSE)
    {
        // Same volume: the rename is the entire move. No data, no copy.
        files_done_.fetch_add(1, std::memory_order_relaxed);
        bytes_done_.fetch_add(item.size, std::memory_order_relaxed);
        return;
    }

    // Moving a folder across volumes: recreate it, children move themselves.
    if ((item.flags & kItemDir) != 0)
    {
        DWORD code = 0;
        if (!fs::EnsureDirectory(item.target, code))
        {
            RecordError(item.target, L"cannot create directory", code);
        }
        return;
    }

    DWORD code = 0;
    if (!fs::CopyFile(item.source, item.target, item.size, &bytes_done_, code))
    {
        RecordError(item.target, L"copy failed", code);
        return;
    }
    fs::FinalizeMetadata(item.source, item.target, options_.preserve_times, options_.preserve_attributes);

    DWORD delete_code = 0;
    if (!fs::DeleteEntry(item.source, false, delete_code))
    {
        RecordError(item.source, L"copied, but the source could not be deleted", delete_code);
    }
    files_done_.fetch_add(1, std::memory_order_relaxed);
}

void Job::CleanupEmptyDirectories()
{
    // Source folders are planned parents-first, so removing them in reverse
    // order takes every child before its parent.
    for (size_t i = items_.size(); i > 0; --i)
    {
        const Item& item = items_[i - 1];
        if ((item.flags & kItemDir) == 0)
        {
            continue;
        }
        DWORD code = 0;
        (void)fs::DeleteEntry(item.source, true, code);
    }
}

} // namespace fe
