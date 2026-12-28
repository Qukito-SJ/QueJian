using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace QueJian.Services;

public static class ThemeManager
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsDarkMode { get; private set; } = true;

    public static event Action<bool>? ThemeChanged;

    public static void ApplyTheme(bool isDark)
    {
        IsDarkMode = isDark;
        var app = Application.Current;
        if (app == null) return;

        var targetUri = new Uri(
            isDark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml",
            UriKind.Relative);

        var merged = app.Resources.MergedDictionaries;
        var existingTheme = merged.FirstOrDefault(d =>
            d.Source != null &&
            (d.Source.OriginalString.Contains("DarkTheme.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.Contains("LightTheme.xaml", StringComparison.OrdinalIgnoreCase)));

        var newDict = new ResourceDictionary { Source = targetUri };
        if (existingTheme != null)
        {
            int idx = merged.IndexOf(existingTheme);
            merged[idx] = newDict;
        }
        else
        {
            merged.Insert(0, newDict);
        }

        foreach (Window win in app.Windows)
        {
            ApplyWindowTitleBarTheme(win, isDark);
        }

        ThemeChanged?.Invoke(isDark);
    }

    public static void ApplyWindowTitleBarTheme(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int val = isDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref val, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows versions that do not support immersive dark mode attribute.
        }
    }
}
