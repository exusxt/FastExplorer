using System.Text.Json.Serialization;

namespace FastExplorer.Core.Engine;

/// <summary>
/// Command sent to the engine. One JSON object per line, UTF-8.
/// The contract lives in <c>src/FastExplorer.Engine.Native/src/server.cpp</c>.
/// </summary>
public sealed class EngineCommand
{
    [JsonPropertyName("cmd")]
    public required string Command { get; init; }

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }

    [JsonPropertyName("op")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Operation { get; init; }

    [JsonPropertyName("dest")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Destination { get; init; }

    /// <summary>Sources joined with '|'. A trailing "*" merges directory contents.</summary>
    [JsonPropertyName("sources")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sources { get; init; }

    [JsonPropertyName("workers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Workers { get; init; }

    [JsonPropertyName("verify")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Verify { get; init; }

    [JsonPropertyName("flatten")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Flatten { get; init; }

    [JsonPropertyName("plainNames")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PlainNames { get; init; }

    [JsonPropertyName("recursive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Recursive { get; init; }

    [JsonPropertyName("overwrite")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Overwrite { get; init; }

    [JsonPropertyName("preserveTimes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PreserveTimes { get; init; }

    [JsonPropertyName("preserveAttributes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PreserveAttributes { get; init; }

    [JsonPropertyName("value")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Value { get; init; }
}

/// <summary>Event emitted by the engine. Only the fields of the current event are set.</summary>
public sealed class EngineEvent
{
    [JsonPropertyName("ev")]
    public string? Event { get; init; }

    [JsonPropertyName("id")]
    public string? JobId { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }

    [JsonPropertyName("pid")]
    public int ProcessId { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("path")]
    public string? Path { get; init; }

    [JsonPropertyName("dest")]
    public string? Destination { get; init; }

    /// <summary>Planned file count (planned event).</summary>
    [JsonPropertyName("files")]
    public long Files { get; init; }

    [JsonPropertyName("filesDone")]
    public long FilesDone { get; init; }

    [JsonPropertyName("filesTotal")]
    public long FilesTotal { get; init; }

    [JsonPropertyName("totalFiles")]
    public long TotalFiles { get; init; }

    [JsonPropertyName("bytes")]
    public long Bytes { get; init; }

    [JsonPropertyName("bytesDone")]
    public long BytesDone { get; init; }

    [JsonPropertyName("bytesTotal")]
    public long BytesTotal { get; init; }

    [JsonPropertyName("copiedBytes")]
    public long CopiedBytes { get; init; }

    [JsonPropertyName("errors")]
    public long Errors { get; init; }

    [JsonPropertyName("skipped")]
    public long Skipped { get; init; }

    [JsonPropertyName("items")]
    public long Items { get; init; }

    [JsonPropertyName("elapsedMs")]
    public long ElapsedMs { get; init; }

    [JsonPropertyName("paused")]
    public bool Paused { get; init; }

    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("cancelled")]
    public bool Cancelled { get; init; }

    /// <summary>In-flight file names (progress events).</summary>
    [JsonPropertyName("names")]
    public List<string>? Names { get; init; }

    /// <summary>Throughput deltas since the previous progress line.</summary>
    [JsonPropertyName("samples")]
    public List<EngineSample>? Samples { get; init; }
}

/// <summary>One throughput sample: bytes and files moved since the last tick.</summary>
public sealed class EngineSample
{
    [JsonPropertyName("b")]
    public long Bytes { get; init; }

    [JsonPropertyName("f")]
    public long Files { get; init; }
}
