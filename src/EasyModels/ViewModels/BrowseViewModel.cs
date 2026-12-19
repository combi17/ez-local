using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EasyModels.Models;
using EasyModels.Services;

namespace EasyModels.ViewModels;

public sealed record ContextChoice(string Label, int Tokens)
{
    public override string ToString() => Label;
}

/// <summary>
/// Hugging Face GGUF model browser with live GPU fit tags and resumable SHA-256 verified downloads (PLAN step 14).
/// </summary>
public partial class BrowseViewModel : ObservableObject, IDisposable
{
    public static IReadOnlyList<ContextChoice> ContextChoices { get; } =
    [
        new("8K", 8192),
        new("16K", 16384),
        new("32K", 32768),
        new("64K", 65536),
        new("128K", 131072),
    ];

    readonly MainViewModel _main;
    readonly HuggingFaceClient _hf;
    CancellationTokenSource? _filesCts;
    CancellationTokenSource? _downloadCts;
    double? _availableVramMiB;
    bool _loadedOnce;

    public ObservableCollection<HfRepoItem> Repos { get; } = [];
    public ObservableCollection<HfFileItem> Files { get; } = [];

    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private ContextChoice _selectedContext = ContextChoices[2]; // 32K default
    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private string _searchStatus = "Search Hugging Face for GGUF models, or click Search to see popular ones.";
    [ObservableProperty] private HfRepoItem? _selectedRepo;
    [ObservableProperty] private bool _isLoadingFiles;
    [ObservableProperty] private string _filesStatus = "Select a model repository on the left to inspect its GGUF files and GPU fit.";

    // Active download state
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private string? _downloadTitle;
    [ObservableProperty] private string? _downloadPhase;
    [ObservableProperty] private double _downloadFraction;
    [ObservableProperty] private string? _downloadDetail;
    [ObservableProperty] private string? _downloadError;
    [ObservableProperty] private string? _lastDownloadedPath;
    [ObservableProperty] private string? _lastDownloadedName;

    public bool HasDownloadBanner => IsDownloading || !string.IsNullOrEmpty(DownloadError) || !string.IsNullOrEmpty(LastDownloadedPath);
    public bool HasCompletedDownload => !IsDownloading && !string.IsNullOrEmpty(LastDownloadedPath);

    public BrowseViewModel(MainViewModel main, HuggingFaceClient? client = null)
    {
        _main = main;
        _hf = client ?? new HuggingFaceClient();
    }

    /// <summary>Loads popular GGUF models the first time the user opens the Browse screen.</summary>
    public void EnsureLoaded()
    {
        if (_loadedOnce) return;
        _loadedOnce = true;
        _ = SearchAsync();
    }

    partial void OnSelectedContextChanged(ContextChoice value)
    {
        foreach (var f in Files) f.RecomputeFit(value.Tokens, _availableVramMiB);
    }

