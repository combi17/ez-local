using System.Globalization;
using System.Text.RegularExpressions;

namespace EasyModels.Services;

/// <summary>
/// Turns llama-server's per-request timing lines into request records (PLAN 6.3), for when the proxy is off.
/// Checked against build 13171, which prints for each request:
///   slot print_timing: id  0 | task 67 | prompt eval time =      51.75 ms /    20 tokens (    2.59 ms per token,   386.50 tokens per second)
///   slot print_timing: id  0 | task 67 |        eval time =     709.57 ms /    41 tokens (   17.74 ms per token,    56.37 tokens per second)
///   slot print_timing: id  0 | task 67 |       total time =     761.32 ms /    61 tokens
/// Older builds print the same three lines without "task N |"; those are matched in order.
/// </summary>
public sealed partial class LogTimingParser
{
    readonly Dictionary<string, RequestRecord> _open = [];

    /// <summary>Returns a finished record when the line completes one, otherwise null.</summary>
    public RequestRecord? Feed(string line)
    {
        if (line.Contains("strata serve: prompt", StringComparison.Ordinal))
        {
            var sm = StrataRx().Match(line);
            if (!sm.Success) return null;
            return new RequestRecord
            {
                Path = "(from log)", Source = "log", Time = DateTime.Now, InProgress = false,
                PromptTokens = Int(sm.Groups["p"].Value), PromptPerSecond = Dbl(sm.Groups["ptps"].Value),
                GeneratedTokens = Int(sm.Groups["g"].Value), GenPerSecond = Dbl(sm.Groups["gtps"].Value),
                TotalMs = Dbl(sm.Groups["pms"].Value) + Dbl(sm.Groups["gms"].Value),
            };
        }
        if (!line.Contains("time =", StringComparison.Ordinal)) return null;

        var m = PromptRx().Match(line);
        if (m.Success)
        {
            var r = Get(m.Groups["task"].Value);
            r.PromptTokens = Int(m.Groups["n"].Value);
            r.PromptPerSecond = Dbl(m.Groups["tps"].Value);
            return null;
        }
        m = EvalRx().Match(line);
        if (m.Success)
        {
            var r = Get(m.Groups["task"].Value);
            r.GeneratedTokens = Int(m.Groups["n"].Value);
            r.GenPerSecond = Dbl(m.Groups["tps"].Value);
            return null;
        }
        m = TotalRx().Match(line);
        if (m.Success)
        {
            var key = m.Groups["task"].Value;
            var r = Get(key);
            _open.Remove(key);
            r.TotalMs = Dbl(m.Groups["ms"].Value);
            r.InProgress = false;
            return r;
        }
        return null;
    }

    RequestRecord Get(string task)
    {
        if (!_open.TryGetValue(task, out var r))
            _open[task] = r = new RequestRecord { Path = "(from log)", Source = "log", Time = DateTime.Now };
        return r;
    }

    static int? Int(string s) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
    static double? Dbl(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    [GeneratedRegex(@"(?:task (?<task>\d+) \|\s*)?prompt eval time =\s*[\d.]+ ms /\s*(?<n>\d+) tokens.*?(?<tps>[\d.]+|inf|nan) tokens per second")]
    private static partial Regex PromptRx();

    // "eval time" not preceded by "prompt ".
    [GeneratedRegex(@"(?:task (?<task>\d+) \|\s*)?(?<!prompt )eval time =\s*[\d.]+ ms /\s*(?<n>\d+) (?:tokens|runs).*?(?<tps>[\d.]+|inf|nan) tokens per second")]
    private static partial Regex EvalRx();

    // Strata 0.2.30, one line per request:
    // strata serve: prompt 29 tokens = 0 reused + 29 read in 387 ms (75.0 tok/s), 7 generated in 205 ms (34.1 tok/s), ...
    [GeneratedRegex(@"strata serve: prompt (?<p>\d+) tokens.*? in (?<pms>[\d.]+) ms \((?<ptps>[\d.]+) tok/s\), (?<g>\d+) generated in (?<gms>[\d.]+) ms \((?<gtps>[\d.]+) tok/s\)")]
    private static partial Regex StrataRx();

    [GeneratedRegex(@"(?:task (?<task>\d+) \|\s*)?total time =\s*(?<ms>[\d.]+) ms")]
    private static partial Regex TotalRx();
}
