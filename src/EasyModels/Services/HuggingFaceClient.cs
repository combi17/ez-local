using System.Net.Http.Headers;
using System.Text.Json;

namespace EasyModels.Services;

/// <summary>One Hugging Face model repository returned by GGUF search (PLAN step 14).</summary>
public sealed record HfRepo(string Id, long Downloads, int Likes, DateTimeOffset? LastModified);

/// <summary>One file on Hugging Face.</summary>
public sealed record HfPart(string Path, long SizeBytes, string? Sha256, string DownloadUrl);

/// <summary>
/// One downloadable GGUF model in a Hugging Face repository. A large model can be split into several files
/// ("-00001-of-00003.gguf"); then the size is the whole model's, and the path and URL are the first part's.
/// </summary>
public sealed record HfFile(string RepoId, IReadOnlyList<HfPart> Parts)
{
    public string Path => Parts[0].Path;
    public string DownloadUrl => Parts[0].DownloadUrl;
    public long SizeBytes { get; } = Parts.Sum(p => p.SizeBytes);
    public bool HasSha256 => Parts.All(p => !string.IsNullOrWhiteSpace(p.Sha256));
    public string FileName
    {
        get
        {
            var name = System.IO.Path.GetFileName(Path);
            return Parts.Count == 1 || ModelScanner.ParseShard(name) is not { } s ? name : $"{s.Stem}.gguf ({Parts.Count} parts)";
        }
    }
    public string SizeText => ScannedModel.FormatBytes(SizeBytes);
}

/// <summary>
/// Queries Hugging Face's public REST API for GGUF models, lists quantised files with size and SHA-256,
/// and reads remote GGUF headers over HTTP Range requests (PLAN step 14).
/// </summary>
public sealed class HuggingFaceClient : IDisposable
{
    public const string DefaultBaseUrl = "https://huggingface.co";

    readonly HttpClient _http;
    readonly bool _ownsHttp;
    readonly string _baseUrl;

    public HuggingFaceClient(HttpClient? http = null, string baseUrl = DefaultBaseUrl)
    {
        _baseUrl = baseUrl.TrimEnd('/');
        if (http is not null)
        {
            _http = http;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("EZLocal/0.1");
            _ownsHttp = true;
        }
    }

