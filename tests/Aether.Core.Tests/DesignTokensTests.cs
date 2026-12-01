using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Aether.Core.Tests.TestSupport;
using Xunit;

namespace Aether.Core.Tests;

public class DesignTokensTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly HashSet<string> KnownBuiltIns =
    [
        "SymbolThemeFontFamily",
        "DefaultTextBoxStyle",
        "DefaultMenuFlyoutItemStyle",
        "DefaultMenuFlyoutSubItemStyle",
        "DefaultToggleMenuFlyoutItemStyle",
        "DefaultToggleSwitchStyle",
        "DefaultComboBoxStyle",
        "DefaultSliderStyle"
    ];

    // Dead legacy aliases pruned in Pass 23.2; kept here so they cannot silently return.
    private static readonly string[] PrunedLegacyAliasKeys =
    [
        "AetherPanelColor",
        "AetherPanelBrush",
        "AetherOsdColor",
        "AetherOsdBrush",
        "AetherStrokeColor",
        "AetherStrokeBrush",
        "AetherStrokeStrongColor",
        "AetherStrokeStrongBrush",
        "AetherSelectedColor",
        "AetherSelectedBrush",
        "AetherActiveColor",
        "AetherActiveBrush",
        "AetherHoverColor",
        "AetherHoverBrush",
        "AetherPressedColor",
        "AetherPressedBrush",
        "AetherSuccessColor",
        "AetherSuccessBrush",
        "AetherWarningColor",
        "AetherWarningBrush",
        "AetherNeutralDotColor",
        "AetherNeutralDotBrush",
        "AetherLetterboxFullScreenColor",
        "AetherLetterboxFullScreenBrush",
        "AetherTitleBarHeight",
        "AetherPanelCornerRadius",
        "AetherChromeShowMilliseconds",
        "AetherChromeHideMilliseconds",
        "AetherTitleTextStyle",
        "AetherPanelStyle",
        "AetherPillButtonStyle",
        "AetherSelectedPillButtonStyle",
        "AetherTransportToggleButtonStyle"
    ];

    private static XDocument LoadThemeDictionary(string fileName)
    {
        string path = RepoPath.Get("src", "Aether.App", "Theme", fileName);
        Assert.True(File.Exists(path), $"{fileName} not found at: {path}");
        return XDocument.Load(path);
    }

    private static XDocument LoadDesignTokens() => LoadThemeDictionary("DesignTokens.xaml");
    private static XDocument LoadPlayerControls() => LoadThemeDictionary("PlayerControls.xaml");
    private static XDocument LoadSettingsControls() => LoadThemeDictionary("SettingsControls.xaml");

    private static List<string> ExtractAllKeys(XDocument doc) =>
        doc.Descendants()
            .Select(e => (string?)e.Attribute(XNamespace + "Key"))
            .Where(k => !string.IsNullOrEmpty(k))
            .Cast<string>()
            .ToList();

    private static List<XElement> ThemeDictionaries(XDocument doc) =>
        doc.Descendants(XamlNamespace + "ResourceDictionary")
            .Where(d => d.Parent?.Name.LocalName == "ResourceDictionary.ThemeDictionaries")
            .ToList();

    [Fact]
    public void Every_Key_Is_Unique()
    {
        var design = LoadDesignTokens();
        var player = LoadPlayerControls();
        var settings = LoadSettingsControls();

        // Keys within each theme dictionary must be unique.
        var themeDictionaries = ThemeDictionaries(design);
        Assert.NotEmpty(themeDictionaries);

        foreach (var dict in themeDictionaries)
        {
            var dictKeys = dict.Elements()
                .Select(e => (string?)e.Attribute(XNamespace + "Key"))
                .Where(k => !string.IsNullOrEmpty(k))
                .Cast<string>()
                .ToList();

            var duplicates = dictKeys
                .GroupBy(k => k, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            Assert.Empty(duplicates);
        }

        // Root keys across DesignTokens, PlayerControls, and SettingsControls must also be globally unique.
        var allRootKeys = new[] { design, player, settings }
            .SelectMany(doc => doc.Root!.Elements()
                .Where(e => e.Name.LocalName != "ResourceDictionary.ThemeDictionaries")
                .Select(e => (string?)e.Attribute(XNamespace + "Key"))
                .Where(k => !string.IsNullOrEmpty(k))
                .Cast<string>())
            .ToList();

        var rootDuplicates = allRootKeys
            .GroupBy(k => k, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        Assert.Empty(rootDuplicates);
    }

    [Fact]
    public void Every_Color_Has_A_Matching_Brush()
    {
        var doc = LoadDesignTokens();
        var allKeys = ExtractAllKeys(doc).ToHashSet(StringComparer.Ordinal);

        var colorKeys = doc.Descendants()
            .Where(e => e.Name.LocalName == "Color" || (e.Attribute(XNamespace + "Key")?.Value.EndsWith("Color", StringComparison.Ordinal) == true))
            .Select(e => (string)e.Attribute(XNamespace + "Key")!)
            .Where(k => k.StartsWith("Aether", StringComparison.Ordinal) && k.EndsWith("Color", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(colorKeys);

        foreach (var colorKey in colorKeys)
        {
            string expectedBrushKey = colorKey[..^5] + "Brush";
            Assert.Contains(expectedBrushKey, allKeys);
        }
    }

    [Fact]
    public void Every_Resource_Reference_In_App_Xaml_Resolves_To_Token_Or_BuiltIn()
    {
        var tokenKeys = ExtractAllKeys(LoadDesignTokens()).ToHashSet(StringComparer.Ordinal);
        tokenKeys.UnionWith(ExtractAllKeys(LoadPlayerControls()));
        tokenKeys.UnionWith(ExtractAllKeys(LoadSettingsControls()));

        string appDir = RepoPath.Get("src", "Aether.App");
        var xamlFiles = Directory.GetFiles(appDir, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .ToList();

        Assert.NotEmpty(xamlFiles);

        var resourceRegex = new Regex(@"\{(?:StaticResource|ThemeResource)\s+([A-Za-z0-9_]+)\}", RegexOptions.Compiled);
        var localKeyRegex = new Regex(@"x:Key=""([A-Za-z0-9_]+)""", RegexOptions.Compiled);
        var unresolved = new List<string>();

        foreach (var xamlFile in xamlFiles)
        {
            string content = File.ReadAllText(xamlFile);
            var localKeys = localKeyRegex.Matches(content).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            var matches = resourceRegex.Matches(content);
            foreach (Match match in matches)
            {
                string key = match.Groups[1].Value;
                if (!tokenKeys.Contains(key) && !KnownBuiltIns.Contains(key) && !localKeys.Contains(key))
                {
                    unresolved.Add($"{Path.GetFileName(xamlFile)} -> {key}");
                }
            }
        }

        Assert.Empty(unresolved);
    }

    // WinUI builds a theme dictionary's entries on first use and resolves their references against the app's theme
    // then, not the dictionary's: a Light brush first read from code under Windows dark took the Dark colour (12.8).
    [Fact]
    public void Theme_Dictionaries_Hold_No_Resource_References()
    {
        var allThemeDicts = new[] { LoadDesignTokens(), LoadPlayerControls(), LoadSettingsControls() }
            .SelectMany(ThemeDictionaries);

        var references = allThemeDicts
            .SelectMany(d => d.Descendants().SelectMany(e => e.Attributes().Select(a => a.Value).Append(e.Value))
                .Where(v => v.Contains("{StaticResource", StringComparison.Ordinal) || v.Contains("{ThemeResource", StringComparison.Ordinal))
                .Select(v => $"{d.Attribute(XNamespace + "Key")?.Value}: {v}"))
            .Distinct()
            .ToList();

        Assert.Empty(references);
    }

    [Fact]
    public void Every_Themed_Brush_Matches_Its_Color()
    {
        var mismatched = new List<string>();
        foreach (var dict in ThemeDictionaries(LoadDesignTokens()))
        {
            var colors = dict.Elements(XamlNamespace + "Color")
                .ToDictionary(e => (string)e.Attribute(XNamespace + "Key")!, e => e.Value.Trim(), StringComparer.Ordinal);
            foreach (var brush in dict.Elements(XamlNamespace + "SolidColorBrush"))
            {
                string key = (string)brush.Attribute(XNamespace + "Key")!;
                if (!key.EndsWith("Brush", StringComparison.Ordinal)
                    || !colors.TryGetValue(key[..^5] + "Color", out string? color))
                {
                    continue;
                }
                if (!string.Equals((string?)brush.Attribute("Color"), color, StringComparison.OrdinalIgnoreCase))
                {
                    mismatched.Add($"{dict.Attribute(XNamespace + "Key")?.Value}: {key}");
                }
            }
        }

        Assert.Empty(mismatched);
    }

    [Fact]
    public void Pruned_Legacy_Alias_Keys_Are_Absent()
    {
        var allKeys = ExtractAllKeys(LoadDesignTokens()).ToHashSet(StringComparer.Ordinal);
        allKeys.UnionWith(ExtractAllKeys(LoadPlayerControls()));
        allKeys.UnionWith(ExtractAllKeys(LoadSettingsControls()));

        var resurrected = PrunedLegacyAliasKeys
            .Where(allKeys.Contains)
            .ToList();

        Assert.Empty(resurrected);
    }

    [Fact]
    public void Startup_DesignTokens_Does_Not_Pull_In_Heavy_Control_Templates()
    {
        var startupKeys = ExtractAllKeys(LoadDesignTokens()).ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("AetherMenuItemStyle", startupKeys);
        Assert.DoesNotContain("AetherToggleMenuItemStyle", startupKeys);
        Assert.DoesNotContain("AetherMenuSubItemStyle", startupKeys);
        Assert.DoesNotContain("AetherPlayButtonStyle", startupKeys);
        Assert.DoesNotContain("AetherIconToggleButtonStyle", startupKeys);
        Assert.DoesNotContain("AetherCustomOptionsTextBoxStyle", startupKeys);
        Assert.DoesNotContain("AetherRecentRowButtonStyle", startupKeys);
    }

    [Theory]
    [InlineData("AetherTimecodeFontSize", "14")]
    [InlineData("AetherTimecodeLineHeight", "20")]
    [InlineData("AetherSizeBadgeMaxWidth", "320")]
    public void Type_And_Badge_Tokens_Keep_Their_Values(string key, string expected)
    {
        var element = LoadDesignTokens().Descendants()
            .Single(e => (string?)e.Attribute(XNamespace + "Key") == key);

        Assert.Equal(expected, element.Value);
    }

    [Fact]
    public void Headings_Use_The_Display_Font_At_SemiBold()
    {
        var style = LoadDesignTokens().Descendants(XamlNamespace + "Style")
            .Single(e => (string?)e.Attribute(XNamespace + "Key") == "AetherSubtitleTextStyle");
        string? Setter(string property) => style.Elements(XamlNamespace + "Setter")
            .Single(e => (string?)e.Attribute("Property") == property).Attribute("Value")?.Value;

        Assert.Contains("AetherDisplayFont", Setter("FontFamily"));
        Assert.Equal("SemiBold", Setter("FontWeight"));
    }

    [Fact]
    public void PlayButton_IsBorderless_AndMenusMatchBarGlassSurface()
    {
        var playerDoc = LoadPlayerControls();
        var playStyle = playerDoc.Descendants(XamlNamespace + "Style")
            .Single(e => (string?)e.Attribute(XNamespace + "Key") == "AetherPlayButtonStyle");
        string? PlaySetter(string property) => playStyle.Elements(XamlNamespace + "Setter")
            .Single(e => (string?)e.Attribute("Property") == property).Attribute("Value")?.Value;

        Assert.Equal("0", PlaySetter("BorderThickness"));
        Assert.Equal("Transparent", PlaySetter("BorderBrush"));

        var designDoc = LoadDesignTokens();
        foreach (var dict in ThemeDictionaries(designDoc))
        {
            string? BrushColor(string key) => dict.Elements(XamlNamespace + "SolidColorBrush")
                .Single(e => (string?)e.Attribute(XNamespace + "Key") == key).Attribute("Color")?.Value;

            Assert.Equal(BrushColor("AetherSurfaceBarBrush"), BrushColor("AetherSurfaceMenuBrush"));
            Assert.Equal(BrushColor("AetherStrokeBarBrush"), BrushColor("AetherStrokeMenuBrush"));
        }

        var clipDrawer = XDocument.Load(RepoPath.Get("src", "Aether.App", "Controls", "ClipDrawer.xaml"));
        var showAll = clipDrawer.Descendants(XamlNamespace + "Button")
            .Single(e => (string?)e.Attribute(XNamespace + "Name") == "ShowAllButton");
        Assert.NotEqual("{StaticResource AetherIconButtonStyle}", (string?)showAll.Attribute("Style"));
    }
}
