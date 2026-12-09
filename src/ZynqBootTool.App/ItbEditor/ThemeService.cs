using Wpf.Ui.Appearance;

namespace ItbEditor.Services;

/// <summary>
/// What CodeEditor (taken unchanged from ItbEditor) needs from ItbEditor's ThemeService: whether the theme is dark
/// and a notification when it changes. Here the theme is applied by AppearanceService (also "System", following
/// Windows), so the event comes from WPF-UI itself.
/// </summary>
public static class ThemeService
{
    static ThemeService()
    {
        ApplicationThemeManager.Changed += (_, _) => ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    public static event EventHandler? ThemeChanged;

    public static bool IsDark => ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
}
