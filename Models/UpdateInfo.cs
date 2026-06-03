using System.Text.Json.Serialization;

namespace TubaWinUi3.Models;

public sealed class UpdateInfo
{
    public required string Version { get; init; }
    public required string HtmlUrl { get; init; }
    public string? Body { get; init; }
    public required DateTimeOffset PublishedAt { get; init; }
    public required List<UpdateAsset> Assets { get; init; }
    public bool IsPrerelease { get; init; }
    public UpdateManifest? Manifest { get; init; }
    public UpdatePlan? Plan { get; init; }
}

public sealed class UpdateAsset
{
    public required string Name { get; init; }
    public required string BrowserDownloadUrl { get; init; }
    public string? OriginalDownloadUrl { get; init; }
    public long Size { get; init; }
    public string? ContentType { get; init; }
}

public sealed class UpdateManifest
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("architecture")]
    public required string Architecture { get; init; }

    [JsonPropertyName("releasedAt")]
    public DateTimeOffset? ReleasedAt { get; init; }

    [JsonPropertyName("minimumVersion")]
    public string? MinimumVersion { get; init; }

    [JsonPropertyName("files")]
    public List<UpdateManifestFile> Files { get; init; } = [];

    [JsonPropertyName("delete")]
    public List<string> Delete { get; init; } = [];
}

public sealed class UpdateManifestFile
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("url")]
    public string? Url { get; init; }

    [JsonPropertyName("originalUrl")]
    public string? OriginalUrl { get; init; }

    [JsonPropertyName("assetName")]
    public string? AssetName { get; init; }
}

public sealed class UpdatePlan
{
    public required string Version { get; init; }
    public required string Architecture { get; init; }
    public required string AppRoot { get; init; }
    public required UpdateMode Mode { get; init; }
    public required List<UpdateFileChange> Changes { get; init; }
    public List<UpdateDeleteChange> Deletes { get; init; } = [];

    public IReadOnlyList<UpdateFileChange> DownloadChanges => Changes.Where(c => c.RequiresDownload).ToList();
    public int ChangedFileCount => Changes.Count(c => c.RequiresDownload) + Deletes.Count;
    public long DownloadBytes => Changes.Where(c => c.RequiresDownload).Sum(c => Math.Max(c.Size, 0));
    public bool HasIncrementalPayload => Changes.Any(c => c.RequiresDownload && !string.IsNullOrWhiteSpace(c.DownloadUrl));
}

public sealed class UpdateFileChange
{
    public required UpdateFileChangeKind Kind { get; init; }
    public required string Path { get; init; }
    public required string TargetPath { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public string? AssetName { get; init; }
    public string? DownloadUrl { get; init; }
    public string? OriginalDownloadUrl { get; init; }
    public bool RequiresDownload => Kind is UpdateFileChangeKind.Added or UpdateFileChangeKind.Modified;
}

public sealed class UpdateDeleteChange
{
    public required string Path { get; init; }
    public required string TargetPath { get; init; }
    public bool ExistsLocally { get; init; }
}

public enum UpdateFileChangeKind
{
    Added,
    Modified,
    Unchanged
}

public enum UpdateMode
{
    Incremental,
    FullPackage
}

public sealed class UpdateDownloadResult
{
    public required UpdateMode Mode { get; init; }
    public required string Path { get; init; }
    public required string Version { get; init; }
    public int ChangedFiles { get; init; }
    public long DownloadedBytes { get; init; }
}

public sealed class ProxySpeedResult
{
    public required string Name { get; init; }
    public required string BaseUrl { get; init; }
    public required double LatencyMs { get; init; }
    public required double SpeedMbps { get; init; }
    public bool IsAvailable { get; init; }
    public string? Error { get; init; }
}

public sealed class DownloadProgress
{
    public required long BytesReceived { get; init; }
    public required long TotalBytes { get; init; }
    public required double Percentage { get; init; }
    public required double SpeedMbps { get; init; }
    public required TimeSpan Elapsed { get; init; }
    public required TimeSpan? EstimatedRemaining { get; init; }
    public string? CurrentFile { get; init; }
}

public enum UpdateState
{
    Checking,
    UpdateAvailable,
    NoUpdate,
    TestingProxies,
    Downloading,
    ReadyToInstall,
    Error
}
