// FastExplorer copy engine — control server.
// MIT License. Copyright (c) FastExplorer contributors.
//
// Protocol (one JSON object per line, UTF-8, both directions). The managed
// mirror of these shapes lives in src/FastExplorer.Core/Engine/EngineProtocol.cs;
// change both together.
//
//   client -> engine
//     {"cmd":"hello"}
//     {"cmd":"enqueue","id":"..","op":"copy","dest":"D:\\Target\\","sources":"C:\\a|C:\\b",
//      "workers":8,"verify":false,"flatten":false,"plainNames":false,"recursive":true,
//      "overwrite":true,"preserveTimes":true,"preserveAttributes":true}
//     {"cmd":"pause","id":"..","value":true}      (resume: value false)
//     {"cmd":"cancel","id":".."}
//     {"cmd":"query","id":".."}
//     {"cmd":"shutdown"}
//
//   A source that ends with "\*" copies the folder's contents instead of the
//   folder itself. Delete jobs take sources only.
//
//   engine -> client
//     {"ev":"ready","version":"..","pid":1234,"arch":"x64"}
//     {"ev":"planned","id":"..","files":13500,"bytes":147456000,"items":14000,"dest":"D:\\Target"}
//     {"ev":"progress","id":"..","filesDone":1,"filesTotal":2,"bytesDone":3,"bytesTotal":4,
//      "errors":0,"skipped":0,"paused":false,"names":["a","b"],
//      "samples":[{"b":1234567.0,"f":34.5}]}
//     {"ev":"itemError","id":"..","path":"C:\\x","message":"copy failed: Access denied (5)"}
//     {"ev":"completed","id":"..","ok":true,"cancelled":false,"files":1,"totalFiles":2,
//      "bytes":2,"bytesTotal":4,"copiedBytes":2,"errors":0,"skipped":0,"elapsedMs":123}
//     {"ev":"fatal","id":"..","message":"no destination specified"}
//     {"ev":"bye"}
//
//   `samples` are deltas since the previous progress line (bytes, files); the
//   client divides by the sample interval for the throughput chart.

#include "server.h"

#include "job.h"
#include "json.h"

#include <algorithm>
#include <chrono>
#include <deque>
#include <string_view>
#include <thread>

