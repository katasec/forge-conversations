using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ForgeMission.Conversations.Contracts;

public sealed record MissionProducedFile(string RelativePath, MissionContentReference Content,
    string ProducingStepKey, int ProducingAttempt);

/// <summary>Inert output manifest grammar and bounds. Canonical adoption belongs to the Host.</summary>
public static class MissionProducedFiles
{
    public const int MaxManifestBytes = 32 * 1024;
    public const int MaxFiles = 32;
    public const int MaxPathBytes = 256;
    public const int MaxStepKeyBytes = 256;
    public const int MaxFilenameBytes = 128;

    public static MissionProducedFile[] Parse(Guid runId, string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxManifestBytes)
            throw new ArgumentException("Produced-file manifest exceeds 32 KiB.", nameof(json));
        var files = JsonSerializer.Deserialize(json, ConversationContractsJsonContext.Default.MissionProducedFileArray)
            ?? throw new ArgumentException("Produced-file manifest must be an array.", nameof(json));
        if (files.Length > MaxFiles)
            throw new ArgumentException("Produced-file manifest exceeds 32 files.", nameof(json));
        ValidateEntries(runId, files);
        return files;
    }

    /// <summary>The existing output path grammar, shared by artifact intake and manifests.</summary>
    public static string? OutputPathSlot(string? path)
    {
        if (path is null || Encoding.UTF8.GetByteCount(path) > MaxPathBytes) return null;
        var parts = path.Split('/');
        if (parts.Length != 4 || parts[0] != "outputs" || !IsSha256(parts[1]) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) ||
            attempt <= 0 || parts[2] != attempt.ToString(CultureInfo.InvariantCulture) || !ValidFilename(parts[3]))
            return null;
        return "output/" + string.Join('/', parts.Skip(1));
    }

    private static void ValidateEntries(Guid runId, MissionProducedFile[] files)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var identities = new HashSet<Guid>();
        long bytes = 0;
        foreach (var file in files)
        {
            if (file is null || !ValidEntry(runId, file) || !paths.Add(file.RelativePath) || !identities.Add(file.Content.ContentId))
                throw new ArgumentException("Produced-file manifest contains an invalid or duplicate entry.", nameof(files));
            bytes += file.Content.ByteLength;
        }
        if (bytes > MissionContentLimits.MaxContentBytes)
            throw new ArgumentException("Produced files exceed 100 MiB.", nameof(files));
    }

    /// <summary>Validates a file's descriptor and identity under its producing step and attempt.</summary>
    public static bool ValidEntry(Guid runId, MissionProducedFile file)
    {
        var slot = OutputPathSlot(file.RelativePath);
        if (runId == Guid.Empty || slot is null || string.IsNullOrEmpty(file.ProducingStepKey) ||
            Encoding.UTF8.GetByteCount(file.ProducingStepKey) > MaxStepKeyBytes || file.ProducingAttempt <= 0 ||
            !ValidContent(file.Content)) return false;
        var hash = ConversationBodies.Sha256Hex(Encoding.UTF8.GetBytes(file.ProducingStepKey));
        var prefix = $"output/{hash}/{file.ProducingAttempt.ToString(CultureInfo.InvariantCulture)}/";
        return slot.StartsWith(prefix, StringComparison.Ordinal) &&
            file.Content.ContentId == ConversationDeterministicIds.Body(runId, "mission-content/" + slot);
    }

    private static bool ValidContent(MissionContentReference? content) =>
        content is { Kind: MissionContentKind.Output, ContentId: var id, ByteLength: >= 0 and <= MissionContentLimits.MaxContentBytes } &&
        id != Guid.Empty && IsSha256(content.Sha256) && !string.IsNullOrWhiteSpace(content.ContentType) &&
        !content.ContentType.Contains('\r') && !content.ContentType.Contains('\n') && MediaTypeHeaderValue.TryParse(content.ContentType, out _);

    private static bool ValidFilename(string name) =>
        name is not ("" or "." or "..") && Encoding.UTF8.GetByteCount(name) <= MaxFilenameBytes &&
        !name.Any(c => c is '\\' or ':' || char.IsControl(c));

    private static bool IsSha256(string? hash) =>
        hash is { Length: 64 } && hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
