// FastExplorer copy engine — job model, planner and executor.
// MIT License. Copyright (c) FastExplorer contributors.

#pragma once

#include "common.h"

#include "transfer.h"

namespace fe {

enum class Op : int
{
    Copy = 0,
    Move = 1,
    Delete = 2,
    CopyVerify = 3,
};

struct Root
{
    std::wstring source;
    bool contents = false; // "C:\Dir\*": merge contents, do not nest
};

struct Options
{
    bool recursive = true;
    bool verify = false;
    int workers = 8;
    bool preserve_times = true;
    bool preserve_attributes = true;
    bool overwrite = true;
};

struct Item
{
    // Bit flags: 1 directory, 2 root, 4 delete.
    u8 flags = 0;
    u64 size = 0;
    std::wstring source;
    std::wstring target;
    std::wstring name;
};

// Splits "a|b|c" (whitespace trimmed, empty parts dropped).
std::vector<std::wstring> SplitList(const std::wstring& text);
std::wstring JoinList(const std::vector<std::wstring>& parts, wchar_t separator);

// Parses a root specification. Returns false and sets error on invalid input.
bool ParseRoots(const std::wstring& text, std::vector<Root>& roots, std::wstring& error);

class Job
{
public:
    Job(std::wstring id, Op op, std::wstring destination, std::vector<Root> roots, Options options);

    Job(const Job&) = delete;
    Job& operator=(const Job&) = delete;

    // Enumerates everything without touching the destination.
    void Plan();

    // Runs the plan on `options.workers` threads. Returns true when no item failed.
    bool Run();

    void Cancel() { cancel_.store(true, std::memory_order_relaxed); }
    void Pause(bool paused) { paused_.store(paused, std::memory_order_relaxed); }

    bool IsCancelled() const { return cancel_.load(std::memory_order_relaxed); }
    bool IsPaused() const { return paused_.load(std::memory_order_relaxed); }

    // Set by RunJob right before it posts "completed". The command loop's
    // progress tick must not emit status lines for a job that already finished:
    // the UI would flip a terminal state back to Running.
    void MarkFinished() { finished_.store(true, std::memory_order_release); }
    bool IsFinished() const { return finished_.load(std::memory_order_acquire); }

    const std::wstring& id() const { return id_; }
    const std::wstring& destination() const { return destination_; }
    const Options& options() const { return options_; }
    std::wstring operation() const;

    u64 FilesTotal() const { return files_total_.load(std::memory_order_relaxed); }
    u64 FilesDone() const { return files_done_.load(std::memory_order_relaxed); }
    u64 BytesTotal() const { return bytes_total_.load(std::memory_order_relaxed); }
    u64 BytesDone() const { return bytes_done_.load(std::memory_order_relaxed); }
    u64 BytesCopied() const { return bytes_copied_.load(std::memory_order_relaxed); }
    u64 ErrorCount() const { return errors_count_.load(std::memory_order_relaxed); }
    u64 Skipped() const { return skipped_.load(std::memory_order_relaxed); }
    u64 ItemCount() const { return items_.size(); }

    // Current file names ("a|b|c") for the progress display.
    std::wstring CurrentItems() const;

    // Moves recorded errors into sink and clears the list.
    void TakeErrors(std::vector<std::pair<std::wstring, std::wstring>>& sink);

    // Throughput samples collected since the last tick (JSON array body).
    void AddPendingSample(u64 files, u64 bytes);
    std::string TakeSamples();

private:
    void WalkRoot(const Root& root);
    void Walk(const std::wstring& sourceDir, const std::wstring& targetDir);
    void QueueFile(const std::wstring& source, const std::wstring& target, const WIN32_FIND_DATAW& data);
    void QueueDirectory(const std::wstring& source, const std::wstring& target, bool root);

    void ExecuteCopy(const Item& item);
    void ExecuteDelete(const Item& item);
    void ExecuteMove(const Item& item);
    void ExecuteDirectory(const Item& item);

    void RecordError(const std::wstring& path, const wchar_t* stage, DWORD code);
    void RecordErrorText(const std::wstring& path, const std::wstring& message);
    void MarkDone(const Item& item);
    void WaitWhilePaused();
    void SetActive(const std::wstring& name, bool add);
    void CleanupEmptyDirectories();

    std::wstring id_;
    Op op_;
    std::wstring destination_;
    std::vector<Root> roots_;
    Options options_;

    std::vector<Item> items_;
    // Directory targets in planning order (parents before children) so a copy
    // can create them in one pass without extra existence checks per file.
    std::vector<std::wstring> directory_targets_;
    std::vector<std::pair<std::wstring, std::wstring>> errors_;

    std::atomic<u64> files_total_{0};
    std::atomic<u64> files_done_{0};
    std::atomic<u64> bytes_total_{0};
    std::atomic<u64> bytes_done_{0};
    std::atomic<u64> bytes_copied_{0};
    std::atomic<u64> errors_count_{0};
    std::atomic<u64> skipped_{0};
    std::atomic<bool> cancel_{false};
    std::atomic<bool> paused_{false};
    std::atomic<bool> finished_{false};

    mutable std::mutex mutex_;
    std::vector<std::wstring> active_;

    struct Sample
    {
        u64 files = 0;
        u64 bytes = 0;
    };
    std::vector<Sample> pending_;
};

} // namespace fe
