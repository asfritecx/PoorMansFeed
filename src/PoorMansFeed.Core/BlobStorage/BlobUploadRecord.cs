using System.Buffers;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace PoorMansFeed.Core.BlobStorage;

internal enum BlobContainerAccess
{
    Untested,
    Private,
    Public,
}

internal sealed record BlobUpload(string Sha256, DateTimeOffset UploadedUtc);

/// <summary>
/// The saved upload link's identity: its container URL, the SHA-256 of its sig, and its si when it names a policy.
/// </summary>
internal sealed record BlobCurrentLink(string Container, string SignatureHash, string? PolicyId);

/// <summary>
/// A container uploaded to: its tested access, the blobs uploaded by file key, and the AbuseIPDB blobs still to empty.
/// </summary>
internal sealed record BlobTarget(string Container, BlobContainerAccess Access, DateTimeOffset? AccessCheckedUtc,
                                  DateTimeOffset LastUsedUtc, IReadOnlyDictionary<string, BlobUpload> Blobs,
                                  IReadOnlyList<string> ToEmpty);

internal enum BlobRecordFailure
{
    None,
    Newer,
    StorageError,
}

internal interface IBlobUploadRecords
{
    BlobUploadRecord Read();

    /// <summary>
    /// Applied to the record as it is now, in one transaction; a change that gives the same record writes nothing.
    /// </summary>
    BlobRecordFailure Change(Func<BlobUploadRecord, BlobUploadRecord> change);
}

/// <summary>
/// What was uploaded where, kept in config.db as a cache. Immutable: each change gives a new record, or the same one
/// when nothing changes, and refuses anything <see cref="TryRead"/> would refuse.
/// </summary>
internal sealed class BlobUploadRecord
{
    internal const int FormatVersion = 1;
    internal const int MaxTargets = 8;
    internal const int MaxBlobsPerTarget = 4_096;
    internal const int MaxJsonBytes = 16 * 1024 * 1024;

    private const int MaxContainerLength = 2_048;
    private const int MaxPolicyIdLength = 2_048;
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private static readonly string[] RootProperties = ["version", "current", "targets"];
    private static readonly string[] CurrentProperties = ["container", "signatureHash", "policyId"];
    private static readonly string[] TargetProperties = ["container", "access", "accessChecked", "lastUsed", "blobs", "toEmpty"];
    private static readonly string[] BlobProperties = ["key", "sha256", "uploaded"];

    private readonly BlobTarget[] _targets;

    private BlobUploadRecord(BlobCurrentLink? current, BlobTarget[] targets, bool isNewer)
    {
        Current = current;
        _targets = targets;
        IsNewer = isNewer;
    }

    internal static BlobUploadRecord Empty { get; } = new(null, [], false);

    /// <summary>A value with a later version: kept as it is, and every change refused.</summary>
    internal static BlobUploadRecord Newer { get; } = new(null, [], true);

    internal bool IsNewer { get; }

    internal BlobCurrentLink? Current { get; }

    internal IReadOnlyList<BlobTarget> Targets => _targets.AsReadOnly();

    internal BlobTarget? Find(string container)
    {
        ArgumentNullException.ThrowIfNull(container);
        return Array.Find(_targets, target => string.Equals(target.Container, container, StringComparison.Ordinal));
    }

    internal BlobUploadRecord WithCurrent(BlobCurrentLink? current)
    {
        ThrowIfNewer();
        if (current is not null && !IsCurrentLink(current))
            throw new ArgumentException("The link's identity holds a value the record can't keep.", nameof(current));
        return Equals(current, Current) ? this : new BlobUploadRecord(current, _targets, false);
    }

