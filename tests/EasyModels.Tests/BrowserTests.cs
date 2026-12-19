using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using EasyModels.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EasyModels.Tests;

/// <summary>PLAN step 14: Hugging Face search, remote GGUF header range reads, fit tags, resumable SHA-256 downloads.</summary>
public class BrowserTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ezlocal-browser-" + Guid.NewGuid().ToString("N"));

    public BrowserTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception) { }
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Builds a minimal valid GGUF v3 binary header with architecture & attention keys + a truncated trailing vocab.</summary>
    static byte[] BuildSyntheticGguf(bool truncateVocab = false)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(0x46554747u); // "GGUF"
        w.Write(3u);          // version 3
        w.Write(0UL);         // tensor count
        w.Write(truncateVocab ? 6UL : 5UL); // kv count

        void WriteStr(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            w.Write((ulong)b.Length);
            w.Write(b);
        }
        void WriteKvStr(string k, string v) { WriteStr(k); w.Write(8u); WriteStr(v); }
        void WriteKvU32(string k, uint v) { WriteStr(k); w.Write(4u); w.Write(v); }

        WriteKvStr("general.architecture", "llama");
        WriteKvU32("llama.block_count", 32);
        WriteKvU32("llama.context_length", 65536);
        WriteKvU32("llama.attention.head_count_kv", 8);
        WriteKvU32("llama.attention.key_length", 128);

        if (truncateVocab)
        {
            // Claim a 50,000-string vocabulary array, then cut off after 1 string!
            WriteStr("tokenizer.ggml.tokens");
            w.Write(9u);      // array
            w.Write(8u);      // string elements
            w.Write(50000UL); // count
            WriteStr("hello");
        }
        w.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void GgufReader_partial_mode_extracts_architecture_keys_even_when_vocab_is_truncated()
    {
        var bytes = BuildSyntheticGguf(truncateVocab: true);
        using var ms = new MemoryStream(bytes);
        var info = GgufReader.Read(ms, totalFileBytes: 6L * 1024 * 1024 * 1024, allowPartial: true);
        Assert.Equal("llama", info.Architecture);
        Assert.Equal(32, info.Arch("block_count"));
        Assert.Equal(65536, info.Arch("context_length"));
        Assert.Equal(8, info.Arch("attention.head_count_kv"));
        Assert.Equal(128, info.Arch("attention.key_length"));
    }

    [Fact]
    public void EstimateRemote_uses_header_when_available_and_marks_rough_guess_when_missing()
    {
        var info = new GgufReader.Info { Architecture = "llama", FileBytes = 6L * 1024 * 1024 * 1024 };
        info.Values["llama.block_count"] = 32L;
        info.Values["llama.attention.head_count_kv"] = 8L;
        info.Values["llama.attention.key_length"] = 128L;
        info.Values["llama.attention.value_length"] = 128L;

        var withHeader = FitCheck.EstimateRemote(info.FileBytes, info, contextTokens: 32768, availableMiB: 12000);
        Assert.Equal(FitLevel.Fits, withHeader.Level);
        Assert.Equal("fits", withHeader.Label);
        Assert.Contains("32K ctx", withHeader.Detail);
        Assert.Contains("GGUF header", withHeader.Detail);

        // Same model at 128K context won't fit in 12 GB VRAM!
        var bigCtx = FitCheck.EstimateRemote(info.FileBytes, info, contextTokens: 131072, availableMiB: 12000);
        Assert.Equal(FitLevel.WontFit, bigCtx.Level);
        Assert.Contains("128K ctx", bigCtx.Detail);

        // Without header: rough guess from file size alone.
        var rough = FitCheck.EstimateRemote(info.FileBytes, header: null, contextTokens: 32768, availableMiB: 12000);
        Assert.Equal("fits (guess)", rough.Label);
        Assert.Contains("rough guess", rough.Detail);
    }

    [Fact]
    public async Task HuggingFaceClient_searches_lists_ggufs_and_reads_remote_header_via_range()
    {
        var port = FreePort();
        var ggufHeader = BuildSyntheticGguf(truncateVocab: true);
        var fullPayload = new byte[100_000];
        Array.Copy(ggufHeader, fullPayload, ggufHeader.Length);

        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        await using var app = b.Build();

        app.MapGet("/api/models", async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""[{"id":"org/Demo-GGUF","downloads":42000,"likes":123,"lastModified":"2026-12-10T00:00:00Z"}]""");
        });
        app.MapGet("/api/models/org/Demo-GGUF/tree/main", async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(
                """
                [
                  {"type":"file","path":"Demo-Q4_K_M.gguf","size":100000,"lfs":{"oid":"deadbeef","size":100000}},
                  {"type":"file","path":"mmproj-F16.gguf","size":50000,"lfs":{"oid":"cafebabe","size":50000}},
                  {"type":"file","path":"README.md","size":500}
                ]
                """);
        });
        app.MapGet("/org/Demo-GGUF/resolve/main/Demo-Q4_K_M.gguf", async ctx =>
        {
            var range = ctx.Request.Headers.Range.ToString();
            if (range.StartsWith("bytes=0-", StringComparison.OrdinalIgnoreCase))
            {
                var end = int.Parse(range["bytes=0-".Length..]);
                var slice = fullPayload[..(Math.Min(end + 1, fullPayload.Length))];
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers.ContentRange = $"bytes 0-{slice.Length - 1}/{fullPayload.Length}";
                await ctx.Response.Body.WriteAsync(slice);
                return;
            }
            await ctx.Response.Body.WriteAsync(fullPayload);
        });

        await app.StartAsync();

        using var hf = new HuggingFaceClient(baseUrl: $"http://127.0.0.1:{port}");
        var repos = await hf.SearchGgufAsync("demo");
        var repo = Assert.Single(repos);
        Assert.Equal("org/Demo-GGUF", repo.Id);
        Assert.Equal(42000, repo.Downloads);

        var files = await hf.ListGgufFilesAsync(repo.Id);
        var file = Assert.Single(files); // mmproj and README filtered out!
        Assert.Equal("Demo-Q4_K_M.gguf", file.FileName);
        Assert.Equal(100000, file.SizeBytes);
        Assert.Equal("deadbeef", Assert.Single(file.Parts).Sha256);

        var header = await hf.TryReadRemoteGgufHeaderAsync(file.DownloadUrl, file.SizeBytes);
        Assert.NotNull(header);
        Assert.Equal("llama", header!.Architecture);
        Assert.Equal(32, header.Arch("block_count"));
    }

    static HfPart Part(string path, long size = 10, string? sha = "aa", string url = "u") => new(path, size, sha, url);

    [Fact]
    public void Split_models_are_one_entry_with_the_whole_size_and_incomplete_sets_are_left_out()
    {
        var files = HuggingFaceClient.Group("org/Big-GGUF", [
            Part("Q8/Big-Q8-00002-of-00002.gguf", 5), Part("Q8/Big-Q8-00001-of-00002.gguf", 50),
            Part("Big-Q4.gguf", 20), Part("Q6/Big-Q6-00002-of-00003.gguf", 1)]).ToList();

        Assert.Equal(2, files.Count);
        var split = files.Single(f => f.Parts.Count == 2);
        Assert.Equal(55, split.SizeBytes);
        Assert.Equal("Q8/Big-Q8-00001-of-00002.gguf", split.Path);
        Assert.Equal("Big-Q8.gguf (2 parts)", split.FileName);
        Assert.Equal("Big-Q4.gguf", files.Single(f => f.Parts.Count == 1).FileName);
    }

    [Fact]
    public void Destination_is_separate_per_publisher_and_stays_in_the_models_folder()
    {
        Assert.Equal(@"C:\m\bartowski\X-GGUF\X-Q4.gguf", ModelDownloader.DestinationPath(@"C:\m", "bartowski/X-GGUF", "X-Q4.gguf"));
        Assert.NotEqual(ModelDownloader.DestinationPath(@"C:\m", "bartowski/X-GGUF", "X-Q4.gguf"),
                        ModelDownloader.DestinationPath(@"C:\m", "unsloth/X-GGUF", "X-Q4.gguf"));
        var odd = Path.GetFullPath(ModelDownloader.DestinationPath(@"C:\m", "../..", "../../x.gguf"));
        Assert.StartsWith(@"C:\m\", odd);
    }

    [Fact]
    public async Task Split_model_download_skips_complete_parts_and_reports_progress_over_the_whole_model()
    {
        var port = FreePort();
        var a = new byte[3000]; var b2 = new byte[2000];
        new Random(1).NextBytes(a); new Random(2).NextBytes(b2);
        var served = new List<string>();
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        await using var app = b.Build();
        app.MapGet("/{n}", async (string n, HttpContext ctx) => { served.Add(n); await ctx.Response.Body.WriteAsync(n == "1" ? a : b2); });
        await app.StartAsync();

        var file = new HfFile("org/R", [
            Part("M-00001-of-00002.gguf", a.Length, Convert.ToHexString(SHA256.HashData(a)), $"http://127.0.0.1:{port}/1"),
            Part("M-00002-of-00002.gguf", b2.Length, Convert.ToHexString(SHA256.HashData(b2)), $"http://127.0.0.1:{port}/2")]);
        var first = ModelDownloader.DestinationPath(_dir, file.RepoId, file.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        await File.WriteAllBytesAsync(first, a);
        Assert.False(ModelDownloader.IsDownloaded(file, _dir));
        Assert.Equal(3000, ModelDownloader.BytesOnDisk(file, _dir));
        Assert.Empty(ModelScanner.Scan(_dir)); // half a model is not offered as a preset

        var seen = new List<DownloadProgress>();
        var r = await ModelDownloader.DownloadModelAsync(file, _dir, new Sink(seen.Add));

        Assert.True(r.Success, r.Error);
        Assert.Equal(first, r.FilePath);
        Assert.Equal(["2"], served);
        Assert.All(seen, p => { Assert.Equal(5000, p.TotalBytes); Assert.True(p.BytesDownloaded >= 3000); });
        Assert.True(ModelDownloader.IsDownloaded(file, _dir));
        Assert.Equal(5000, ModelScanner.TotalBytes(first));
        Assert.Equal(5000, Assert.Single(ModelScanner.Scan(_dir)).SizeBytes);
    }

    sealed class Sink(Action<DownloadProgress> add) : IProgress<DownloadProgress> { public void Report(DownloadProgress v) => add(v); }

    [Fact]
    public async Task ModelDownloader_resumes_partial_download_and_verifies_sha256()
    {
        var port = FreePort();
        var data = new byte[256 * 1024];
        new Random(42).NextBytes(data);
        var expectedSha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var rangeRequestsSeen = 0;

        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        await using var app = b.Build();

        app.MapGet("/model.gguf", async ctx =>
        {
            var range = ctx.Request.Headers.Range.ToString();
            if (range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                rangeRequestsSeen++;
                var parts = range["bytes=".Length..].Split('-');
                var start = int.Parse(parts[0]);
                var slice = data[start..];
                ctx.Response.StatusCode = 206;
                ctx.Response.ContentLength = slice.Length;
                ctx.Response.Headers.ContentRange = $"bytes {start}-{data.Length - 1}/{data.Length}";
                await ctx.Response.Body.WriteAsync(slice);
                return;
            }
            ctx.Response.ContentLength = data.Length;
            await ctx.Response.Body.WriteAsync(data);
        });
        await app.StartAsync();

        var url = $"http://127.0.0.1:{port}/model.gguf";
        var dest = Path.Combine(_dir, "Demo", "model.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

        // Pre-seed the first 64 KB as an interrupted .part file to test resume!
        await File.WriteAllBytesAsync(dest + ".part", data[..65536]);

        var res = await ModelDownloader.DownloadAsync(url, dest, data.Length, expectedSha);
        Assert.True(res.Success, res.Error);
        Assert.Equal(1, rangeRequestsSeen);
        Assert.True(File.Exists(dest));
        Assert.False(File.Exists(dest + ".part"));
        Assert.Equal(data, await File.ReadAllBytesAsync(dest));

        // Bad SHA-256 fails and removes the corrupt .part file.
        var badDest = Path.Combine(_dir, "Demo", "bad.gguf");
        var bad = await ModelDownloader.DownloadAsync(url, badDest, data.Length, "0000000000000000000000000000000000000000000000000000000000000000");
        Assert.False(bad.Success);
        Assert.Contains("SHA-256", bad.Error);
        Assert.False(File.Exists(badDest));
        Assert.False(File.Exists(badDest + ".part"));
    }
}