    /// <summary>Searches Hugging Face for GGUF repositories, ordered by downloads.</summary>
    public async Task<List<HfRepo>> SearchGgufAsync(string query, int limit = 25, CancellationToken ct = default)
    {
        var q = Uri.EscapeDataString((query ?? "").Trim());
        var url = $"{_baseUrl}/api/models?filter=gguf&sort=downloads&direction=-1&limit={limit}" + (q.Length > 0 ? $"&search={q}" : "");
        using var res = await _http.GetAsync(url, ct);
        res.EnsureSuccessStatusCode();
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var list = new List<HfRepo>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var id = el.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;
            var downloads = el.TryGetProperty("downloads", out var dl) && dl.ValueKind == JsonValueKind.Number ? dl.GetInt64() : 0;
            var likes = el.TryGetProperty("likes", out var lk) && lk.ValueKind == JsonValueKind.Number ? lk.GetInt32() : 0;
            DateTimeOffset? modified = el.TryGetProperty("lastModified", out var lm) && lm.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(lm.GetString(), out var dt) ? dt : null;
            list.Add(new HfRepo(id, downloads, likes, modified));
        }
        return list;
    }

    /// <summary>Lists the GGUF models (skipping mmproj) in a repository, with byte size and LFS SHA-256.</summary>
    public async Task<List<HfFile>> ListGgufFilesAsync(string repoId, CancellationToken ct = default)
    {
        var encodedRepo = EncodePath(repoId);
        var url = $"{_baseUrl}/api/models/{encodedRepo}/tree/main?recursive=true";
        using var res = await _http.GetAsync(url, ct);
        res.EnsureSuccessStatusCode();
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var files = new List<HfPart>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var type = el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "";
            if (!string.Equals(type, "file", StringComparison.OrdinalIgnoreCase)) continue;
            var path = el.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
            if (ModelScanner.IsMmproj(System.IO.Path.GetFileName(path))) continue;

            long size = el.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
            string? sha256 = null;
            if (el.TryGetProperty("lfs", out var lfs) && lfs.ValueKind == JsonValueKind.Object)
            {
                if (lfs.TryGetProperty("size", out var ls) && ls.ValueKind == JsonValueKind.Number && ls.GetInt64() > 0)
                    size = ls.GetInt64();
                if (lfs.TryGetProperty("oid", out var oid) && oid.ValueKind == JsonValueKind.String)
                    sha256 = oid.GetString();
            }

            var downloadUrl = $"{_baseUrl}/{encodedRepo}/resolve/main/{EncodePath(path)}";
            files.Add(new HfPart(path, size, sha256, downloadUrl));
        }

        return Group(repoId, files).OrderBy(f => f.SizeBytes).ToList();
    }

    /// <summary>Joins the parts of split models. A set with a part missing is left out: it could not be loaded.</summary>
    public static IEnumerable<HfFile> Group(string repoId, IEnumerable<HfPart> files)
    {
        foreach (var g in files.GroupBy(f => ModelScanner.ParseShard(f.Path) is { } s ? $"{s.Stem}/{s.Count}" : f.Path))
        {
            var parts = g.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
            if (ModelScanner.ParseShard(parts[0].Path) is { } first && parts.Count != first.Count) continue;
            yield return new HfFile(repoId, parts);
        }
    }

    /// <summary>
    /// Reads a remote GGUF file's header using HTTP Range requests (tries 64 KB first, then 2 MB if architecture
    /// keys were preceded by a large field). Returns null if the server does not support Range or header fails.
    /// </summary>
    public async Task<GgufReader.Info?> TryReadRemoteGgufHeaderAsync(string downloadUrl, long totalFileBytes, CancellationToken ct = default)
    {
        foreach (var bytesToFetch in new[] { 65536, 2 * 1024 * 1024 })
        {
            try
            {
                var end = totalFileBytes > 0 ? Math.Min(totalFileBytes - 1, bytesToFetch - 1) : bytesToFetch - 1;
                using var req = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
                req.Headers.Range = new RangeHeaderValue(0, end);
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (res.StatusCode != System.Net.HttpStatusCode.PartialContent && !res.IsSuccessStatusCode)
                    return null;
                // If the server ignored Range and started sending a huge full file, bail out cleanly!
                if (res.StatusCode == System.Net.HttpStatusCode.OK && res.Content.Headers.ContentLength > 4 * 1024 * 1024)
                    return null;

                var buf = await ReadAtMostAsync(await res.Content.ReadAsStreamAsync(ct), bytesToFetch, ct);
                if (buf.Length < 24) return null;

                using var ms = new MemoryStream(buf, writable: false);
                var info = GgufReader.Read(ms, totalFileBytes > 0 ? totalFileBytes : buf.Length, allowPartial: true);
                if (!string.IsNullOrEmpty(info.Architecture) && (info.Arch("block_count") ?? 0) > 0)
                    return info;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; }
        }
        return null;
    }

    static async Task<byte[]> ReadAtMostAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        await using (stream)
        {
            using var ms = new MemoryStream(Math.Min(maxBytes, 65536));
            var chunk = new byte[16384];
            while (ms.Length < maxBytes)
            {
                var toRead = (int)Math.Min(chunk.Length, maxBytes - ms.Length);
                var n = await stream.ReadAsync(chunk.AsMemory(0, toRead), ct);
                if (n <= 0) break;
                ms.Write(chunk, 0, n);
            }
            return ms.ToArray();
        }
    }

    static string EncodePath(string path) =>
        string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
