using Aether.Core.Playback;
using Microsoft.UI.Xaml;

namespace Aether_App;

/// <summary>
/// Looks up design tokens for a given theme. Application.Current.Resources always resolves against the Windows
/// theme, so code that picks colours must come through here to follow the in-app choice or a forced-dark surface.
/// </summary>
public static class ThemeTokens
{
    private static readonly Dictionary<(string Theme, string Key), object> Cache = [];
    private static Windows.UI.ViewManagement.UISettings? s_system;

    /// <summary>
    /// The theme the user's Appearance choice gives right now: Light or Dark as picked (OLED uses Dark), or Windows'
    /// own when on Auto. Read from the setting rather than from an element's ActualTheme, which can still show the old
    /// theme just after the choice changes, and Application.RequestedTheme, which stays at what Windows was at launch.
    /// </summary>
    public static ElementTheme AppTheme => App.Settings.Current.Theme switch
    {
        ThemeModes.Light => ElementTheme.Light,
        ThemeModes.Dark or ThemeModes.Oled => ElementTheme.Dark,
        _ => IsLight((s_system ??= new Windows.UI.ViewManagement.UISettings()).GetColorValue(Windows.UI.ViewManagement.UIColorType.Background))
            ? ElementTheme.Light
            : ElementTheme.Dark,
    };

    /// <summary>True when Appearance is set to pure-black OLED Dark.</summary>
    public static bool IsOled => ThemeModes.IsOled(App.Settings.Current.Theme);

    private static bool IsLight(Windows.UI.Color background) => background.R + background.G + background.B > 382;

    public static T Get<T>(FrameworkElement element, string key) => Get<T>(element.ActualTheme, key);

    public static T Get<T>(ElementTheme theme, string key)
    {
        if (theme == ElementTheme.Default)
        {
            theme = Application.Current.RequestedTheme == ApplicationTheme.Light ? ElementTheme.Light : ElementTheme.Dark;
        }
        string name = theme == ElementTheme.Light ? "Light" : "Dark";
        if (Cache.TryGetValue((name, key), out object? cached))
        {
            return (T)cached;
        }
        if (TryFind(Application.Current.Resources, name, key, out object? value))
        {
            Cache[(name, key)] = value!;
            return (T)value!;
        }
        return (T)Application.Current.Resources[key];
    }

    /// <summary>Looks up a resource inside a named theme dictionary (<c>"Dark"</c>, <c>"Default"</c>, <c>"Light"</c>).</summary>
    public static bool TryGetByThemeKey<T>(string themeKey, string key, out T? result)
    {
        if (Cache.TryGetValue((themeKey, key), out object? cached) && cached is T typedCached)
        {
            result = typedCached;
            return true;
        }
        if (TryFind(Application.Current.Resources, themeKey, key, out object? value) && value is T typed)
        {
            Cache[(themeKey, key)] = value!;
            result = typed;
            return true;
        }
        result = default;
        return false;
    }

    // Searches merged dictionaries in reverse order (matching WinUI's last-dictionary-wins precedence) so Aether's
    // own DesignTokens.xaml resolves immediately without materializing XamlControlsResources's large theme tables.
    private static bool TryFind(ResourceDictionary dictionary, string theme, string key, out object? value)
    {
        IList<ResourceDictionary> merged = dictionary.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            if (TryFind(merged[i], theme, key, out value))
            {
                return true;
            }
        }
        if (dictionary.ThemeDictionaries.TryGetValue(theme, out object? themed)
            && themed is ResourceDictionary themeDictionary
            && themeDictionary.TryGetValue(key, out value))
        {
            return true;
        }
        value = null;
        return false;
    }
}
