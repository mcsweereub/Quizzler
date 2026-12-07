using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Quizzler.Ai;

namespace Quizzler.Web;

/// <summary>
/// The theme chosen in MyHub, so the page looks like the rest of the hub. MyHub's iframe contract doesn't pass a theme,
/// so this reads the "Theme" section of MyHub's config.json (read-only; MYHUB_DATA in a Debug MyHub), the same values
/// MyHub's own ThemeService turns into brushes. Every value is validated before it reaches the page.
/// </summary>
public static partial class HubTheme
{
    private static (string Path, DateTime Stamp, ThemeDto? Theme) _cache;
    private static readonly object Gate = new();

    /// <summary>The current theme, or null when MyHub isn't installed or its config can't be read (the page keeps its own look).</summary>
    public static ThemeDto? Current(string? configPath = null)
    {
        var path = configPath ?? HubPaths.ConfigFile;
        DateTime stamp;
        try
        {
            stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        lock (Gate)
        {
            if (_cache.Path == path && _cache.Stamp == stamp) return _cache.Theme;
            var theme = stamp == DateTime.MinValue ? null : Read(path);
            _cache = (path, stamp, theme);
            return theme;
        }
    }

    public static ThemeDto? Read(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("Theme", out var t) && t.ValueKind == JsonValueKind.Object ? FromJson(t) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // MyHub's first preset (Midnight) fills anything missing or invalid, as MyHub itself would.
    public static ThemeDto FromJson(JsonElement t)
    {
        var bg = Color(t, "Background", "#0E1014");
        var accent = Color(t, "Accent", "#7C8CFF");
        var radius = Number(t, "CornerRadius", 14, 0, 30);
        return new ThemeDto(
            Mode: Luminance(bg) > 0.5 ? "light" : "dark",
            Background: bg,
            Surface: Color(t, "Surface", "#171A21"),
            SurfaceAlt: Color(t, "SurfaceAlt", "#20242E"),
            Line: Color(t, "Line", "#2A2F3B"),
            Text: Color(t, "Text", "#E9EBF1"),
            SubText: Color(t, "SubText", "#8A91A5"),
            Accent: accent,
            OnAccent: Luminance(accent) > 0.6 ? "#101216" : "#FFFFFF",
            Radius: radius,
            RadiusSmall: Math.Round(radius * 0.6),
            SurfaceOpacity: Number(t, "SurfaceOpacity", 1, 0.2, 1),
            Font: Font(t));
    }

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex Hex();

    // Font names only: letters, digits, spaces and a few punctuation marks (it ends up in a CSS font-family).
    [GeneratedRegex(@"^[\p{L}\p{N} ._-]{1,60}$")]
    private static partial Regex FontName();

    private static string Color(JsonElement t, string name, string fallback)
    {
        var s = t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
        if (s is { Length: 6 } && !s.StartsWith('#')) s = "#" + s;
        return s is not null && Hex().IsMatch(s) ? s.ToUpperInvariant() : fallback;
    }

    private static double Number(JsonElement t, string name, double fallback, double min, double max) =>
        t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d)
            ? Math.Clamp(d, min, max)
            : fallback;

    private static string Font(JsonElement t)
    {
        var s = t.TryGetProperty("FontFamily", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;
        return s is not null && FontName().IsMatch(s) ? s : "Segoe UI";
    }

    private static double Luminance(string hex)
    {
        int C(int i) => int.Parse(hex.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (0.2126 * C(1) + 0.7152 * C(3) + 0.0722 * C(5)) / 255.0;
    }
}

/// <summary>MyHub's theme as the page applies it (CSS variables). <see cref="Mode"/>: "dark" or "light", from the background.</summary>
public sealed record ThemeDto(
    string Mode,
    string Background,
    string Surface,
    string SurfaceAlt,
    string Line,
    string Text,
    string SubText,
    string Accent,
    string OnAccent,
    double Radius,
    double RadiusSmall,
    double SurfaceOpacity,
    string Font);