    partial void OnSelectedRepoChanged(HfRepoItem? value)
    {
        if (value is not null) _ = LoadFilesAsync(value.Repo);
    }

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(HasDownloadBanner));
        OnPropertyChanged(nameof(HasCompletedDownload));
    }

    partial void OnDownloadErrorChanged(string? value) => OnPropertyChanged(nameof(HasDownloadBanner));

    partial void OnLastDownloadedPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasDownloadBanner));
        OnPropertyChanged(nameof(HasCompletedDownload));
    }

    [RelayCommand]
    async Task SearchAsync()
    {
        IsSearching = true;
        SearchStatus = "Searching Hugging Face…";
        try
        {
            _availableVramMiB ??= await VramBudget.AvailableAsync();
            var list = await _hf.SearchGgufAsync(SearchQuery, limit: 25);
            Repos.Clear();
            foreach (var r in list) Repos.Add(new HfRepoItem(r));
            SearchStatus = list.Count == 0
                ? "No matching GGUF repositories found."
                : $"{list.Count} GGUF repositor{(list.Count == 1 ? "y" : "ies")} (sorted by downloads).";
            if (list.Count > 0 && SelectedRepo is null) SelectedRepo = Repos[0];
        }
        catch (Exception ex)
        {
            SearchStatus = "Could not reach Hugging Face: " + ex.Message;
        }
        finally
        {
            IsSearching = false;
        }
    }

    async Task LoadFilesAsync(HfRepo repo)
    {
        _filesCts?.Cancel();
        _filesCts = new CancellationTokenSource();
        var ct = _filesCts.Token;

        IsLoadingFiles = true;
        Files.Clear();
        FilesStatus = $"Loading GGUF files from {repo.Id}…";

        try
        {
            _availableVramMiB ??= await VramBudget.AvailableAsync();
            var files = await _hf.ListGgufFilesAsync(repo.Id, ct);
            if (ct.IsCancellationRequested) return;

            var folder = _main.Settings.Current.ModelsFolder;
            foreach (var f in files)
            {
                var item = new HfFileItem(f, folder, this);
                // Show immediate rough fit from file size while HTTP Range headers load.
                item.RecomputeFit(SelectedContext.Tokens, _availableVramMiB);
                Files.Add(item);
            }

            IsLoadingFiles = false;
            FilesStatus = files.Count == 0
                ? "No .gguf model files found in this repository."
                : $"{files.Count} GGUF file(s). Fit tags assume {SelectedContext.Label} context (q8_0 KV).";

            // Fetch remote GGUF headers concurrently (max 3 at a time) to refine fit tags with exact layer/KV math.
            using var sem = new SemaphoreSlim(3, 3);
            var tasks = Files.ToList().Select(async item =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var header = await _hf.TryReadRemoteGgufHeaderAsync(item.File.DownloadUrl, item.File.Parts[0].SizeBytes, ct);
                    if (ct.IsCancellationRequested) return;
                    item.SetHeader(header, SelectedContext.Tokens, _availableVramMiB);
                }
                catch (OperationCanceledException) { }
                finally { sem.Release(); }
            });
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            IsLoadingFiles = false;
            FilesStatus = "Could not load files: " + ex.Message;
        }
    }

    public async Task DownloadFileAsync(HfFileItem item)
    {
        if (IsDownloading) return;

        var modelsFolder = _main.Settings.Current.ModelsFolder;
        if (string.IsNullOrWhiteSpace(modelsFolder))
        {
            DownloadError = "Set a Models folder in Settings before downloading.";
            return;
        }

        var dest = ModelDownloader.DestinationPath(modelsFolder, item.File.RepoId, item.File.Path);
        var freeBytes = ModelDownloader.GetFreeDiskSpace(modelsFolder);
        var partialBytes = ModelDownloader.BytesOnDisk(item.File, modelsFolder);
        var remainingBytes = Math.Max(0, item.File.SizeBytes - partialBytes);

        var freeText = freeBytes is { } fb ? ScannedModel.FormatBytes(fb) : "unknown";
        var spaceWarning = freeBytes is { } fb2 && fb2 < remainingBytes + 512L * 1024 * 1024
            ? "\n\nWarning: free disk space is low for this download!"
            : "";
        var resumeNote = partialBytes > 0
            ? $"\nResuming from {ScannedModel.FormatBytes(partialBytes)} already downloaded."
            : "";

        var actionWord = partialBytes > 0 ? "Resume download" : "Download";
        if (!_main.Confirm(
                $"{actionWord} {item.FileName}?",
                $"File size: {item.SizeText}{resumeNote}\nFree disk space: {freeText}\nSave to: {dest}{spaceWarning}",
                actionWord))
            return;

        DownloadError = null;
        LastDownloadedPath = null;
        LastDownloadedName = null;
        DownloadTitle = item.FileName;
        DownloadPhase = partialBytes > 0 ? "Resuming…" : "Starting download…";
        DownloadFraction = item.File.SizeBytes > 0 ? (double)partialBytes / item.File.SizeBytes : 0;
        DownloadDetail = "";
        IsDownloading = true;

        _downloadCts = new CancellationTokenSource();
        var progress = new Progress<DownloadProgress>(p =>
        {
            DownloadPhase = p.Phase;
            DownloadFraction = p.Fraction;
            var pct = (p.Fraction * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
            var spd = p.BytesPerSecond > 0
                ? $" · {(p.BytesPerSecond / (1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture)} MB/s"
                : "";
            DownloadDetail = $"{ScannedModel.FormatBytes(p.BytesDownloaded)} / {ScannedModel.FormatBytes(p.TotalBytes)} ({pct}){spd}";
        });

        var result = await ModelDownloader.DownloadModelAsync(item.File, modelsFolder, progress, _downloadCts.Token);

        IsDownloading = false;
        item.RefreshLocalState();

        if (result.Success && result.FilePath is not null)
        {
            LastDownloadedPath = result.FilePath;
            LastDownloadedName = item.FileName;
            DownloadPhase = item.HasSha256 ? "Downloaded and verified." : "Downloaded. Hugging Face lists no SHA-256 for this file.";
            _main.Models.RescanUnconfigured();
        }
        else if (!result.Cancelled)
        {
            DownloadError = result.Error;
        }
        else
        {
            DownloadPhase = "Download paused (partial file kept for resume).";
        }
    }

    [RelayCommand]
    void CancelDownload() => _downloadCts?.Cancel();

    [RelayCommand]
    void DismissBanner()
    {
        DownloadError = null;
        LastDownloadedPath = null;
        LastDownloadedName = null;
        DownloadTitle = null;
        DownloadPhase = null;
    }

    [RelayCommand]
    async Task CreatePresetFromLastDownload()
    {
        if (string.IsNullOrEmpty(LastDownloadedPath) || !File.Exists(LastDownloadedPath)) return;
        await CreatePresetForPathAsync(LastDownloadedPath);
    }

    public async Task CreatePresetForPathAsync(string localPath)
    {
        if (!File.Exists(localPath)) return;
        var fi = new FileInfo(localPath);
        int? ctx = null;
        try { ctx = (int?)GgufReader.Read(localPath).Arch("context_length"); } catch (Exception) { }
        var scanned = new ScannedModel(
            localPath, fi.Name, ModelScanner.ParseShard(fi.Name)?.Stem ?? Path.GetFileNameWithoutExtension(fi.Name), EngineKind.LlamaCpp, ModelScanner.TotalBytes(localPath), ctx);
        await _main.Models.AddFromScannedAsync(scanned, openEditor: true);
    }

    public void Dispose()
    {
        _filesCts?.Cancel();
        _downloadCts?.Cancel();
        _hf.Dispose();
    }
}

