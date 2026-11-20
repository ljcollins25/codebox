using System.Text.Json;
using Azure.Storage.Blobs.Models;

namespace Nexis.Azure.Utilities;

/// <summary>Why a blob is or is not a candidate for ghosting.</summary>
public enum GhostCandidate
{
    /// <summary>Normal: the usual dehydrate rules apply.</summary>
    Consider,
    /// <summary>Under an ignored prefix of .ghostignore.json: never newly ghosted.</summary>
    Ignored,
    /// <summary>Append or page blob: cannot be ghosted.</summary>
    NotBlock,
    /// <summary>The .ghostignore.json file itself.</summary>
    IgnoreFile,
}

/// <summary>A .ghostignore.json that cannot be trusted (bad JSON, bad shape or newer version): the pass must not ghost anything.</summary>
public sealed class GhostIgnoreException(string message) : Exception(message);

/// <summary>
/// Rules from `.ghostignore.json` at the scan root. Version 1: { "version": 1, "ignore": { "prefixes": ["jobs/"] } }.
/// Unknown fields are ignored. Pure code: no storage access.
/// </summary>
public sealed class GhostIgnoreRules(IReadOnlyList<string> prefixes)
{
    public const string FileName = ".ghostignore.json";

    public const int SupportedVersion = 1;

    public static readonly GhostIgnoreRules None = new([]);

    public IReadOnlyList<string> Prefixes { get; } = prefixes;

    /// <summary>Set when the file could not be trusted or read: nothing new may be ghosted in this pass (existing ghosts are still kept alive).</summary>
    public string? Error { get; private init; }

    public static GhostIgnoreRules Untrusted(string error) => new([]) { Error = error };

    /// <summary>Rules for file content as read: null = no file (nothing ignored); content that cannot be trusted gives <see cref="Untrusted"/>.</summary>
    public static GhostIgnoreRules FromContent(string? content)
    {
        if (content == null) return None;
        try { return Parse(content); }
        catch (GhostIgnoreException e) { return Untrusted(e.Message); }
    }

    /// <summary>
    /// True when a blob must be left alone by the ghosting pass. With a trusted file, an existing ghost under an ignored prefix keeps
    /// today's handling (dehydrate does nothing to a ghost unless it is dirty; a transitioning blob finishes its ghosting instead of sitting there). With an untrusted file nothing is ghosted at all, a dirty
    /// ghost's re-ghost included; keepalive is a separate command and keeps the ghosts alive.
    /// </summary>
    public bool LeaveAlone(GhostCandidate candidate, bool isGhostOrTransitioning) => candidate == GhostCandidate.Ignored && (Error != null || !isGhostOrTransitioning);

    /// <summary>
    /// The snapshot a blob's tags reference, or null. It must be retained for EVERY listed blob, whatever the pass decides to do with it
    /// (ignored, not-block, untrusted file): a transitioning blob's content lives only in its snapshot.
    /// </summary>
    public static string? SnapshotToRetain(IReadOnlyDictionary<string, string> tags)
        => tags.TryGetValue(Strings.snapshot, out var id) && !string.IsNullOrEmpty(id) ? id : null;

    /// <summary>Blob name of the ignore file for a scan prefix (null or "" = container top).</summary>
    public static string FileBlobName(string? scanPrefix) => (scanPrefix ?? "") + FileName;

    /// <summary>Parses file content. Throws <see cref="GhostIgnoreException"/> (never a JSON exception) when it must not be used.</summary>
    public static GhostIgnoreRules Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new GhostIgnoreException($"{FileName}: top level is not an object");
            if (!root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version))
                throw new GhostIgnoreException($"{FileName}: missing or invalid \"version\"");
            if (version > SupportedVersion)
                throw new GhostIgnoreException($"{FileName}: version {version} is newer than supported version {SupportedVersion}");
            if (version < 1) throw new GhostIgnoreException($"{FileName}: invalid version {version}");

            var prefixes = new List<string>();
            if (root.TryGetProperty("ignore", out var ignore) && ignore.ValueKind != JsonValueKind.Null)
            {
                if (ignore.ValueKind != JsonValueKind.Object) throw new GhostIgnoreException($"{FileName}: \"ignore\" is not an object");
                if (ignore.TryGetProperty("prefixes", out var p) && p.ValueKind != JsonValueKind.Null)
                {
                    if (p.ValueKind != JsonValueKind.Array) throw new GhostIgnoreException($"{FileName}: \"ignore.prefixes\" is not an array");
                    foreach (var e in p.EnumerateArray())
                    {
                        if (e.ValueKind != JsonValueKind.String) throw new GhostIgnoreException($"{FileName}: \"ignore.prefixes\" must contain only strings");
                        prefixes.Add(e.GetString()!);
                    }
                }
            }

            return new GhostIgnoreRules(prefixes);
        }
        catch (JsonException)
        {
            throw new GhostIgnoreException($"{FileName}: not valid JSON");
        }
    }

    /// <summary>Decides whether a listed blob is a ghosting candidate. Prefix match is ordinal on the name relative to the scan root.</summary>
    public GhostCandidate Classify(string blobName, BlobType? blobType, string? scanPrefix)
    {
        scanPrefix ??= "";
        if (string.Equals(blobName, FileBlobName(scanPrefix), StringComparison.Ordinal)) return GhostCandidate.IgnoreFile;
        if (blobType != BlobType.Block) return GhostCandidate.NotBlock;
        if (!blobName.StartsWith(scanPrefix, StringComparison.Ordinal)) return GhostCandidate.Consider; // outside the scan root
        if (Error != null) return GhostCandidate.Ignored; // untrusted file: ghost nothing new
        var relative = blobName.Substring(scanPrefix.Length);
        foreach (var p in Prefixes)
        {
            if (relative.StartsWith(p, StringComparison.Ordinal)) return GhostCandidate.Ignored;
        }

        return GhostCandidate.Consider;
    }
}