    /// <summary>
    /// Replaces the target with the same container or adds it. Past the cap the least recently used target with nothing
    /// to empty goes, never the one given or the current link's; with none left to drop, the others keep only queues.
    /// </summary>
    internal BlobUploadRecord With(BlobTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ThrowIfNewer();
        if (Normalise(target) is not { } kept)
            throw new ArgumentException("The target holds a value the record can't keep.", nameof(target));

        var targets = _targets.Where(other => !string.Equals(other.Container, kept.Container, StringComparison.Ordinal)).ToList();
        targets.Add(kept);
        while (targets.Count > MaxTargets)
        {
            BlobTarget? oldest = targets
                .Where(other => IsDroppable(other, kept) && other.ToEmpty.Count == 0)
                .OrderBy(other => other.LastUsedUtc)
                .ThenBy(other => other.Container, StringComparer.Ordinal)
                .FirstOrDefault();
            if (oldest is null)
            {
                // A queue is the only memory of AbuseIPDB blobs that may be readable, so it is never dropped or
                // refused; only the uploads go, which costs a later upload of those files again
                var noBlobs = new ReadOnlyDictionary<string, BlobUpload>(
                    new Dictionary<string, BlobUpload>(StringComparer.Ordinal));
                targets = [.. targets.Select(other =>
                    IsDroppable(other, kept) ? other with { Blobs = noBlobs } : other)];
                break;
            }
            targets.Remove(oldest);
        }

        var record = new BlobUploadRecord(Current, Ordered(targets), false);
        if (record.LongestJson() > MaxJsonBytes && record.ToJson().Length > MaxJsonBytes)
            throw new ArgumentException("The target makes the record larger than it can be kept.", nameof(target));
        return record;
    }

    private bool IsDroppable(BlobTarget other, BlobTarget kept) =>
        !ReferenceEquals(other, kept) && !string.Equals(other.Container, Current?.Container, StringComparison.Ordinal);

    internal BlobUploadRecord Without(string container)
    {
        ArgumentNullException.ThrowIfNull(container);
        ThrowIfNewer();
        BlobTarget[] targets = [.. _targets.Where(target => !string.Equals(target.Container, container, StringComparison.Ordinal))];
        return targets.Length == _targets.Length ? this : new BlobUploadRecord(Current, targets, false);
    }

    internal byte[] ToJson()
    {
        ThrowIfNewer();
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber(RootProperties[0], FormatVersion);
            if (Current is { } current)
            {
                writer.WriteStartObject(RootProperties[1]);
                writer.WriteString(CurrentProperties[0], current.Container);
                writer.WriteString(CurrentProperties[1], current.SignatureHash);
                if (current.PolicyId is { } policyId)
                    writer.WriteString(CurrentProperties[2], policyId);
                else
                    writer.WriteNull(CurrentProperties[2]);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteNull(RootProperties[1]);
            }

            writer.WriteStartArray(RootProperties[2]);
            foreach (BlobTarget target in _targets)
                WriteTarget(writer, target);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteTarget(Utf8JsonWriter writer, BlobTarget target)
    {
        writer.WriteStartObject();
        writer.WriteString(TargetProperties[0], target.Container);
        writer.WriteString(TargetProperties[1], AccessName(target.Access));
        if (target.AccessCheckedUtc is { } checkedUtc)
            writer.WriteNumber(TargetProperties[2], checkedUtc.ToUnixTimeSeconds());
        else
            writer.WriteNull(TargetProperties[2]);
        writer.WriteNumber(TargetProperties[3], target.LastUsedUtc.ToUnixTimeSeconds());

        writer.WriteStartArray(TargetProperties[4]);
        foreach (KeyValuePair<string, BlobUpload> blob in target.Blobs.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            writer.WriteStartObject();
            writer.WriteString(BlobProperties[0], blob.Key);
            writer.WriteString(BlobProperties[1], blob.Value.Sha256);
            writer.WriteNumber(BlobProperties[2], blob.Value.UploadedUtc.ToUnixTimeSeconds());
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WriteStartArray(TargetProperties[5]);
        foreach (string key in target.ToEmpty)
            writer.WriteStringValue(key);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Null, with <paramref name="newer"/> set, for a later version, whose other properties aren't read at all;
    /// null for anything else this version wouldn't write.
    /// </summary>
    internal static BlobUploadRecord? TryRead(byte[] json, out bool newer)
    {
        ArgumentNullException.ThrowIfNull(json);
        newer = false;
        if (json.Length > MaxJsonBytes)
            return null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (!TryVersion(root, out int version))
                return null;
            if (version > FormatVersion)
            {
                newer = true;
                return null;
            }
            if (version < 1
                || !TryProperties(root, RootProperties, out JsonElement[] top)
                || !TryReadCurrent(top[1], out BlobCurrentLink? current)
                || top[2].ValueKind != JsonValueKind.Array)
                return null;

            var targets = new List<BlobTarget>();
            var containers = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement element in top[2].EnumerateArray())
            {
                if (TryReadTarget(element) is not { } target || !containers.Add(target.Container))
                    return null;
                targets.Add(target);
            }
            // Past the cap only targets that keep nothing but a queue, as With leaves them
            if (targets.Count > MaxTargets
                && targets.Count(target => target.Blobs.Count > 0 || target.ToEmpty.Count == 0) > MaxTargets)
                return null;
            return new BlobUploadRecord(current, Ordered(targets), false);
        }
        // A string that is valid JSON but not valid text (a lone surrogate escape, bad UTF-8) throws on reading it
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // The version alone first, because a later version may change every other property
    private static bool TryVersion(JsonElement root, out int version)
    {
        version = 0;
        if (root.ValueKind != JsonValueKind.Object)
            return false;
        int count = 0;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (!property.NameEquals(RootProperties[0]))
                continue;
            if (++count > 1 || property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out version))
                return false;
        }
        return count == 1;
    }

