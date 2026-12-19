using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EasyModels.Models;
using EasyModels.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EasyModels.Tests;

/// <summary>PLAN step 13: fixed address proxy, HTTP 503 when idle, auto-switch by model name, and settings.</summary>
public class FixedAddressTests
{
    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    static async Task<WebApplication> StartMockEngineAsync(int port, string tag)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));
        var app = b.Build();
        app.MapPost("/v1/chat/completions", async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                id = tag,
                choices = new[] { new { message = new { content = "ok from " + tag } } },
                timings = new { prompt_n = 10, predicted_n = 5, prompt_per_second = 100, predicted_per_second = 50 },
            }));
        });
        await app.StartAsync();
        return app;
    }

    [Fact]
    public void RequestModelName_reads_model_from_json_body()
    {
        Assert.Equal("qwen3.5-9b", ResponseStats.RequestModelName("""{"model":"qwen3.5-9b","messages":[]}"""u8));
        Assert.Null(ResponseStats.RequestModelName("""{"messages":[]}"""u8));
        Assert.Null(ResponseStats.RequestModelName("""{"model":""}"""u8));
        Assert.Null(ResponseStats.RequestModelName("not json"u8));
    }

    [Fact]
    public void ModelMatcher_matches_preset_name_filename_stem_and_strata_labels()
    {
        var llama = new Preset
        {
            Id = "p1", Name = "Qwen3.5 9B", Kind = EngineKind.LlamaCpp,
            ModelPath = @"C:\llama\models\qwen3.5-9b\Qwen3.5-9B-Q6_K.gguf",
        };
        var strata = new Preset
        {
            Id = "p2", Name = "Qwen4 Compact", Kind = EngineKind.Strata,
            ModelPath = @"C:\llama\models\qwen4-strata\Qwen4-35B-A3B-Compact.strata",
            Strata = new StrataSettings { Model = "compact", Family = "qwen4-35b-a3b" },
        };
        var strataCustom = new Preset
        {
            Id = "p3", Name = "Qwen4 Custom", Kind = EngineKind.Strata,
            Strata = new StrataSettings { CustomLabel = "qwen4-compact-custom" },
        };
        var all = new List<Preset> { llama, strata, strataCustom };

        Assert.Same(llama, ModelMatcher.Find("qwen3.5 9b", all));
        Assert.Same(llama, ModelMatcher.Find("Qwen3.5-9B-Q6_K.gguf", all));
        Assert.Same(llama, ModelMatcher.Find("Qwen3.5-9B-Q6_K", all));
        Assert.Same(strata, ModelMatcher.Find("qwen4-35b-a3b-compact", all));
        Assert.Same(strataCustom, ModelMatcher.Find("qwen4-compact-custom", all));
        Assert.Null(ModelMatcher.Find("gpt-4o", all));
    }

    [Fact]
    public async Task Fixed_proxy_returns_503_json_when_idle_and_lists_models_when_configured()
    {
        var port = FreePort();
        await using var proxy = new StatsProxy("127.0.0.1", port, enginePort: null)
        {
            AvailableModelsProvider = () => ["Preset A", "Preset B"],
        };
        await proxy.StartAsync();

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        // Idle chat completion -> HTTP 503 with one-line JSON message
        var res = await http.PostAsync("/v1/chat/completions", new StringContent("""{"messages":[]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("application/json", res.Content.Headers.ContentType?.MediaType);
        var body = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain('\n', body);
        using var doc = JsonDocument.Parse(body);
        Assert.Contains("No model is running", doc.RootElement.GetProperty("error").GetProperty("message").GetString());

        // Idle GET /v1/models exposes configured presets
        var modelsRes = await http.GetAsync("/v1/models");
        Assert.Equal(HttpStatusCode.OK, modelsRes.StatusCode);
        var modelsJson = await modelsRes.Content.ReadAsStringAsync();
        Assert.Contains("Preset A", modelsJson);
        Assert.Contains("Preset B", modelsJson);
    }

    [Fact]
    public async Task Fixed_proxy_auto_starts_and_switches_upstream_on_model_request()
    {
        var enginePortA = FreePort();
        var enginePortB = FreePort();
        var proxyPort = FreePort();

        await using var engA = await StartMockEngineAsync(enginePortA, "A");
        await using var engB = await StartMockEngineAsync(enginePortB, "B");

        var requested = new List<string>();
        await using var proxy = new StatsProxy("127.0.0.1", proxyPort, enginePort: null);
        proxy.EnsureModelAsync = (request, _) =>
        {
            var model = request.Model;
            requested.Add(model);
            if (model == "model-a") { proxy.SetUpstream(enginePortA); return Task.FromResult(new ModelSwitchResult(true, enginePortA)); }
            if (model == "model-b") { proxy.SetUpstream(enginePortB); return Task.FromResult(new ModelSwitchResult(true, enginePortB)); }
            return Task.FromResult(new ModelSwitchResult(false, null, 503, $"Unknown model {model}"));
        };
        await proxy.StartAsync();

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{proxyPort}") };

        var r1 = await http.PostAsync("/v1/chat/completions", new StringContent("""{"model":"model-a","messages":[]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Contains("ok from A", await r1.Content.ReadAsStringAsync());

        var r2 = await http.PostAsync("/v1/chat/completions", new StringContent("""{"model":"model-b","messages":[]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        Assert.Contains("ok from B", await r2.Content.ReadAsStringAsync());

        var r3 = await http.PostAsync("/v1/chat/completions", new StringContent("""{"model":"missing","messages":[]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r3.StatusCode);
        Assert.Contains("Unknown model missing", await r3.Content.ReadAsStringAsync());

        // After unloading (SetUpstream(null)), requests without model get HTTP 503 again.
        proxy.SetUpstream(null);
        var r4 = await http.PostAsync("/v1/chat/completions", new StringContent("""{"messages":[]}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r4.StatusCode);
        Assert.Equal(["model-a", "model-b", "missing"], requested);
    }

    [Fact]
    public async Task Gate_makes_a_switch_wait_for_open_answers_and_holds_new_requests()
    {
        var gate = new ForwardGate();
        var answer = gate.TryEnter()!;
        var change = gate.BeginSwitchAsync(default);
        await Task.Delay(50);
        Assert.False(change.IsCompleted);
        Assert.Null(gate.TryEnter());
        var held = gate.EnterAsync(default);

        answer.Dispose();
        var sw = await change.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(held.IsCompleted);
        var own = sw.Enter();
        sw.Dispose();
        (await held.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        own.Dispose();
        (await gate.BeginSwitchAsync(default).WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task Gate_opens_again_when_a_waiting_switch_is_cancelled()
    {
        var gate = new ForwardGate();
        using var answer = gate.TryEnter();
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gate.BeginSwitchAsync(cts.Token));
        Assert.NotNull(gate.TryEnter());
    }

    [Fact]
    public async Task Proxy_returns_the_lease_only_after_the_answer_was_forwarded()
    {
        var (enginePort, proxyPort) = (FreePort(), FreePort());
        var release = new TaskCompletionSource();
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, enginePort));
        await using var engine = b.Build();
        engine.MapPost("/v1/chat/completions", async ctx => { await release.Task; await ctx.Response.WriteAsync("done"); });
        await engine.StartAsync();

        var gate = new ForwardGate();
        await using var proxy = new StatsProxy("127.0.0.1", proxyPort, enginePort) { Gate = gate };
        await proxy.StartAsync();
        using var http = new HttpClient();
        var answer = http.PostAsync($"http://127.0.0.1:{proxyPort}/v1/chat/completions", new StringContent("{}"));
        while (proxy.InFlightRequests == 0) await Task.Delay(10);
        await Task.Delay(100);

        var change = gate.BeginSwitchAsync(default);
        await Task.Delay(100);
        Assert.False(change.IsCompleted);
        release.SetResult();
        Assert.Equal("done", await (await answer).Content.ReadAsStringAsync());
        (await change.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public void Switch_needs_the_presets_key_and_web_pages_cannot_start_a_model_without_one()
    {
        const string name = "EZLOCAL_TEST_SWITCH_KEY";
        Environment.SetEnvironmentVariable(name, "test-value");
        try
        {
            var keyed = new Preset { Name = "keyed", Llama = new LlamaSettings { ApiKeyEnv = name } };
            var open = new Preset { Name = "open" };
            Assert.Equal(401, SwitchGuard.Refuse(new("keyed", null, null), keyed, null)!.StatusCode);
            Assert.Equal(401, SwitchGuard.Refuse(new("keyed", "wrong", null), keyed, null)!.StatusCode);
            Assert.Null(SwitchGuard.Refuse(new("keyed", "test-value", "https://example.com"), keyed, null));
            Assert.Equal(401, SwitchGuard.Refuse(new("open", null, null), open, running: keyed)!.StatusCode);
            Assert.Null(SwitchGuard.Refuse(new("open", null, null), open, null));
            Assert.Null(SwitchGuard.Refuse(new("open", null, "http://localhost:3000"), open, null));
            Assert.Equal(403, SwitchGuard.Refuse(new("open", null, "https://example.com"), open, null)!.StatusCode);
            Assert.Equal(403, SwitchGuard.Refuse(new("open", null, "null"), open, null)!.StatusCode);
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public void Settings_round_trips_fixed_address_and_idle_unload()
    {
        var path = Path.Combine(Path.GetTempPath(), "ezlocal-fixed-" + Guid.NewGuid().ToString("N"), "settings.json");
        var store = new SettingsStore(path);
        store.Save(new AppSettings
        {
            FixedAddressEnabled = true,
            FixedHost = "0.0.0.0",
            FixedPort = 9090,
            AutoStartModel = false,
            IdleUnloadMinutes = 15,
        });
        var back = store.Load();
        Assert.True(back.FixedAddressEnabled);
        Assert.Equal("0.0.0.0", back.FixedHost);
        Assert.Equal(9090, back.FixedPort);
        Assert.False(back.AutoStartModel);
        Assert.Equal(15, back.IdleUnloadMinutes);
    }
}