namespace fe {

namespace {

HANDLE g_in = INVALID_HANDLE_VALUE;
HANDLE g_out = INVALID_HANDLE_VALUE;

std::mutex g_out_mutex;
std::deque<std::string> g_events;
std::mutex g_events_mutex;

std::mutex g_job_mutex;
std::shared_ptr<Job> g_job;
std::thread g_job_thread;
std::string g_job_id;
std::string g_job_op;
std::string g_job_dest;
std::chrono::steady_clock::time_point g_last_sample{};
u64 g_last_files_done = 0;
u64 g_last_bytes_done = 0;

std::atomic<bool> g_quit{false};

std::string Lower(std::string_view text)
{
    std::string result(text);
    std::transform(result.begin(), result.end(), result.begin(),
        [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
    return result;
}

bool ReadPipe(HANDLE handle, void* buffer, DWORD length, DWORD& read)
{
    read = 0;
    return ::ReadFile(handle, buffer, length, &read, nullptr) != FALSE;
}

bool WriteAll(HANDLE handle, const char* data, size_t length)
{
    size_t offset = 0;
    while (offset < length)
    {
        DWORD written = 0;
        const DWORD chunk = static_cast<DWORD>(std::min<size_t>(length - offset, 1u << 16));
        if (::WriteFile(handle, data + offset, chunk, &written, nullptr) == FALSE)
        {
            return false;
        }
        if (written == 0)
        {
            return false;
        }
        offset += written;
    }
    return true;
}

// --- a deliberately small JSON object scanner ------------------------------
struct Field
{
    std::string_view key;
    std::string_view value; // raw JSON text (quoted string kept quoted)
    bool is_string = false;
};

size_t SkipWhitespace(std::string_view text, size_t pos)
{
    while (pos < text.size() && (text[pos] == ' ' || text[pos] == '\t' || text[pos] == '\r' || text[pos] == '\n'))
    {
        ++pos;
    }
    return pos;
}

size_t SkipString(std::string_view text, size_t pos)
{
    // pos points at the opening quote.
    ++pos;
    while (pos < text.size())
    {
        if (text[pos] == '\\')
        {
            // Skip the backslash and the escaped character together.
            pos += 2;
            continue;
        }
        if (text[pos] == '"')
        {
            return pos + 1; // one past the closing quote.
        }
        ++pos;
    }
    return pos;
}

std::wstring DecodeString(std::string_view raw)
{
    // raw includes the surrounding quotes.
    std::string out;
    for (size_t i = 1; i + 1 < raw.size(); ++i)
    {
        char c = raw[i];
        if (c != '\\')
        {
            out.push_back(c);
            continue;
        }
        if (i + 1 >= raw.size() - 1)
        {
            break;
        }
        const char e = raw[++i];
        switch (e)
        {
        case 'n': out.push_back('\n'); break;
        case 'r': out.push_back('\r'); break;
        case 't': out.push_back('\t'); break;
        case 'b': out.push_back('\b'); break;
        case 'f': out.push_back('\f'); break;
        case 'u':
        {
            if (i + 4 >= raw.size())
            {
                break;
            }
            const std::string hex(raw.substr(i + 1, 4));
            i += 4;
            const unsigned code = static_cast<unsigned>(std::stoul(hex, nullptr, 16));
            std::wstring wide;
            if (code >= 0xD800 && code <= 0xDBFF && i + 6 < raw.size() && raw[i + 1] == '\\' && raw[i + 2] == 'u')
            {
                const std::string low_hex(raw.substr(i + 3, 4));
                const unsigned low = static_cast<unsigned>(std::stoul(low_hex, nullptr, 16));
                i += 6;
                wide.push_back(static_cast<wchar_t>(code));
                wide.push_back(static_cast<wchar_t>(low));
            }
            else
            {
                wide.push_back(static_cast<wchar_t>(code));
            }
            // UTF-8 encode the code unit(s).
            for (wchar_t unit : wide)
            {
                if (unit < 0x80)
                {
                    out.push_back(static_cast<char>(unit));
                }
                else if (unit < 0x800)
                {
                    out.push_back(static_cast<char>(0xC0 | (unit >> 6)));
                    out.push_back(static_cast<char>(0x80 | (unit & 0x3F)));
                }
                else
                {
                    out.push_back(static_cast<char>(0xE0 | (unit >> 12)));
                    out.push_back(static_cast<char>(0x80 | ((unit >> 6) & 0x3F)));
                    out.push_back(static_cast<char>(0x80 | (unit & 0x3F)));
                }
            }
            break;
        }
        default: out.push_back(e); break;
        }
    }
    return json::FromUtf8(out);
}

bool ParseObject(std::string_view line, std::vector<Field>& fields)
{
    size_t pos = SkipWhitespace(line, 0);
    if (pos >= line.size() || line[pos] != '{')
    {
        return false;
    }
    ++pos;
    for (;;)
    {
        pos = SkipWhitespace(line, pos);
        if (pos >= line.size())
        {
            return false;
        }
        if (line[pos] == '}')
        {
            return true;
        }
        if (line[pos] != '"')
        {
            return false;
        }
        const size_t key_end = SkipString(line, pos);
        const std::string_view key_raw = line.substr(pos, key_end - pos);
        Field field;
        // Keys are ASCII; drop the quotes.
        field.key = key_raw.substr(1, key_raw.size() - 2);
        pos = SkipWhitespace(line, key_end);
        if (pos >= line.size() || line[pos] != ':')
        {
            return false;
        }
        pos = SkipWhitespace(line, pos + 1);
        if (pos >= line.size())
        {
            return false;
        }
        if (line[pos] == '"')
        {
            const size_t end = SkipString(line, pos);
            field.value = line.substr(pos, end - pos);
            field.is_string = true;
            pos = end;
        }
        else
        {
            size_t end = pos;
            while (end < line.size() && line[end] != ',' && line[end] != '}')
            {
                ++end;
            }
            field.value = line.substr(pos, end - pos);
            pos = end;
        }
        fields.push_back(field);
        pos = SkipWhitespace(line, pos);
        if (pos < line.size() && line[pos] == ',')
        {
            ++pos;
        }
    }
}

const Field* Find(const std::vector<Field>& fields, std::string_view key)
{
    for (const auto& field : fields)
    {
        if (field.key == key)
        {
            return &field;
        }
    }
    return nullptr;
}

std::wstring StringField(const std::vector<Field>& fields, std::string_view key)
{
    const Field* field = Find(fields, key);
    if (field == nullptr || !field->is_string)
    {
        return {};
    }
    return DecodeString(field->value);
}

bool BoolField(const std::vector<Field>& fields, std::string_view key, bool fallback)
{
    const Field* field = Find(fields, key);
    if (field == nullptr)
    {
        return fallback;
    }
    return field->value == "true";
}

int IntField(const std::vector<Field>& fields, std::string_view key, int fallback)
{
    const Field* field = Find(fields, key);
    if (field == nullptr)
    {
        return fallback;
    }
    try
    {
        return std::stoi(std::string(field->value));
    }
    catch (...)
    {
        return fallback;
    }
}

std::string Text(const std::wstring& value) { return json::ToUtf8(value); }

std::shared_ptr<Job> CurrentJob()
{
    std::lock_guard lock(g_job_mutex);
    return g_job;
}

std::string CurrentJobId()
{
    std::lock_guard lock(g_job_mutex);
    return g_job_id;
}

void EmitStatus(std::string_view kind, const std::string& id)
{
    const std::shared_ptr<Job> job = CurrentJob();
    if (job == nullptr || job->IsFinished())
    {
        // Never speak about a job after its "completed" line: the UI treats
        // terminal states as final, and a late progress line would resurrect it.
        return;
    }
    std::string out = "{\"ev\":";
    json::WriteString(out, std::string(kind).c_str());
    out += ",\"id\":";
    json::WriteString(out, id.c_str());
    if (job != nullptr)
    {
        out += ",\"filesDone\":" + std::to_string(job->FilesDone());
        out += ",\"filesTotal\":" + std::to_string(job->FilesTotal());
        out += ",\"bytesDone\":" + std::to_string(job->BytesDone());
        out += ",\"bytesTotal\":" + std::to_string(job->BytesTotal());
        out += ",\"errors\":" + std::to_string(job->ErrorCount());
        out += ",\"skipped\":" + std::to_string(job->Skipped());
        out += ",\"samples\":[" + job->TakeSamples() + "]";
        out += ",\"paused\":";
        json::WriteBool(out, job->IsPaused());
        out += ",\"names\":[";
        const auto names = SplitList(job->CurrentItems());
        for (size_t i = 0; i < names.size(); ++i)
        {
            if (i > 0)
            {
                out += ',';
            }
            json::WriteString(out, names[i]);
        }
        out += ']';
    }
    out += '}';
    PostEvent(std::move(out));
}

void EmitItemErrors()
{
    const std::shared_ptr<Job> job = CurrentJob();
    if (job == nullptr)
    {
        return;
    }
    const std::string id = CurrentJobId();
    std::vector<std::pair<std::wstring, std::wstring>> pending;
    job->TakeErrors(pending);
    for (auto& entry : pending)
    {
        std::string out = "{\"ev\":\"itemError\",\"id\":";
        json::WriteString(out, id.c_str());
        out += ",\"path\":";
        json::WriteString(out, entry.first);
        out += ",\"message\":";
        json::WriteString(out, entry.second);
        out += '}';
        PostEvent(std::move(out));
    }
}

void EmitFatal(const std::string& id, const std::wstring& message)
{
    std::string out = "{\"ev\":\"fatal\",\"id\":";
    json::WriteString(out, id.c_str());
    out += ",\"message\":";
    json::WriteString(out, message);
    out += '}';
    PostEvent(std::move(out));
}

// Runs the job to completion on a background thread and reports the outcome.
void RunJob(std::shared_ptr<Job> job, const std::string& id)
{
    const auto started = std::chrono::steady_clock::now();
    job->Plan();

    std::string planned = "{\"ev\":\"planned\",\"id\":";
    json::WriteString(planned, id.c_str());
    planned += ",\"files\":" + std::to_string(job->FilesTotal());
    planned += ",\"bytes\":" + std::to_string(job->BytesTotal());
    planned += ",\"items\":" + std::to_string(job->ItemCount());
    planned += ",\"dest\":";
    json::WriteString(planned, job->destination());
    planned += '}';
    PostEvent(std::move(planned));
    EmitItemErrors();

    (void)job->Run();
    EmitItemErrors();
    EmitStatus("progress", id);

    const auto elapsed =
        std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - started).count();
    std::string done = "{\"ev\":\"completed\",\"id\":";
    json::WriteString(done, id.c_str());
    done += ",\"ok\":";
    json::WriteBool(done, job->ErrorCount() == 0 && !job->IsCancelled());
    done += ",\"cancelled\":";
    json::WriteBool(done, job->IsCancelled());
    done += ",\"files\":" + std::to_string(job->FilesDone());
    done += ",\"totalFiles\":" + std::to_string(job->FilesTotal());
    done += ",\"bytes\":" + std::to_string(job->BytesDone());
    done += ",\"bytesTotal\":" + std::to_string(job->BytesTotal());
    done += ",\"copiedBytes\":" + std::to_string(job->BytesCopied());
    done += ",\"errors\":" + std::to_string(job->ErrorCount());
    done += ",\"skipped\":" + std::to_string(job->Skipped());
    done += ",\"elapsedMs\":" + std::to_string(elapsed);
    done += '}';

    // Latch first, then publish, then release the job to the command loop so a
    // concurrently running progress tick cannot post after "completed".
    job->MarkFinished();
    PostEvent(std::move(done));
    {
        std::lock_guard lock(g_job_mutex);
        g_job.reset();
    }
}

void StartJob(const std::vector<Field>& fields)
{
    const std::wstring id_wide = StringField(fields, "id");
    const std::string id = Text(id_wide);
    const std::wstring op_text = StringField(fields, "op");
    const std::wstring dest = StringField(fields, "dest");
    const std::wstring sources_text = StringField(fields, "sources");

    Op op = Op::Copy;
    if (Lower(Text(op_text)) == "move")
    {
        op = Op::Move;
    }
    else if (Lower(Text(op_text)) == "delete")
    {
        op = Op::Delete;
    }

    std::vector<Root> roots;
    std::wstring error;
    if (op == Op::Delete)
    {
        for (const auto& part : SplitList(sources_text))
        {
            roots.push_back(Root{part, false});
        }
        if (roots.empty())
        {
            error = L"no source specified";
        }
    }
    else
    {
        (void)ParseRoots(sources_text, roots, error);
    }

    if (error.empty() && op != Op::Delete && dest.empty())
    {
        error = L"no destination specified";
    }

    if (!error.empty())
    {
        EmitFatal(id, error);
        return;
    }

    Options options;
    options.workers = IntField(fields, "workers", 8);
    options.verify = BoolField(fields, "verify", false);
    options.preserve_times = BoolField(fields, "preserveTimes", true);
    options.preserve_attributes = BoolField(fields, "preserveAttributes", true);
    options.overwrite = BoolField(fields, "overwrite", true);
    options.recursive = BoolField(fields, "recursive", true);
    if (BoolField(fields, "flatten", false) || BoolField(fields, "plainNames", false))
    {
        options.workers = 1;
    }

    auto job = std::make_shared<Job>(id_wide, op, dest, std::move(roots), options);

    // Only one job runs at a time in v1: cancel and join the previous one.
    std::shared_ptr<Job> previous;
    std::thread previous_thread;
    {
        std::lock_guard lock(g_job_mutex);
        previous = g_job;
        if (g_job_thread.joinable())
        {
            previous_thread = std::move(g_job_thread);
        }
    }
    if (previous != nullptr)
    {
        previous->Cancel();
    }
    if (previous_thread.joinable())
    {
        previous_thread.join();
    }

    std::lock_guard lock(g_job_mutex);
    g_job = job;
    g_job_id = id;
    g_last_sample = std::chrono::steady_clock::now();
    g_job_op = Text(job->operation());
    g_job_dest = Text(dest);
    g_last_files_done = 0;
    g_last_bytes_done = 0;
    g_job_thread = std::thread(RunJob, job, id);
}

} // namespace

void PostEvent(std::string data)
{
    {
        std::lock_guard lock(g_events_mutex);
        if (g_events.size() > 20000)
        {
            // The client stopped reading; drop progress, keep the newest events.
            g_events.erase(g_events.begin(), g_events.begin() + 10000);
        }
        g_events.push_back(std::move(data));
    }
    Flush();
}

bool Flush()
{
    if (g_out == INVALID_HANDLE_VALUE)
    {
        return false;
    }
    std::deque<std::string> pending;
    {
        std::lock_guard lock(g_events_mutex);
        pending.swap(g_events);
    }
    if (pending.empty())
    {
        return true;
    }
    std::string payload;
    for (auto& line : pending)
    {
        payload += line;
        payload.push_back('\n');
    }
    std::lock_guard lock(g_out_mutex);
    return WriteAll(g_out, payload.data(), payload.size());
}

bool Attach(int argc, wchar_t** argv)
{
    for (int i = 1; i + 1 < argc; ++i)
    {
        const std::wstring_view arg = argv[i];
        const std::wstring_view value = argv[i + 1];
        if (arg == L"--in")
        {
            g_in = reinterpret_cast<HANDLE>(static_cast<size_t>(std::stoull(std::string(value.begin(), value.end()))));
            ++i;
        }
        else if (arg == L"--out")
        {
            g_out = reinterpret_cast<HANDLE>(static_cast<size_t>(std::stoull(std::string(value.begin(), value.end()))));
            ++i;
        }
    }
    return g_in != INVALID_HANDLE_VALUE && g_out != INVALID_HANDLE_VALUE;
}

bool HandleCommand(const std::string& line)
{
    std::vector<Field> fields;
    if (!ParseObject(line, fields))
    {
        PostEvent("{\"ev\":\"fatal\",\"message\":\"invalid json\"}");
        return true;
    }
    const std::wstring cmd = StringField(fields, "cmd");
    const std::string command = Text(cmd);

    if (command == "hello")
    {
        std::string out = "{\"ev\":\"ready\",\"version\":";
        json::WriteString(out, kEngineVersion);
        out += ",\"pid\":" + std::to_string(::GetCurrentProcessId());
        out += ",\"arch\":\"x64\"}";
        PostEvent(std::move(out));
        return true;
    }
    if (command == "enqueue")
    {
        StartJob(fields);
        return true;
    }
    if (command == "pause" || command == "resume")
    {
        const std::shared_ptr<Job> job = CurrentJob();
        if (job != nullptr)
        {
            const bool value = command == "pause" ? BoolField(fields, "value", true) : false;
            job->Pause(value);
            EmitStatus("progress", CurrentJobId());
        }
        return true;
    }
    if (command == "cancel")
    {
        const std::shared_ptr<Job> job = CurrentJob();
        if (job != nullptr)
        {
            job->Cancel();
        }
        return true;
    }
    if (command == "query")
    {
        EmitStatus("progress", CurrentJobId());
        return true;
    }
    if (command == "shutdown" || command == "quit")
    {
        std::shared_ptr<Job> job;
        std::thread thread;
        {
            std::lock_guard lock(g_job_mutex);
            job = g_job;
            if (g_job_thread.joinable())
            {
                thread = std::move(g_job_thread);
            }
        }
        // Keep the process alive until the job has stopped touching files.
        if (job != nullptr)
        {
            job->Cancel();
        }
        if (thread.joinable())
        {
            thread.join();
        }
        PostEvent("{\"ev\":\"bye\"}");
        g_quit.store(true);
        return false;
    }

    std::string out = "{\"ev\":\"fatal\",\"message\":";
    json::WriteString(out, ("unknown command: " + command).c_str());
    out += '}';
    PostEvent(std::move(out));
    return true;
}

int Run()
{
    Flush();
    std::string pending;
    char buffer[8192];
    auto last_tick = std::chrono::steady_clock::now();
    g_last_sample = last_tick;

    while (!g_quit.load())
    {
        EmitItemErrors();
        DWORD available = 0;
        const BOOL peek = ::PeekNamedPipe(g_in, nullptr, 0, nullptr, &available, nullptr);
        if (peek == FALSE)
        {
            break; // client closed the pipe
        }

        if (available > 0)
        {
            DWORD read = 0;
            if (!ReadPipe(g_in, buffer, static_cast<DWORD>(sizeof(buffer)), read) || read == 0)
            {
                break;
            }
            pending.append(buffer, read);
            size_t newline = 0;
            while ((newline = pending.find('\n')) != std::string::npos)
            {
                std::string line = pending.substr(0, newline);
                pending.erase(0, newline + 1);
                if (!line.empty() && line.back() == '\r')
                {
                    line.pop_back();
                }
                if (line.empty())
                {
                    continue;
                }
                if (!HandleCommand(line))
                {
                    Flush();
                    return 0;
                }
            }
            continue;
        }

        // No command yet: record a throughput sample and publish progress at
        // about 10 Hz, then wait briefly.
        const auto now = std::chrono::steady_clock::now();
        if (std::chrono::duration_cast<std::chrono::milliseconds>(now - last_tick).count() >= 100)
        {
            last_tick = now;
            const std::shared_ptr<Job> job = CurrentJob();
            if (job != nullptr)
            {
                const u64 files = job->FilesDone();
                const u64 bytes = job->BytesDone();
                // Deltas in raw units; the UI divides by the sample interval.
                job->AddPendingSample(files - g_last_files_done, bytes - g_last_bytes_done);
                // Only talk while something happens.
                if (files != g_last_files_done || bytes != g_last_bytes_done)
                {
                    g_last_files_done = files;
                    g_last_bytes_done = bytes;
                    EmitStatus("progress", CurrentJobId());
                }
            }
            if (!Flush())
            {
                break;
            }
        }
        ::Sleep(10);
    }

    Flush();
    return 0;
}

} // namespace fe
