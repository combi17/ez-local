using EasyModels.Services;

namespace EasyModels.Tests;

public class GgufDumpTests
{
    /// <summary>Dumps the header keys the VRAM estimate needs, for every model on this PC (EASYMODELS_LIVE=1 only).</summary>
    [Fact]
    public void Dump_model_headers()
    {
        if (Environment.GetEnvironmentVariable("EASYMODELS_LIVE") != "1") return;
        var lines = new List<string>();
        foreach (var f in Directory.EnumerateFiles(@"C:\llama\models", "*.gguf", SearchOption.AllDirectories))
        {
            if (f.Contains("mmproj", StringComparison.OrdinalIgnoreCase) || f.Contains("strata", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var i = GgufReader.Read(f);
                lines.Add($"== {Path.GetFileName(f)} arch={i.Architecture} bytes={i.FileBytes}");
                foreach (var kv in i.Values.Where(k => k.Key.StartsWith(i.Architecture + ".") || k.Key == "general.file_type").OrderBy(k => k.Key))
                    lines.Add($"   {kv.Key} = {(kv.Value is long[] a ? "[" + string.Join(",", a.Distinct()) + $"] x{a.Length}" : kv.Value)}");
            }
            catch (Exception ex) { lines.Add($"== {Path.GetFileName(f)} ERROR {ex.Message}"); }
        }
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "ez-gguf-dump.txt"), lines);
    }
}
