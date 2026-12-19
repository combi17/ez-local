using EasyModels.Models;

namespace EasyModels.Services;

/// <summary>
/// Example commands for the import tests and the --snapshot screenshots. The app itself does not add them: new
/// installs get their presets from the first-start setup.
/// </summary>
public static class StarterPresets
{
    public static readonly string[] Commands =
    [
        @"llama-server -m C:\llama\models\qwen3.5-9b\Qwen3.5-9B-Q6_K.gguf -c 65536 -ngl 99 -fa on -ctk q8_0 -ctv q8_0 -b 2048 -ub 512 --jinja --reasoning off --host 127.0.0.1 --port 8080",
        @"llama-server -m C:\llama\models\gemma-4-12b\gemma-4-12b-it-UD-Q4_K_XL.gguf -c 65536 -ngl 99 -fa on -ctk q8_0 -ctv q8_0 -b 2048 -ub 512 --jinja --reasoning off --host 127.0.0.1 --port 8080",
        @"llama-server -m C:\llama\models\deepseek-qwen3.5-9b\DeepSeek-V4-Pro-Qwen3.5-9B.Q6_K.gguf -ngl 99 -fa on -ctk q8_0 -ctv q8_0 -c 65536 -b 2048 -ub 512 --jinja --reasoning off --host 127.0.0.1 --port 8080",
        @"llama-server -m C:\llama\models\ministral-3-14b\Ministral-3-14B-Instruct-2512-UD-Q4_K_XL.gguf -ngl 99 -fa on -ctk q8_0 -ctv q8_0 -c 32768 -b 2048 -ub 512 --jinja --reasoning off --host 127.0.0.1 --port 8080",
        @"C:/llama/llama-server.exe -m C:/llama/models/glm-4.7-flash/GLM-4.7-Flash-UD-Q4_K_XL.gguf --fit on -c 16384 -np 1 -fa on -ctk q8_0 -ctv q8_0 -b 2048 -ub 512 --jinja --reasoning off --temp 0 --host 127.0.0.1 --port 8081",
        @"C:/llama/llama-server.exe -m C:/llama/models/nemotron-3.5-lightning/NVIDIA-Nemotron-3.5-Lightning-30B-A3B-Q4_K_M.gguf --fit on -c 16384 -np 1 -fa on -ctk q8_0 -ctv q8_0 -b 2048 -ub 512 --jinja --reasoning off --temp 0 --host 127.0.0.1 --port 8081",
        @"strata launch --model-path C:\llama\models\qwen4-strata\Qwen4-35B-A3B-Compact.strata --model compact --family qwen4-35b-a3b --context 64k --vision off --parallel 1 --tune skip --mtp off --thinking off --access local --port 8080 --api-key-env LLAMA_API_KEY --yes --no-tui",
        @"strata launch --model-path C:\llama\models\qwen4-custom-strata\Qwen4-35B-A3B-Compact-custom.strata --custom-label qwen4-compact-custom --context 32k --vision off --parallel 1 --tune skip --mtp off --thinking off --access local --port 8080 --api-key-env LLAMA_API_KEY --yes --no-tui",
    ];

    /// <summary>Judges (port 8081, temperature 0) get " (judge)" in their name so the list reads clearly.</summary>
    public static List<Preset> ForThisPc(IReadOnlyList<Engine> engines, Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        var list = new List<Preset>();
        foreach (var cmd in Commands)
        {
            var r = CommandImporter.Import(cmd, engines);
            if (!fileExists(r.Preset.ModelPath.Replace('/', '\\'))) continue;
            if (r.Preset.Kind == EngineKind.LlamaCpp && r.Preset.Llama.Port == 8081) r.Preset.Name += " (judge)";
            list.Add(r.Preset);
        }
        return list;
    }
}
