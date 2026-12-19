using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using EasyModels.Models;

namespace EasyModels.Views;

/// <summary>Visible when the value is a non-empty string or a non-null object.</summary>
public sealed class NotNullToVisibility : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) =>
        v is null || v is string { Length: 0 } ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Visible when the value is the number 0.</summary>
public sealed class ZeroToVisibility : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) =>
        v is int n && n == 0 ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Collapsed when true.</summary>
public sealed class InverseBoolToVisibility : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) =>
        v is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>true → error brush, false → muted brush.</summary>
public sealed class FailToBrush : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) =>
        (Brush)Application.Current.FindResource(v is true ? "ErrorBrush" : "MutedBrush");
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class EngineKindToText : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is EngineKind k ? k.Display() : "";
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class GpuModeToText : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v switch
    {
        GpuMode.All => "All layers (99)",
        GpuMode.Fit => "Fit automatically",
        GpuMode.Custom => "Custom layers",
        _ => "default",
    };
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Fit tag colour: Fits green, Close amber, Won't fit red, unknown muted.</summary>
public sealed class FitToBrush : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type t, object p, System.Globalization.CultureInfo c) =>
        System.Windows.Application.Current.FindResource(value switch
        {
            EasyModels.Services.FitLevel.Fits => "FitsBrush",
            EasyModels.Services.FitLevel.Close => "CloseBrush",
            EasyModels.Services.FitLevel.WontFit => "ErrorBrush",
            _ => "FaintBrush",
        });
    public object ConvertBack(object value, Type t, object p, System.Globalization.CultureInfo c) => throw new NotSupportedException();
}