public sealed class HfRepoItem(HfRepo repo)
{
    public HfRepo Repo { get; } = repo;
    public string Id => Repo.Id;
    public string MetaText => $"{FormatCount(Repo.Downloads)} downloads · {FormatCount(Repo.Likes)} likes";

    static string FormatCount(long n) => n >= 1_000_000 ? (n / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M"
        : n >= 1_000 ? (n / 1_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K"
        : n.ToString(CultureInfo.InvariantCulture);
}

public partial class HfFileItem : ObservableObject
{
    readonly BrowseViewModel _owner;
    GgufReader.Info? _header;

    public HfFile File { get; }
    readonly string _modelsFolder;
    public string LocalPath { get; }
    public string FileName => File.FileName;
    public string SizeText => File.SizeText;
    public bool HasSha256 => File.HasSha256;

    [ObservableProperty] private FitLevel _fitLevel;
    [ObservableProperty] private string _fitLabel = "";
    [ObservableProperty] private string _fitDetail = "";
    [ObservableProperty] private bool _isDownloaded;
    [ObservableProperty] private bool _hasPartial;

    public bool HasFit => FitLabel.Length > 0;
    public string DownloadButtonText => HasPartial ? "Resume" : "Download";

    public HfFileItem(HfFile file, string modelsFolder, BrowseViewModel owner)
    {
        File = file;
        _modelsFolder = modelsFolder;
        LocalPath = ModelDownloader.DestinationPath(modelsFolder, file.RepoId, file.Path);
        _owner = owner;
        RefreshLocalState();
    }

    public void SetHeader(GgufReader.Info? header, int contextTokens, double? availableMiB)
    {
        _header = header;
        RecomputeFit(contextTokens, availableMiB);
    }

    public void RecomputeFit(int contextTokens, double? availableMiB)
    {
        var r = FitCheck.EstimateRemote(File.SizeBytes, _header, contextTokens, availableMiB);
        FitLevel = r.Level;
        FitLabel = r.Level == FitLevel.Unknown ? "" : r.Label;
        FitDetail = r.Detail;
        OnPropertyChanged(nameof(HasFit));
    }

    public void RefreshLocalState()
    {
        IsDownloaded = ModelDownloader.IsDownloaded(File, _modelsFolder);
        HasPartial = !IsDownloaded && ModelDownloader.BytesOnDisk(File, _modelsFolder) > 0;
        OnPropertyChanged(nameof(DownloadButtonText));
    }

    [RelayCommand] Task Download() => _owner.DownloadFileAsync(this);
    [RelayCommand] Task CreatePreset() => _owner.CreatePresetForPathAsync(LocalPath);
}
