using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace EasyModels.Services;

public sealed record DownloadProgress(long BytesDownloaded, long TotalBytes, double BytesPerSecond, string Phase)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)BytesDownloaded / TotalBytes, 0, 1) : 0;
}

public sealed record DownloadResult(bool Success, string? FilePath, string? Error, bool Cancelled = false);

/// <summary>
/// Resumable HTTP downloader with progress, cancellation, disk-space check, exact size verification,
/// and SHA-256 verification (PLAN step 14).
/// </summary>
public static class ModelDownloader
{
    /// <summary>
    /// The local path for a Hugging Face file: models folder\publisher\repository\path in the repository. Two
    /// publishers often use the same repository and file names, so the publisher has to be part of the path.
    /// </summary>
    public static string DestinationPath(string modelsFolder, string repoId, string hfFilePath)
    {
        var parts = $"{repoId}/{hfFilePath}".Split('/', StringSplitOptions.RemoveEmptyEntries).Select(SanitizeName);
        return Path.Combine([modelsFolder, .. parts]);
    }

    /// <summary>Returns free bytes on the drive containing <paramref name="folder"/>, or null if unknown.</summary>
    public static long? GetFreeDiskSpace(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception) { return null; }
    }

    public static long PartialDownloadBytes(string destinationPath)
    {
        var part = destinationPath + ".part";
        return File.Exists(part) ? new FileInfo(part).Length : 0;
    }

    /// <summary>
    /// Downloads <paramref name="url"/> into <paramref name="destinationPath"/> using a .part file so interrupted
    /// or cancelled transfers resume cleanly. Checks exact byte size and SHA-256 before moving into place.
    /// </summary>
    public static async Task<DownloadResult> DownloadAsync(
        string url,
        string destinationPath,
        long expectedSize,
        string? expectedSha256,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default,
        HttpClient? httpClient = null)
    {
        var ownsClient = httpClient is null;
        var http = httpClient ?? CreateClient();
        var partPath = destinationPath + ".part";

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

            long existing = 0;
            if (File.Exists(partPath))
            {
                existing = new FileInfo(partPath).Length;
                if (expectedSize > 0 && existing > expectedSize)
                {
                    File.Delete(partPath);
                    existing = 0;
                }
            }

            if (expectedSize <= 0 || existing < expectedSize)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

                using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (res.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
                {
                    // File on server may already match or have changed; restart cleanly.
                    File.Delete(partPath);
                    existing = 0;
                    using var retry = new HttpRequestMessage(HttpMethod.Get, url);
                    using var res2 = await http.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, ct);
                    res2.EnsureSuccessStatusCode();
                    await StreamToPartAsync(res2, partPath, 0, expectedSize, progress, ct);
                }
                else
                {
                    res.EnsureSuccessStatusCode();
                    var resuming = existing > 0 && res.StatusCode == HttpStatusCode.PartialContent;
                    var startOffset = resuming ? existing : 0;
                    await StreamToPartAsync(res, partPath, startOffset, expectedSize, progress, ct);
                }
            }

            var finalLen = new FileInfo(partPath).Length;
            if (expectedSize > 0 && finalLen != expectedSize)
            {
                return new(false, null, $"Size mismatch: downloaded {ScannedModel.FormatBytes(finalLen)}, expected {ScannedModel.FormatBytes(expectedSize)}.");
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                progress?.Report(new DownloadProgress(finalLen, expectedSize > 0 ? expectedSize : finalLen, 0, "Verifying SHA-256…"));
                var actualSha = await ComputeSha256Async(partPath, ct);
                if (!string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(partPath); } catch (Exception) { }
                    return new(false, null, $"SHA-256 check failed (got {actualSha[..12]}…, expected {expectedSha256.Trim()[..Math.Min(12, expectedSha256.Trim().Length)]}…). Partial file removed.");
                }
            }

            File.Move(partPath, destinationPath, overwrite: true);
            progress?.Report(new DownloadProgress(finalLen, finalLen, 0, "Done"));
            return new(true, destinationPath, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Keep .part so the user can resume later!
            var partial = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            progress?.Report(new DownloadProgress(partial, expectedSize, 0, "Cancelled (partial file kept for resume)"));
            return new(false, null, "Download cancelled. Partial file kept so you can resume later.", Cancelled: true);
        }
        catch (Exception ex)
        {
            return new(false, null, "Download failed: " + ex.Message);
        }
        finally
        {
            if (ownsClient) http.Dispose();
        }
    }

    /// <summary>
    /// Downloads every part of a model, one after the other, with progress over the whole model. Parts that are
    /// already complete are skipped, so an interrupted download continues where it stopped.
    /// </summary>
    public static async Task<DownloadResult> DownloadModelAsync(
        HfFile file, string modelsFolder, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default,
        HttpClient? httpClient = null)
    {
        long before = 0;
        foreach (var part in file.Parts)
        {
            var dest = DestinationPath(modelsFolder, file.RepoId, part.Path);
            if (!IsComplete(dest, part.SizeBytes))
            {
                var offset = before;
                var partProgress = progress is null ? null : new Relay(p => progress.Report(
                    p with { BytesDownloaded = offset + p.BytesDownloaded, TotalBytes = file.SizeBytes }));
                var r = await DownloadAsync(part.DownloadUrl, dest, part.SizeBytes, part.Sha256, partProgress, ct, httpClient);
                if (!r.Success) return r;
            }
            before += part.SizeBytes;
        }
        return new(true, DestinationPath(modelsFolder, file.RepoId, file.Path), null);
    }

    /// <summary>Bytes of the model already on disk: complete parts plus the interrupted one.</summary>
    public static long BytesOnDisk(HfFile file, string modelsFolder) => file.Parts.Sum(part =>
    {
        var dest = DestinationPath(modelsFolder, file.RepoId, part.Path);
        return IsComplete(dest, part.SizeBytes) ? part.SizeBytes : PartialDownloadBytes(dest);
    });

    public static bool IsDownloaded(HfFile file, string modelsFolder) =>
        file.Parts.All(part => IsComplete(DestinationPath(modelsFolder, file.RepoId, part.Path), part.SizeBytes));

    static bool IsComplete(string path, long expectedSize) =>
        File.Exists(path) && (expectedSize <= 0 || new FileInfo(path).Length == expectedSize);

    sealed class Relay(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }

    static async Task StreamToPartAsync(
        HttpResponseMessage res, string partPath, long startOffset, long expectedSize,
        IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        var total = expectedSize > 0
            ? expectedSize
            : res.Content.Headers.ContentLength is { } cl ? startOffset + cl : 0;

        var mode = startOffset > 0 ? FileMode.Append : FileMode.Create;
        await using var src = await res.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(partPath, mode, FileAccess.Write, FileShare.Read, 1 << 17, useAsync: true);

        var buf = new byte[128 * 1024];
        long downloaded = startOffset;
        long sessionBytes = 0;
        var sw = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;

        progress?.Report(new DownloadProgress(downloaded, total, 0, startOffset > 0 ? "Resuming…" : "Downloading…"));

        int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            downloaded += n;
            sessionBytes += n;
            if (sw.Elapsed - lastReport >= TimeSpan.FromMilliseconds(200))
            {
                var bps = sw.Elapsed.TotalSeconds > 0.05 ? sessionBytes / sw.Elapsed.TotalSeconds : 0;
                progress?.Report(new DownloadProgress(downloaded, total, bps, "Downloading…"));
                lastReport = sw.Elapsed;
            }
        }
        await dst.FlushAsync(ct);
        var finalBps = sw.Elapsed.TotalSeconds > 0.05 ? sessionBytes / sw.Elapsed.TotalSeconds : 0;
        progress?.Report(new DownloadProgress(downloaded, total, finalBps, "Downloading…"));
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct = default)
    {
        using var sha = SHA256.Create();
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 17, useAsync: true);
        var hash = await sha.ComputeHashAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("EZLocal/0.1");
        return c;
    }

    static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = string.Concat(name.Select(ch => invalid.Contains(ch) ? '_' : ch)).Trim().TrimEnd('.');
        return safe.Length == 0 ? "_" : safe; // "." and ".." must not climb out of the models folder
    }
}
