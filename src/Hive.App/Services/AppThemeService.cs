using Cordon.Shared.Windows;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Windows.UI.ViewManagement;

namespace Hive.App.Services;

public static class AppThemeService
{
    public static ElementTheme ResolveElementTheme(string? preference) => preference switch
    {
        var t when string.Equals(t, UiPreferencesSnapshot.ThemeLight, StringComparison.OrdinalIgnoreCase) => ElementTheme.Light,
        var t when string.Equals(t, UiPreferencesSnapshot.ThemeDark, StringComparison.OrdinalIgnoreCase) => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    public static bool IsHighContrastActive()
    {
        try
        {
            return new AccessibilitySettings().HighContrast;
        }
        catch
        {
            return false;
        }
    }

    public static bool ShouldUseSolidCanvasFallback()
    {
        if (IsHighContrastActive())
        {
            return true;
        }

        try
        {
            return !MicaController.IsSupported();
        }
        catch
        {
            return true;
        }
    }

    public static void ApplyToWindow(Window? window, string? preference)
    {
        if (window?.Content is FrameworkElement root)
        {
            root.RequestedTheme = ResolveElementTheme(preference);
        }
    }

    public static bool IsReducedMotionEffective(AppSettings settings)
    {
        if (settings.UiPreferences.ReducedMotion)
        {
            return true;
        }

        try
        {
            return !new UISettings().AnimationsEnabled;
        }
        catch
        {
            return false;
        }
    }
}