    private static bool TryReadCurrent(JsonElement element, out BlobCurrentLink? current)
    {
        current = null;
        if (element.ValueKind == JsonValueKind.Null)
            return true;
        if (!TryProperties(element, CurrentProperties, out JsonElement[] values)
            || values[0].ValueKind != JsonValueKind.String || values[1].ValueKind != JsonValueKind.String
            || values[2].ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            return false;

        var link = new BlobCurrentLink(values[0].GetString()!, values[1].GetString()!,
                                       values[2].ValueKind == JsonValueKind.Null ? null : values[2].GetString());
        if (!IsCurrentLink(link))
            return false;
        current = link;
        return true;
    }

    private static BlobTarget? TryReadTarget(JsonElement element)
    {
        if (!TryProperties(element, TargetProperties, out JsonElement[] values)
            || values[0].ValueKind != JsonValueKind.String
            || values[1].ValueKind != JsonValueKind.String || AccessOf(values[1].GetString()!) is not { } access
            || !TryTime(values[2], allowNull: true, out DateTimeOffset? checkedUtc)
            || !TryTime(values[3], allowNull: false, out DateTimeOffset? lastUsed)
            || values[4].ValueKind != JsonValueKind.Array || values[4].GetArrayLength() > MaxBlobsPerTarget
            || values[5].ValueKind != JsonValueKind.Array || values[5].GetArrayLength() > MaxBlobsPerTarget)
            return null;

        var blobs = new Dictionary<string, BlobUpload>(StringComparer.Ordinal);
        foreach (JsonElement blob in values[4].EnumerateArray())
        {
            if (!TryProperties(blob, BlobProperties, out JsonElement[] parts)
                || parts[0].ValueKind != JsonValueKind.String || parts[1].ValueKind != JsonValueKind.String
                || !TryTime(parts[2], allowNull: false, out DateTimeOffset? uploaded)
                || !blobs.TryAdd(parts[0].GetString()!, new BlobUpload(parts[1].GetString()!, uploaded!.Value)))
                return null;
        }

        var toEmpty = new List<string>();
        foreach (JsonElement key in values[5].EnumerateArray())
        {
            if (key.ValueKind != JsonValueKind.String)
                return null;
            toEmpty.Add(key.GetString()!);
        }

        return Normalise(new BlobTarget(values[0].GetString()!, access, checkedUtc, lastUsed!.Value, blobs, toEmpty));
    }

    private static bool TryTime(JsonElement element, bool allowNull, out DateTimeOffset? time)
    {
        time = null;
        if (element.ValueKind == JsonValueKind.Null)
            return allowNull;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out long seconds) || seconds < 0 || seconds > MaxUnixSeconds)
            return false;
        time = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    // A copy the caller can't change, in whole UTC seconds and written order; null for anything TryRead refuses
    private static BlobTarget? Normalise(BlobTarget target)
    {
        if (!IsContainer(target.Container) || !Enum.IsDefined(target.Access)
            || target.Blobs is not { Count: <= MaxBlobsPerTarget } blobs
            || target.ToEmpty is not { Count: <= MaxBlobsPerTarget } toEmpty)
            return null;
        if (!TryWholeSeconds(target.LastUsedUtc, out DateTimeOffset lastUsed))
            return null;
        DateTimeOffset? checkedUtc = null;
        if (target.AccessCheckedUtc is { } checkedTime)
        {
            if (!TryWholeSeconds(checkedTime, out DateTimeOffset whole))
                return null;
            checkedUtc = whole;
        }

        var keptBlobs = new SortedDictionary<string, BlobUpload>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, BlobUpload> blob in blobs)
        {
            if (!SavedFeedWriteProof.IsFileKey(blob.Key) || blob.Value is not { } upload
                || !SavedFeedWriteProof.IsHash(upload.Sha256) || !TryWholeSeconds(upload.UploadedUtc, out DateTimeOffset uploaded)
                || !keptBlobs.TryAdd(blob.Key, new BlobUpload(upload.Sha256, uploaded)))
                return null;
        }

