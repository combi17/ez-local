# EZ Local

EZ Local is a Windows desktop app that starts local language-model servers from saved presets and shows how fast
they run. It works with [llama.cpp](https://github.com/ggml-org/llama.cpp)'s `llama-server` and with Strata's
`strata launch`.

![Running screen](docs/screenshots/running.png)

## Installation

The app is one self-contained `.exe` file of about 74 MB (measured on the 18 December 2026 build). It does not need
.NET installed to run.

### Requirements

| What | Needed for | Notes |
|---|---|---|
| Windows 10 or 11, 64-bit | running the app | Tested only on Windows 11 Pro (build 26300). Windows 10 is expected to work but is untested. |
| `llama-server.exe` from llama.cpp, or Strata | serving models | At least one engine. Tested with llama.cpp build 13171 and Strata 0.2.30. |
| Model files (`.gguf` for llama.cpp, `.strata` packs for Strata) | serving models | |
| An NVIDIA GPU with `nvidia-smi` on the PATH | the GPU panel | Optional. Without it, the panel shows one line saying it is unavailable. |
| .NET 10 SDK | building from source only | Not needed to run a built `.exe`. |

### Option 1: use a built `.exe`

1. Download `EZLocal.exe` from the repository's Releases page, if a release is published there.
2. Put it in any folder and run it. Windows SmartScreen may warn that the file is unsigned; choose **More info**, then
   **Run anyway**.

### Option 2: build from source

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Git.
2. Clone the repository and open a PowerShell window in its folder.
3. Build the single-file `.exe`:

   ```powershell
   powershell -NoProfile -File publish.ps1
   ```

   The script writes `publish\EZLocal.exe` and prints its size. It refuses to run while that `.exe` is open,
   because Windows locks a running file.
4. Optional: run the tests.

   ```powershell
   dotnet test
   ```

   Tests that start a real model run only when `EASYMODELS_LIVE=1` is set, and they expect the model paths of the
   author's PC.

### First run

1. Start `EZLocal.exe`. On the first start a four-step guided setup walks you through:
   - Choosing your main engine (`llama.cpp`, `Strata`, or both) from auto-detected installs (`C:\llama*\llama-server.exe` and Strata's default folder), or browsing to them.
   - Picking your models folder (default `C:\llama\models`; optional).
   - Reviewing `.gguf` files (skipping `mmproj` files) and `.strata` packs found in that folder, each with size and GPU fit tag, and creating presets with sensible defaults (context capped at what fits, GPU offload set to Fit automatically, Flash attention on).
   - Optionally pasting existing `llama-server` or `strata launch` commands into **Import from command**.
2. Later, any new model files placed in your models folder appear in the **Not set up yet** list on the **Models** screen with one-click **Add**. You can also re-run the setup anytime from **Settings → Guided setup**.
3. If a preset takes its API key from an environment variable that is not set (for example `LLAMA_API_KEY`), the
   app asks once whether to create a random key there. It saves the key for your Windows user and never replaces a
   key that already exists. **Settings → Server API keys** copies the key for your clients.
4. Choose **Launch**. The app switches to **Running** and shows the status as `Starting`, then `Loading`, then `Ready`.

The app keeps its files in `%LOCALAPPDATA%\EZLocal`: `settings.json`, `presets.json`, `history.jsonl` and
`window.json`. They stay on this PC. Set the environment variable `EZLOCAL_DATA` to use another folder.

Two command-line options help with shortcuts:

```powershell
EZLocal.exe --launch "Qwen3.5-9B-Q6_K"
```

```powershell
EZLocal.exe --minimized --launch "Qwen3.5-9B-Q6_K"
```

## The problem it solves

Running a local model with llama.cpp or Strata means typing a long command with a dozen flags, for each model and
each setting you want to try. The commands are easy to mistype and hard to compare, and the terminal shows no summary
of how fast a model is. EZ Local replaces those commands with presets and puts the numbers on one screen.

## What it does

### Presets instead of commands

![Models screen](docs/screenshots/models.png)

- Each preset stores one engine, one model file and its settings. The Models screen groups presets by model file and
  shows, for each, the engine, context size, port, average generation speed and when it last ran.
- **Import from command** reads an existing `llama-server` or `strata launch` command. Known flags fill the form;
  unknown flags are kept as extra arguments, so nothing is lost. An `--api-key` value is never stored: presets name an
  environment variable that holds the key instead.

![Import from command](docs/screenshots/import.png)

- The preset editor shows the settings of the chosen engine, checks values as you type, and previews the exact command
  it will run.

![Preset editor](docs/screenshots/editor.png)

- Each preset row shows whether the model fits in the GPU's free memory: **fits** (green), **close fit** or
  **part on CPU** (orange), or **won't fit** (red). The estimate comes from llama.cpp's own `llama-fit-params` when it
  is installed next to `llama-server.exe`, and from the model file's header otherwise. On 18 December 2026 it was
  within 153 MiB of the measured VRAM use for two models on an RTX 4070 SUPER.
- Click the star next to a preset to pin it as a favourite for quick launch from the system tray menu.

### Browse and download models

![Browse models screen](docs/screenshots/browse.png)

- **Browse** searches Hugging Face for GGUF repositories from inside the app and lists each repository's quantised
  `.gguf` files with size and GPU fit tag at a selectable context size (default 32K).
- Fit tags read each file's GGUF header over HTTP range requests to compute KV cache memory; when a header cannot be
  read, the tag falls back to file size and marks itself as a rough guess.
- A model split into several files is listed as one entry with its total size, and all its parts are downloaded.
- Files are saved under `publisher\repository` in the models folder.
- Downloads check free disk space before starting, show live progress and speed, can be cancelled and resumed from
  `.part` files, verify exact byte size and Hugging Face's SHA-256 digest, and offer one-click preset creation.

### One fixed address, auto-switching and idle unload

- With **One fixed address** enabled (default `127.0.0.1:8080`), the proxy stays listening at that address and forwards
  requests to whichever preset is running, regardless of the preset's own port. The preset's own address also works
  while that preset runs, unless another program uses its port.
- When nothing is running, requests receive HTTP 503 with a one-line JSON error instead of a refused connection.
- With **Auto-start requested model** enabled, a request whose JSON body names `"model"` matching a saved preset name
  or model file automatically starts or switches to that preset and waits until it is ready before forwarding.
- A switch waits until the running model has finished the answers it is writing. Requests that arrive meanwhile wait
  for the switch.
- A request can start or replace a model only with the API key set in the preset. For presets without a key, requests
  from web pages on other sites are refused.
- **Unload model when idle** (off by default) stops the running server after a configured number of idle minutes to
  free VRAM.

### System tray

- An optional icon in the Windows notification area shows which model is running, launches starred favourite presets,
  stops the running model, and optionally minimizes the window to the tray on close.

### Running a model

- One model runs at a time. The app checks before launching that the port is free, and names the program that holds
  it if it is not.
- **Stop** asks the engine to exit (Ctrl+C for llama.cpp, `strata launch --stop` for Strata) and ends it if it has not
  stopped after 5 seconds. The engine runs inside a Windows Job Object, so it also ends if the app is closed or killed.
- The Running screen shows four tiles (latest speed, average speed this session, context fill, request count), the GPU
  panel (VRAM, temperature, load, power), a table of the last 200 requests, and the engine log.

### How the numbers are measured

- By default the app puts a small proxy in front of the engine. Clients connect to the preset's port as usual. The
  engine listens on `127.0.0.1` at the preset's port plus 10,000. The proxy passes every request and response through
  unchanged and sends each streamed chunk on as soon as it arrives.
- Token counts and speeds come from the `timings` field that llama.cpp and Strata add to each reply. If a reply has
  no timings, the app counts the streamed chunks and marks the speed with `~` as approximate.
- With the proxy turned off in Settings, the engine gets the preset's port directly and the app reads the same numbers
  from the engine's log lines.
- Context fill comes from the engine's `/slots` endpoint while a request runs, and from prompt plus generated tokens
  of the latest request otherwise.
- The average speed on the Models screen is the mean generation speed over a preset's last 200 requests that produced
  at least 32 tokens. Shorter replies are left out because their speeds vary widely.

Measured on 18 December 2026 with an RTX 4070 SUPER and `Qwen3.5-9B-Q6_K`: streamed chunks arrived through the proxy
16 ms apart, the same as without the proxy, and the generation speeds in the requests table matched the engine's own
log lines to within 0.1 %.

## Known limits

- Windows only, because the app uses WPF and Windows Job Objects.
- The GPU panel reads NVIDIA GPUs only.
- Strata's launcher exits once the model is serving. The app then checks every 2 seconds that the server still answers
  and reports it as crashed after three missed checks.

## License

MIT. See [LICENSE](LICENSE).
