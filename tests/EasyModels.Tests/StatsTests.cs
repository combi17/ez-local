using System.Diagnostics;
using System.Net;
using System.Text;
using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>PLAN 6.2 and 6.3, checked against responses and log lines captured from llama-server b13171.</summary>
public class StatsTests
{
    static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Non_streamed_reply_uses_llama_timings()
    {
        var r = new RequestRecord { Path = "/v1/chat/completions" };
        var t0 = DateTime.Now;
        var s = new ResponseStats(r, t0);
        s.OnChunk(Encoding.UTF8.GetBytes(Fixture("llama-b13171-nonstream.json")), isEventStream: false);
        s.Complete(200);
        Assert.Equal((18, 65), (r.PromptTokens, r.GeneratedTokens));
        Assert.Equal(56.298, r.GenPerSecond!.Value, 3);
        Assert.Equal(196.123, r.PromptPerSecond!.Value, 3);
        Assert.False(r.Approximate);
        Assert.False(r.InProgress);
        Assert.Equal(200, r.Status);
    }

    [Fact]
    public void Streamed_reply_reads_timings_from_the_last_chunk_even_when_split_mid_line()
    {
        var bytes = Encoding.UTF8.GetBytes(Fixture("llama-b13171-stream.txt").TrimStart('\uFEFF'));
        var r = new RequestRecord { Path = "/v1/chat/completions", Stream = true };
        var clock = DateTime.Now;
        var s = new ResponseStats(r, clock, () => clock);
        // Feed in awkward 37-byte pieces so lines and UTF-8 characters are cut in the middle.
        for (int i = 0; i < bytes.Length; i += 37)
        {
            clock = clock.AddMilliseconds(5);
            s.OnChunk(bytes.AsSpan(i, Math.Min(37, bytes.Length - i)), isEventStream: true);
        }
        s.Complete(200);
        Assert.Equal((20, 41), (r.PromptTokens, r.GeneratedTokens));
        Assert.Equal(56.372, r.GenPerSecond!.Value, 3);
        Assert.False(r.Approximate);
        Assert.NotNull(r.TimeToFirstTokenMs);
    }

    [Fact]
    public void Without_timings_or_usage_speed_is_approximate_from_chunk_times()
    {
        var r = new RequestRecord { Stream = true };
        var clock = new DateTime(2026, 12, 18, 12, 0, 0);
        var s = new ResponseStats(r, clock, () => clock);
        clock = clock.AddMilliseconds(300);
        for (int i = 0; i < 11; i++)
        {
            s.OnChunk(Encoding.UTF8.GetBytes($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"w{i}\"}}}}]}}\n\n"), true);
            clock = clock.AddMilliseconds(100);
        }
        s.OnChunk("data: [DONE]\n\n"u8, true);
        s.Complete(200);
        Assert.Equal(11, r.GeneratedTokens);
        Assert.True(r.Approximate);
        Assert.Equal(10.0, r.GenPerSecond!.Value, 3); // 10 gaps of 100 ms
        Assert.Equal(300, r.TimeToFirstTokenMs!.Value, 1);
    }

    [Fact]
    public void Usage_is_used_when_there_are_no_timings()
    {
        var r = new RequestRecord();
        var s = new ResponseStats(r, DateTime.Now);
        s.OnChunk("""{"choices":[{"message":{"content":"hi"}}],"usage":{"prompt_tokens":12,"completion_tokens":3}}"""u8, false);
        s.Complete(200);
        Assert.Equal((12, 3), (r.PromptTokens, r.GeneratedTokens));
    }