        var keptKeys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string key in toEmpty)
        {
            if (!SavedFeedWriteProof.IsFileKey(key) || !keptKeys.Add(key))
                return null;
        }

        return new BlobTarget(target.Container, target.Access, checkedUtc, lastUsed,
                              new ReadOnlyDictionary<string, BlobUpload>(keptBlobs), keptKeys.ToArray().AsReadOnly());
    }

    private static bool TryWholeSeconds(DateTimeOffset time, out DateTimeOffset whole)
    {
        long seconds = time.ToUnixTimeSeconds();
        whole = seconds < 0 ? default : DateTimeOffset.FromUnixTimeSeconds(seconds);
        return seconds >= 0;
    }

    // Every character counted as a six-byte escape, so only a record near the limit is written out to measure it
    private long LongestJson()
    {
        const int Escaped = 6, Fixed = 256;
        long bytes = Fixed + ((Current?.Container.Length ?? 0) + (Current?.PolicyId?.Length ?? 0) + 64L) * Escaped;
        foreach (BlobTarget target in _targets)
        {
            bytes += Fixed + (long)target.Container.Length * Escaped;
            bytes += target.Blobs.Sum(blob => Fixed + (blob.Key.Length + 64L) * Escaped);
            bytes += target.ToEmpty.Sum(key => 3 + (long)key.Length * Escaped);
        }
        return bytes;
    }

    private static BlobTarget[] Ordered(IEnumerable<BlobTarget> targets) =>
        [.. targets.OrderBy(target => target.Container, StringComparer.Ordinal)];

    private static bool IsCurrentLink(BlobCurrentLink link) =>
        IsContainer(link.Container) && SavedFeedWriteProof.IsHash(link.SignatureHash)
        && (link.PolicyId is null || (link.PolicyId.Length is >= 1 and <= MaxPolicyIdLength && IsWellFormed(link.PolicyId)));

    // As phase 1's container link writes it: absolute http or https, no query or fragment, already in Uri's own form
    private static bool IsContainer(string? text) =>
        text is { Length: >= 1 and <= MaxContainerLength }
        && text.IndexOfAny(['?', '#']) < 0
        && Uri.TryCreate(text, UriKind.Absolute, out Uri? uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && string.Equals(uri.AbsoluteUri, text, StringComparison.Ordinal);

    // JSON can't carry a lone surrogate, so one would make the written record unreadable
    private static bool IsWellFormed(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i++;
            else if (char.IsSurrogate(text[i]))
                return false;
        }
        return true;
    }

    private static string AccessName(BlobContainerAccess access) => access switch
    {
        BlobContainerAccess.Untested => "untested",
        BlobContainerAccess.Private => "private",
        BlobContainerAccess.Public => "public",
        _ => throw new ArgumentOutOfRangeException(nameof(access)),
    };

    private static BlobContainerAccess? AccessOf(string text) => text switch
    {
        "untested" => BlobContainerAccess.Untested,
        "private" => BlobContainerAccess.Private,
        "public" => BlobContainerAccess.Public,
        _ => null,
    };

    private void ThrowIfNewer()
    {
        if (IsNewer)
            throw new InvalidOperationException("A record from a later version can't be changed or written.");
    }

    // Counted, not looked up, because JsonDocument keeps a repeated property and a lookup would see only one of them
    private static bool TryProperties(JsonElement element, string[] names, out JsonElement[] values)
    {
        values = new JsonElement[names.Length];
        if (element.ValueKind != JsonValueKind.Object)
            return false;

        var found = new bool[names.Length];
        int count = 0;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            int index = Array.FindIndex(names, property.NameEquals);
            if (index < 0 || found[index])
                return false;
            found[index] = true;
            values[index] = property.Value;
            count++;
        }
        return count == names.Length;
    }
}
