using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ScrollDSD.Core.Models;

namespace ScrollDSD.App;

internal static class BrushHelper
{
    public static Brush Get(string key, Brush? fallback = null)
    {
        return Application.Current?.TryFindResource(key) as Brush ?? fallback ?? Brushes.Gray;
    }
}

public sealed class StateToBackgroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is TranslationState s ? s switch
        {
            TranslationState.Error => BrushHelper.Get("DangerBg"),
            TranslationState.Warning => BrushHelper.Get("WarningBg"),
            TranslationState.Translating => BrushHelper.Get("InfoBg"),
            TranslationState.Translated => BrushHelper.Get("SuccessBg"),
            TranslationState.Matched => BrushHelper.Get("SuccessBg"),
            _ => BrushHelper.Get("NeutralBg"),
        } : BrushHelper.Get("NeutralBg");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class StateToForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is TranslationState s ? s switch
        {
            TranslationState.Error => BrushHelper.Get("Danger"),
            TranslationState.Warning => BrushHelper.Get("Warning"),
            TranslationState.Translating => BrushHelper.Get("Info"),
            TranslationState.Translated => BrushHelper.Get("Success"),
            TranslationState.Matched => BrushHelper.Get("Success"),
            TranslationState.Skipped => BrushHelper.Get("TextSecondary"),
            _ => BrushHelper.Get("TextMuted"),
        } : BrushHelper.Get("TextMuted");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class SourceToBackgroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is TranslationSource s ? s switch
        {
            TranslationSource.Dictionary => BrushHelper.Get("GoldBg"),
            TranslationSource.Model => BrushHelper.Get("InfoBg"),
            TranslationSource.Manual => BrushHelper.Get("VioletBg"),
            _ => BrushHelper.Get("NeutralBg"),
        } : BrushHelper.Get("NeutralBg");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class SourceToForegroundConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is TranslationSource s ? s switch
        {
            TranslationSource.Dictionary => BrushHelper.Get("GoldBright"),
            TranslationSource.Model => BrushHelper.Get("Info"),
            TranslationSource.Manual => BrushHelper.Get("Violet"),
            TranslationSource.NoText => BrushHelper.Get("TextSecondary"),
            _ => BrushHelper.Get("TextMuted"),
        } : BrushHelper.Get("TextMuted");
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (parameter is string p && p.Equals("Invert", StringComparison.OrdinalIgnoreCase)) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is string s && !string.IsNullOrWhiteSpace(s);
        if (parameter is string p && p.Equals("Invert", StringComparison.OrdinalIgnoreCase)) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
