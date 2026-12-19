using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using EasyModels.Services;

namespace EasyModels.ViewModels;

/// <summary>One row of the requests table (PLAN 7.3). Numbers right-aligned, one decimal for tokens/s.</summary>
public sealed class RequestRowViewModel(RequestRecord record) : ObservableObject
{
    public RequestRecord Record { get; } = record;

    static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public string TimeText => Record.Time.ToString("HH:mm:ss", C);
    public string PathText => Record.Path + (Record.Stream ? "  stream" : "");
    public string PromptText => Record.PromptTokens?.ToString(C) ?? "";
    public string GenText => Record.GeneratedTokens?.ToString(C) ?? "";
    public string PromptTpsText => Record.PromptPerSecond is { } v ? v.ToString("0.0", C) : "";
    /// <summary>"~" marks a speed the app worked out from chunk times (approximate, PLAN 6.2).</summary>
    public string GenTpsText => Record.GenPerSecond is { } v ? (Record.Approximate ? "~" : "") + v.ToString("0.0", C) : "";
    public string TtftText => Record.TimeToFirstTokenMs is { } v ? (v >= 1000 ? (v / 1000).ToString("0.0", C) + " s" : v.ToString("0", C) + " ms") : "";
    public string StatusText => Record.InProgress ? (Record.Stream ? "streaming…" : "waiting…") : Record.Status?.ToString(C) ?? (Record.Source == "log" ? "done" : "");
    public bool InProgress => Record.InProgress;
    public bool Failed => Record.Status is >= 400;

    public void Refresh() => OnPropertyChanged(string.Empty);
}