    [Theory]
    [InlineData("""{"stream":true,"messages":[]}""", true)]
    [InlineData("""{"messages":[],"stream":false}""", false)]
    [InlineData("""{"messages":[]}""", false)]
    [InlineData("not json", false)]
    public void Stream_flag_is_read_from_the_request(string body, bool expected) =>
        Assert.Equal(expected, ResponseStats.RequestWantsStream(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public void Log_parser_reads_this_builds_timing_lines()
    {
        var p = new LogTimingParser();
        var done = Fixture("llama-b13171-timing.log").Split('\n').Select(l => p.Feed(l.TrimStart('\uFEFF'))).Where(r => r is not null).ToList();
        Assert.Equal(2, done.Count);
        Assert.Equal((18, 65), (done[0]!.PromptTokens, done[0]!.GeneratedTokens));
        Assert.Equal(56.30, done[0]!.GenPerSecond!.Value, 2);
        Assert.Equal(386.50, done[1]!.PromptPerSecond!.Value, 2);
        Assert.Equal(761.32, done[1]!.TotalMs!.Value, 2);
        Assert.Equal("log", done[1]!.Source);
    }

    [Fact]
    public void Log_parser_handles_older_lines_without_task_ids()
    {
        var p = new LogTimingParser();
        Assert.Null(p.Feed("print_timings: prompt eval time =     100.00 ms /    50 tokens (    2.00 ms per token,   500.00 tokens per second)"));
        Assert.Null(p.Feed("print_timings:        eval time =    1000.00 ms /    40 runs   (   25.00 ms per token,    40.00 tokens per second)"));
        var r = p.Feed("print_timings:       total time =    1100.00 ms");
        Assert.NotNull(r);
        Assert.Equal((50, 40), (r!.PromptTokens, r.GeneratedTokens));
        Assert.Equal(40.0, r.GenPerSecond!.Value, 2);
    }

    /// <summary>PLAN section 10: a streamed reply arrives token by token through the proxy, not all at the end.</summary>
    [Fact]
    public async Task Proxy_forwards_each_streamed_chunk_as_it_arrives_and_records_stats()
    {
        int enginePort = FreePort(), proxyPort = FreePort();
        using var engine = new HttpListener();
        engine.Prefixes.Add($"http://127.0.0.1:{enginePort}/");
        engine.Start();
        var engineTask = Task.Run(async () =>
        {
            var ctx = await engine.GetContextAsync();
            Assert.Equal("Bearer test-key", ctx.Request.Headers["Authorization"]);
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.SendChunked = true;
            for (int i = 0; i < 5; i++)
            {
                var b = Encoding.UTF8.GetBytes($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"t{i}\"}}}}]}}\n\n");
                await ctx.Response.OutputStream.WriteAsync(b);
                await ctx.Response.OutputStream.FlushAsync();
                await Task.Delay(150);
            }
            var last = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{}}],\"timings\":{\"prompt_n\":7,\"predicted_n\":5,\"predicted_per_second\":33.3,\"prompt_per_second\":100}}\n\ndata: [DONE]\n\n");
            await ctx.Response.OutputStream.WriteAsync(last);
            ctx.Response.Close();
        });

        await using var proxy = new StatsProxy("127.0.0.1", proxyPort, enginePort);
        RequestRecord? finished = null;
        proxy.RequestFinished += r => finished = r;
        await proxy.StartAsync();

        using var client = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{proxyPort}/v1/chat/completions")
        {
            Content = new StringContent("""{"stream":true,"messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new("Bearer", "test-key");
        using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);

        var arrivals = new List<long>();
        var sw = Stopwatch.StartNew();
        using (var reader = new StreamReader(await res.Content.ReadAsStreamAsync()))
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
                if (line.Contains("\"content\":\"t")) arrivals.Add(sw.ElapsedMilliseconds);
        }
        await engineTask;

        Assert.Equal(5, arrivals.Count);
        // Spread over about 600 ms: each token arrived when the engine sent it.
        Assert.True(arrivals[^1] - arrivals[0] > 400, "tokens arrived together: " + string.Join(",", arrivals));

        for (int i = 0; i < 20 && finished is null; i++) await Task.Delay(50);
        Assert.NotNull(finished);
        Assert.True(finished!.Stream);
        Assert.Equal((7, 5), (finished.PromptTokens, finished.GeneratedTokens));
        Assert.Equal(33.3, finished.GenPerSecond!.Value, 1);
        Assert.Equal(200, finished.Status);
    }

    [Fact]
    public async Task Proxy_says_not_ready_while_the_engine_is_not_listening()
    {
        int proxyPort = FreePort();
        await using var proxy = new StatsProxy("127.0.0.1", proxyPort, FreePort());
        await proxy.StartAsync();
        using var client = new HttpClient();
        var res = await client.GetAsync($"http://127.0.0.1:{proxyPort}/health");
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
    }

    static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
