using EasyModels.Services;

namespace EasyModels.Tests;

/// <summary>PLAN 6.4 and 6.6.</summary>
public class HistoryTests
{
    static string TempFile() => Path.Combine(Path.GetTempPath(), "ez-history-" + Guid.NewGuid().ToString("N") + ".jsonl");

    [Fact]
    public void Average_counts_only_requests_with_at_least_32_tokens_and_survives_a_reload()
    {
        var f = TempFile();
        try
        {
            var h = new HistoryStore(f);
            Assert.Null(h.Average("p1"));                    // n/a
            h.Add(new HistoryEntry { PresetId = "p1", Time = DateTime.Now, GenTokens = 10, GenPerSecond = 999 }); // too short
            h.Add(new HistoryEntry { PresetId = "p1", Time = DateTime.Now, GenTokens = 64, GenPerSecond = 50 });
            h.Add(new HistoryEntry { PresetId = "p1", Time = DateTime.Now, GenTokens = 32, GenPerSecond = 60 });
            h.Add(new HistoryEntry { PresetId = "p2", Time = DateTime.Now, GenTokens = 100, GenPerSecond = 10 });
            Assert.Equal(55, h.Average("p1")!.Value, 6);

            File.AppendAllText(f, "{ broken line\n");
            var again = new HistoryStore(f);
            Assert.Equal(55, again.Average("p1")!.Value, 6);
            Assert.Equal(10, again.Average("p2")!.Value, 6);
            Assert.NotNull(again.LastRun("p1"));
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void Average_is_over_the_last_200_requests()
    {
        var f = TempFile();
        try
        {
            var h = new HistoryStore(f);
            for (int i = 0; i < 100; i++) h.Add(new HistoryEntry { PresetId = "p", Time = DateTime.Now, GenTokens = 40, GenPerSecond = 10 });
            for (int i = 0; i < 200; i++) h.Add(new HistoryEntry { PresetId = "p", Time = DateTime.Now, GenTokens = 40, GenPerSecond = 30 });
            Assert.Equal(30, h.Average("p")!.Value, 6);
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void A_launch_sets_last_run_but_not_the_average()
    {
        var f = TempFile();
        try
        {
            var h = new HistoryStore(f);
            var t = new DateTime(2026, 12, 16, 10, 0, 0);
            h.Add(new HistoryEntry { Event = "launch", PresetId = "p", Time = t });
            Assert.Null(h.Average("p"));
            Assert.Equal(t, h.LastRun("p"));
            Assert.Equal("2 days ago", HistoryStore.Ago(t, t.AddDays(2).AddHours(3)));
            Assert.Equal("1 minute ago", HistoryStore.Ago(t, t.AddSeconds(90)));
            Assert.Equal("just now", HistoryStore.Ago(t, t.AddSeconds(5)));
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void Slots_reader_uses_the_busiest_slot_and_ignores_unknown_shapes()
    {
        var real = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "llama-b13171-slots.json"));
        Assert.Equal(new SlotsReader.Fill(60, 4096), SlotsReader.Parse(real));

        var two = """[{"n_ctx":8192,"n_prompt_tokens":100,"next_token":[{"n_decoded":20}]},{"n_ctx":8192,"n_past":4000}]""";
        Assert.Equal(new SlotsReader.Fill(4000, 8192), SlotsReader.Parse(two));
        Assert.True(SlotsReader.Parse("""[{"n_ctx":100,"is_processing":true,"n_prompt_tokens":5}]""")!.Busy);
        Assert.Null(SlotsReader.Parse("""{"error":"slots disabled"}"""));
        Assert.Null(SlotsReader.Parse("not json"));
        Assert.Null(SlotsReader.Parse("""[{"id":0}]"""));
    }
}
