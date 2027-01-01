using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace Nexus;

public record NexusTheme(
    string Id,
    string Name,
    string WindowBgStart,
    string WindowBgEnd,
    string CardTop,
    string CardBottom,
    string PanelBorder,
    string Accent,
    string TextPrimary,
    string TextMuted,
    string Surface = "#11151D",
    string SurfaceRaised = "#171C26"
);

public static class ThemeManager
{
    public static string ThemesDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NEXUS", "themes");

    public static readonly NexusTheme DefaultTheme = new(
        "default",
        "Graphite, Slate і Blue",
        "#151D29",
        "#0D1118",
        "#171F2B",
        "#121923",
        "#293544",
        "#91A8FF",
        "#EEF1F7",
        "#929BAB"
    );

    // id, name, window glow, window, card top, card bottom, border, accent, text, muted text, surface, raised surface
    static readonly NexusTheme[] BuiltIn =
    {
        new("violet-night", "Фіолетова ніч", "#1B1745", "#05060F", "#12142B", "#0C0E1F", "#272B52", "#A66BFF", "#EEF0FA", "#8B90B8", "#0C0F1F", "#151933"),
        new("aurora", "Північне сяйво", "#0E3A36", "#050D12", "#0F2227", "#0A171C", "#1F4046", "#3CF2C0", "#E9FBF7", "#86AAA8", "#0A161B", "#122429"),
        new("ocean", "Глибокий океан", "#0E3158", "#040B17", "#0F2036", "#0A1728", "#1F3A5C", "#3DB8FF", "#EAF4FF", "#89A3C2", "#0A1626", "#112238"),
        new("forest", "Нічний ліс", "#1C3522", "#080F0A", "#16241A", "#101B13", "#2C4433", "#8FD16A", "#EEF6EA", "#93A88F", "#0F1912", "#18261C"),
        new("sunset", "Захід сонця", "#4A1F35", "#120810", "#261522", "#1A0F19", "#4A2A3E", "#FF8A65", "#FFF0EC", "#BC99A4", "#1A0E17", "#281724"),
        new("oled", "Чорний OLED", "#000000", "#000000", "#0A0A0A", "#050505", "#242424", "#E8E8E8", "#F5F5F5", "#8C8C8C", "#000000", "#111111"),
        new("obsidian-brass", "Обсидіан і латунь", "#2B2620", "#0B0B0C", "#1E1B18", "#121110", "#3B342C", "#D8B47A", "#EDEAE4", "#A39A8E", "#141210", "#201D19"),
    };

    public static List<NexusTheme> LoadAll()
    {
        Directory.CreateDirectory(ThemesDir);
        var list = BuiltIn.Prepend(DefaultTheme).Select(t => t with { Name = Localization.T(t.Name) }).ToList();
        foreach (var file in Directory.EnumerateFiles(ThemesDir, "*.json").OrderBy(f => f))
        {
            try
            {
                var t = JsonSerializer.Deserialize<NexusTheme>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (t == null || string.IsNullOrWhiteSpace(t.Name)) continue;
                var loaded = t with { Id = Path.GetFileNameWithoutExtension(file), Name = Localization.T(t.Name) };
                // A file with the name of a built-in theme replaces it.
                var at = list.FindIndex(x => string.Equals(x.Id, loaded.Id, StringComparison.OrdinalIgnoreCase));
                if (at >= 0) list[at] = loaded;
                else list.Add(loaded);
            }
            catch { }
        }
        return list;
    }

    public static string CreateSampleTheme()
    {
        Directory.CreateDirectory(ThemesDir);
        var path = Path.Combine(ThemesDir, "obsidian-brass.json");
        var sample = new NexusTheme(
            "obsidian-brass",
            Localization.T("Обсидіан і латунь"),
            "#2B2620",
            "#0B0B0C",
            "#1E1B18",
            "#121110",
            "#3B342C",
            "#D8B47A",
            "#EDEAE4",
            "#A39A8E"
        );
        File.WriteAllText(path, JsonSerializer.Serialize(sample, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    public static void Apply(string themeId, string? accentOverride = null)
    {
        var theme = LoadAll().FirstOrDefault(t => string.Equals(t.Id, themeId, StringComparison.OrdinalIgnoreCase)) ?? DefaultTheme;
        var res = Application.Current.Resources;

        SetBrush(res, "WindowBg", Radial(theme.WindowBgStart, theme.WindowBgEnd));
        SetBrush(res, "Card", Vertical(theme.CardTop, theme.CardBottom));
        SetColorBrush(res, "PanelBorder", theme.PanelBorder);
        SetColorBrush(res, "Surface", theme.Surface);
        SetColorBrush(res, "SurfaceRaised", theme.SurfaceRaised);
        SetColorBrush(res, "TextPrimary", theme.TextPrimary);
        SetColorBrush(res, "TextMuted", theme.TextMuted);

        var accentHex = string.IsNullOrWhiteSpace(accentOverride) || theme.Id != "default" ? theme.Accent : accentOverride;
        SetColorBrush(res, "Accent", accentHex);
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(accentHex);
            res["AccentSoft"] = new SolidColorBrush(Color.FromArgb(64, c.R, c.G, c.B));
        }
        catch { }
    }

    static void SetBrush(ResourceDictionary res, string key, Brush brush) => res[key] = brush;

    static void SetColorBrush(ResourceDictionary res, string key, string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            res[key] = new SolidColorBrush(c);
        }
        catch { }
    }

    static RadialGradientBrush Radial(string startHex, string endHex)
    {
        var b = new RadialGradientBrush
        {
            Center = new Point(0.46, 0.05),
            GradientOrigin = new Point(0.46, 0.05),
            RadiusX = 0.72,
            RadiusY = 0.82
        };
        try
        {
            b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(startHex), 0));
            b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(endHex), 1));
        }
        catch
        {
            b.GradientStops.Add(new GradientStop(Color.FromRgb(37, 45, 56), 0));
            b.GradientStops.Add(new GradientStop(Color.FromRgb(12, 14, 16), 1));
        }
        return b;
    }

    static LinearGradientBrush Vertical(string topHex, string bottomHex)
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        try
        {
            b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(topHex), 0));
            b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(bottomHex), 1));
        }
        catch
        {
            b.GradientStops.Add(new GradientStop(Color.FromRgb(27, 32, 39), 0));
            b.GradientStops.Add(new GradientStop(Color.FromRgb(18, 21, 26), 1));
        }
        return b;
    }
}
