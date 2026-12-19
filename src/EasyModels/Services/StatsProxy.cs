using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace EasyModels.Services;

/// <summary>Outcome of resolving or auto-starting a preset for an incoming request (PLAN step 13).</summary>
public sealed record ModelSwitchResult(bool Ready, int? EnginePort, int StatusCode = 503, string? ErrorMessage = null)
{
    /// <summary>Held while the request is forwarded, so a later switch waits for its answer.</summary>
    public IDisposable? Lease { get; init; }
}

/// <summary>What the proxy knows about a request that names a model.</summary>
public sealed record ModelRequest(string Model, string? ApiKey, string? Origin);

/// <summary>
/// Pass-through proxy in front of the engine (PLAN 6.1 and step 13). Listens on a preset's host/port or on one
/// fixed address, forwards every request to the running engine on its private port byte for byte, flushes each
/// response chunk as it arrives (so streaming stays token by token), and records stats for completion requests.
/// When no engine is running, returns HTTP 503 with a one-line JSON message (or auto-starts a matching preset).
/// </summary>
public sealed class StatsProxy : IAsyncDisposable
{
    static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Transfer-Encoding", "TE", "Trailer", "Upgrade", "Proxy-Authorization",
        "Proxy-Authenticate", "Proxy-Connection", "Host",
    };

    readonly HttpClient _client;
    Uri? _upstream;
    WebApplication? _app;
    int _inFlight;
    long _lastActivityTicks = DateTime.UtcNow.Ticks;

    public string Host { get; }
    public int Port { get; }
    public int InFlightRequests => Volatile.Read(ref _inFlight);
    public DateTime LastActivityUtc => new(Volatile.Read(ref _lastActivityTicks), DateTimeKind.Utc);

    /// <summary>Raised (on a worker thread) when a tracked request starts, and again when it ends.</summary>
    public event Action<RequestRecord>? RequestStarted;
    public event Action<RequestRecord>? RequestFinished;

    /// <summary>
    /// Optional hook (PLAN step 13): called when a request names "model" in its JSON body.
    /// Returns the engine port to forward to, or a non-ready status with an error message.
    /// </summary>
    public Func<ModelRequest, CancellationToken, Task<ModelSwitchResult>>? EnsureModelAsync { get; set; }

    /// <summary>Shared by all proxies in front of one engine, so a model switch waits for their open answers.</summary>
    public ForwardGate? Gate { get; set; }
    /// <summary>False for a proxy that ends with its engine: it refuses requests during a switch instead of holding them.</summary>
    public bool WaitForSwitch { get; set; } = true;

    /// <summary>Optional hook: returns preset names to expose on GET /v1/models when idle with auto-start enabled.</summary>
    public Func<IReadOnlyList<string>>? AvailableModelsProvider { get; set; }

    public StatsProxy(string host, int port, int? enginePort = null)
    {
        Host = host;
        Port = port;
        SetUpstream(enginePort);
        _client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = false,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        })
        { Timeout = Timeout.InfiniteTimeSpan }; // long generations must not time out
    }

    /// <summary>Points the proxy at a running engine's private port, or null when nothing is running.</summary>
    public void SetUpstream(int? enginePort) =>
        Volatile.Write(ref _upstream, enginePort is { } p ? new Uri($"http://127.0.0.1:{p}") : null);

    public void TouchActivity() =>
        Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = null;          // long prompts
            k.Limits.MinResponseDataRate = null;         // slow token streams are fine
            k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
            var addr = Host is "0.0.0.0" or "" ? IPAddress.Any
                     : Host is "::" or "[::]" ? IPAddress.IPv6Any
                     : IPAddress.TryParse(Host, out var a) ? a : IPAddress.Loopback;
            k.Listen(addr, Port);
        });
        _app = builder.Build();
        _app.Run(HandleAsync);
        await _app.StartAsync();
    }

    async Task HandleAsync(HttpContext ctx)
    {
        Interlocked.Increment(ref _inFlight);
        TouchActivity();
        try
        {
            await HandleCoreAsync(ctx);
        }
        finally
        {
            TouchActivity();
            Interlocked.Decrement(ref _inFlight);
        }
    }

    async Task HandleCoreAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        var path = req.Path.Value ?? "/";
        var tracked = ResponseStats.IsTracked(path);
        var started = DateTime.Now;

        // Tracked requests are small JSON bodies: read them so "stream" and "model" can be seen, then send the same bytes.
        byte[]? body = null;
        if (tracked && (req.ContentLength is null or > 0))
        {
            using var ms = new MemoryStream();
            await req.Body.CopyToAsync(ms, ctx.RequestAborted);
            body = ms.ToArray();
        }

        Uri? upstream;
        IDisposable? lease = null;

        // PLAN step 13: auto-start or switch preset when a request names "model".
        if (tracked && body is not null && EnsureModelAsync is { } ensure
            && ResponseStats.RequestModelName(body) is { } requestedModel)
        {
            ModelSwitchResult sw;
            try { sw = await ensure(new(requestedModel, RequestKey(req), req.Headers.Origin.FirstOrDefault()), ctx.RequestAborted); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { return; }
            lease = sw.Lease;
            if (!sw.Ready || sw.EnginePort is null)
            {
                lease?.Dispose();
                await WriteJsonErrorAsync(ctx, sw.StatusCode, sw.ErrorMessage ?? "No model is running in EZ Local.");
                return;
            }
            upstream = new Uri($"http://127.0.0.1:{sw.EnginePort.Value}");
        }
        else
        {
            if (tracked && Gate is { } gate)
            {
                try { lease = WaitForSwitch ? await gate.EnterAsync(ctx.RequestAborted) : gate.TryEnter(); }
                catch (OperationCanceledException) { return; }
                if (lease is null)
                {
                    await WriteJsonErrorAsync(ctx, 503, "EZ Local is switching to another model.");
                    return;
                }
            }
            upstream = Volatile.Read(ref _upstream); // read after the wait: a switch changes it
        }

        using (lease) await ForwardAsync(ctx, upstream, body, tracked, started);
    }

    /// <summary>The key a client sent, as llama.cpp accepts it: "Authorization: Bearer" or "X-Api-Key".</summary>
    static string? RequestKey(HttpRequest req)
    {
        var auth = req.Headers.Authorization.FirstOrDefault();
        if (auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return auth[7..].Trim();
        return req.Headers["X-Api-Key"].FirstOrDefault()?.Trim();
    }

    async Task ForwardAsync(HttpContext ctx, Uri? upstream, byte[]? body, bool tracked, DateTime started)
    {
        var req = ctx.Request;
        var path = req.Path.Value ?? "/";

        if (upstream is null)
        {
            if (HttpMethods.IsGet(req.Method) && path.Equals("/v1/models", StringComparison.OrdinalIgnoreCase)
                && AvailableModelsProvider is { } provider)
            {
                var names = provider();
                if (names.Count > 0)
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    var payload = JsonSerializer.Serialize(new
                    {
                        @object = "list",
                        data = names.Select(n => new { id = n, @object = "model" }).ToArray(),
                    });
                    await ctx.Response.WriteAsync(payload, ctx.RequestAborted);
                    return;
                }
            }
            await WriteJsonErrorAsync(ctx, 503, "No model is running in EZ Local.");
            return;
        }

        RequestRecord? record = null;
        ResponseStats? stats = null;
        if (tracked)
        {
            record = new RequestRecord
            {
                Time = started, Method = req.Method, Path = path,
                Client = ctx.Connection.RemoteIpAddress?.ToString() ?? "",
                Stream = body is not null && ResponseStats.RequestWantsStream(body),
            };
            stats = new ResponseStats(record, started);
            RequestStarted?.Invoke(record);
        }

        using var up = new HttpRequestMessage(new HttpMethod(req.Method), new Uri(upstream, path + req.QueryString));
        if (body is not null) up.Content = new ByteArrayContent(body);
        else if (req.ContentLength > 0 || req.Headers.TransferEncoding.Count > 0) up.Content = new StreamContent(req.Body);
        foreach (var h in req.Headers)
        {
            if (HopByHop.Contains(h.Key)) continue;
            if (!up.Headers.TryAddWithoutValidation(h.Key, (IEnumerable<string>)h.Value!))
                up.Content?.Headers.TryAddWithoutValidation(h.Key, (IEnumerable<string>)h.Value!);
        }

        var status = 502;
        try
        {
            using var res = await _client.SendAsync(up, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
            status = (int)res.StatusCode;
            ctx.Response.StatusCode = status;
            foreach (var h in res.Headers.Concat(res.Content.Headers))
                if (!HopByHop.Contains(h.Key)) ctx.Response.Headers[h.Key] = h.Value.ToArray();
            var isEventStream = res.Content.Headers.ContentType?.MediaType == "text/event-stream";
            if (isEventStream) ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            await using var src = await res.Content.ReadAsStreamAsync(ctx.RequestAborted);
            var buf = new byte[16 * 1024];
            int n;
            while ((n = await src.ReadAsync(buf, ctx.RequestAborted)) > 0)
            {
                await ctx.Response.Body.WriteAsync(buf.AsMemory(0, n), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted); // one chunk in, one chunk out
                stats?.OnChunk(buf.AsSpan(0, n), isEventStream);
            }
        }
        catch (HttpRequestException)
        {
            // The engine is not listening yet (still loading) or has gone.
            if (!ctx.Response.HasStarted)
                await WriteJsonErrorAsync(ctx, status = 502, "The model server is not ready yet.");
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            status = 499; // the client went away
        }
        finally
        {
            if (stats is not null && record is not null)
            {
                stats.Complete(status);
                RequestFinished?.Invoke(record);
            }
        }
    }

    /// <summary>One-line JSON error response matching OpenAI's error envelope (PLAN step 13).</summary>
    static async Task WriteJsonErrorAsync(HttpContext ctx, int statusCode, string message)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json";
        var json = JsonSerializer.Serialize(new { error = new { message, type = "server_error" } });
        await ctx.Response.WriteAsync(json);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            try { await _app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token); } catch (Exception) { }
            await _app.DisposeAsync();
            _app = null;
        }
        _client.Dispose();
    }
}
