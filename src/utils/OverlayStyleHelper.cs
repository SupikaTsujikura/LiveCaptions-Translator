using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

using LiveCaptionsTranslator.models;
using ColorEnum = LiveCaptionsTranslator.Utils.Color;

namespace LiveCaptionsTranslator.utils
{
    public record ThemePreset(
        string Id,
        string NameZh,
        string NameEn,
        string[] GradientStops,
        string OrigColorHex,
        string GlowColorHex);

    public static class OverlayStyleHelper
    {
        public static readonly List<ThemePreset> Presets =
        [
            new("Solid", "纯色（跟随调色盘）", "Solid (Palette)", [], "#E6FFFFFF", "#66FFFFFF"),
            new("KouhakuGold", "✨ 红白流金渐变", "Kouhaku Gold", ["#FFF6C8", "#FFB84D", "#FF6B8B"], "#FFF0D8", "#FFB84D"),
            new("SakuraNeon", "🌸 樱花霓虹渐变", "Sakura Neon", ["#FFB3E6", "#D9A7FF", "#8BE9FD"], "#FDE8F7", "#FF9CE3"),
            new("AuroraCyber", "🌌 极光赛博渐变", "Aurora Cyber", ["#72F6FF", "#8FA8FF", "#FF85E4"], "#E2F7FF", "#72F6FF"),
            new("SunsetGlow", "🌅 晚霞落日渐变", "Sunset Glow", ["#FFE58F", "#FF9E64", "#FF6584"], "#FFF0E0", "#FF9E64"),
            new("MintIce", "💎 冰川薄荷渐变", "Mint Ice", ["#C6FFF2", "#6AE3FF", "#7AA8FF"], "#E5FFF9", "#6AE3FF"),
            new("CrimsonStage", "🔥 红组绯红渐变", "Red Team Crimson", ["#FFF0F3", "#FF8FA3", "#FF4D6D"], "#FFE3E8", "#FF4D6D"),
            new("StarlightBlue", "❄️ 白组星河渐变", "White Team Starlight", ["#FFFFFF", "#ADE8F4", "#48CAE4"], "#EBF9FC", "#48CAE4"),
            new("CustomGradient", "🎨 自定义双色渐变", "Custom Gradient", [], "#F0F4F8", "#90E0EF")
        ];

        public static readonly string[] PreferredFonts =
        [
            "Noto Sans SC",
            "Noto Serif SC",
            "Source Han Serif SC",
            "Microsoft YaHei UI",
            "Yu Gothic UI",
            "Yu Mincho",
            "UD Digi Kyokasho NK",
            "HYZhongHei",
            "Meiryo UI",
            "YouYuan",
            "STKaiti",
            "STXingkai",
            "SimHei",
            "DengXian"
        ];

        public static List<string> GetOrderedSystemFonts()
        {
            var installed = Fonts.SystemFontFamilies
                .Select(f => f.Source)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var result = new List<string>();
            foreach (var pref in PreferredFonts)
            {
                var match = installed.FirstOrDefault(x => string.Equals(x, pref, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    result.Add(match);
                    installed.Remove(match);
                }
            }

            result.AddRange(installed.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            return result;
        }

        /// <summary>
        /// Pairs Chinese font with matching Japanese fallback so Japanese Kana/Kanji render authentically.
        /// </summary>
        public static FontFamily BuildFontFamily(string? fontName, bool forJapaneseOriginal = false)
        {
            string primary = string.IsNullOrWhiteSpace(fontName) ? "Microsoft YaHei UI" : fontName.Trim();
            if (forJapaneseOriginal)
            {
                if (primary.Contains("Serif", StringComparison.OrdinalIgnoreCase) ||
                    primary.Contains("Mincho", StringComparison.OrdinalIgnoreCase) ||
                    primary.Contains("Song", StringComparison.OrdinalIgnoreCase) ||
                    primary.Contains("Kai", StringComparison.OrdinalIgnoreCase))
                {
                    return new FontFamily($"Noto Serif JP, Yu Mincho, {primary}, Meiryo UI");
                }
                if (primary.Contains("Kyokasho", StringComparison.OrdinalIgnoreCase) ||
                    primary.Contains("Meiryo", StringComparison.OrdinalIgnoreCase) ||
                    primary.Contains("Yu ", StringComparison.OrdinalIgnoreCase) ||
                    primary.Contains("JP", StringComparison.OrdinalIgnoreCase))
                {
                    return new FontFamily($"{primary}, Noto Sans JP, Meiryo UI");
                }
                return new FontFamily($"Noto Sans JP, {primary}, Yu Gothic UI, Meiryo UI");
            }

            return new FontFamily($"{primary}, Noto Sans SC, Microsoft YaHei UI");
        }

        public static Brush CreateTranslationBrush(OverlayWindowState state, SolidColorBrush fallbackSolid, bool isLatest)
        {
            string theme = state.TextTheme ?? "Solid";
            if (string.Equals(theme, "Solid", StringComparison.OrdinalIgnoreCase))
            {
                return isLatest ? fallbackSolid : CloneWithOpacity(fallbackSolid, 0.90);
            }

            if (string.Equals(theme, "CustomGradient", StringComparison.OrdinalIgnoreCase))
            {
                var c1 = ParseColor(state.CustomGradientStart, System.Windows.Media.Colors.HotPink);
                var c2 = ParseColor(state.CustomGradientEnd, System.Windows.Media.Colors.Cyan);
                return MakeHorizontalGradient([c1, c2]);
            }

            var preset = Presets.FirstOrDefault(p => string.Equals(p.Id, theme, StringComparison.OrdinalIgnoreCase));
            if (preset == null || preset.GradientStops.Length == 0)
                return fallbackSolid;

            var colors = preset.GradientStops
                .Select(hex => ParseColor(hex, System.Windows.Media.Colors.White))
                .ToArray();
            return MakeHorizontalGradient(colors);
        }

        public static Brush CreateOriginalBrush(OverlayWindowState state, SolidColorBrush fallbackSolid)
        {
            string theme = state.TextTheme ?? "Solid";
            if (string.Equals(theme, "Solid", StringComparison.OrdinalIgnoreCase))
                return fallbackSolid;

            var preset = Presets.FirstOrDefault(p => string.Equals(p.Id, theme, StringComparison.OrdinalIgnoreCase));
            if (preset != null)
                return new SolidColorBrush(ParseColor(preset.OrigColorHex, System.Windows.Media.Colors.WhiteSmoke));

            return Brushes.WhiteSmoke;
        }

        public static Brush CreateSmartStrokeBrush(OverlayWindowState state, SolidColorBrush fallbackSolid)
        {
            if (string.Equals(state.TextTheme, "Solid", StringComparison.OrdinalIgnoreCase))
            {
                var c = fallbackSolid.Color;
                double lum = 0.299 * c.R + 0.587 * c.G + 0.114 * c.B;
                return lum < 90 ? Brushes.White : Brushes.Black;
            }
            return new SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 10, 12, 18));
        }

        public static Effect? CreateTextEffect(OverlayWindowState state, SolidColorBrush fallbackSolid, bool isLatest)
        {
            string mode = state.TextEffect ?? "Shadow";
            if (string.Equals(mode, "None", StringComparison.OrdinalIgnoreCase))
                return null;

            if (string.Equals(mode, "Glow", StringComparison.OrdinalIgnoreCase))
            {
                var glowColor = ResolveGlowColor(state, fallbackSolid);
                return new DropShadowEffect
                {
                    Color = glowColor,
                    Direction = 0,
                    ShadowDepth = 0,
                    BlurRadius = isLatest ? 14 : 7,
                    Opacity = isLatest ? 0.90 : 0.45
                };
            }

            // Default: crisp soft concert broadcast drop shadow
            var shadowColor = System.Windows.Media.Colors.Black;
            if (string.Equals(state.TextTheme, "Solid", StringComparison.OrdinalIgnoreCase) &&
                state.FontColor == ColorEnum.Black)
            {
                shadowColor = System.Windows.Media.Colors.White;
            }

            return new DropShadowEffect
            {
                Color = shadowColor,
                Direction = 315,
                ShadowDepth = isLatest ? 2.0 : 1.5,
                BlurRadius = isLatest ? 6.0 : 4.0,
                Opacity = 0.85
            };
        }

        public static string GetNextThemeId(string? currentId)
        {
            // Exclude CustomGradient from quick-cycle unless already on it; include all curated presets + Solid
            var cycle = Presets.Where(p => p.Id != "CustomGradient").Select(p => p.Id).ToList();
            int idx = cycle.FindIndex(id => string.Equals(id, currentId, StringComparison.OrdinalIgnoreCase));
            return cycle[(idx + 1) % cycle.Count];
        }

        public static string GetNextQuickFont(string? currentFont)
        {
            var quick = GetOrderedSystemFonts().Take(8).ToList();
            if (quick.Count == 0) return "Microsoft YaHei UI";
            int idx = quick.FindIndex(f => string.Equals(f, currentFont, StringComparison.OrdinalIgnoreCase));
            return quick[(idx + 1) % quick.Count];
        }

        private static System.Windows.Media.Color ResolveGlowColor(OverlayWindowState state, SolidColorBrush fallbackSolid)
        {
            string theme = state.TextTheme ?? "Solid";
            if (string.Equals(theme, "CustomGradient", StringComparison.OrdinalIgnoreCase))
                return ParseColor(state.CustomGradientStart, System.Windows.Media.Colors.Cyan);

            var preset = Presets.FirstOrDefault(p => string.Equals(p.Id, theme, StringComparison.OrdinalIgnoreCase));
            if (preset != null && !string.Equals(theme, "Solid", StringComparison.OrdinalIgnoreCase))
                return ParseColor(preset.GlowColorHex, System.Windows.Media.Colors.White);

            return fallbackSolid.Color;
        }

        private static LinearGradientBrush MakeHorizontalGradient(System.Windows.Media.Color[] colors)
        {
            var stops = new GradientStopCollection();
            if (colors.Length == 1)
            {
                stops.Add(new GradientStop(colors[0], 0));
                stops.Add(new GradientStop(colors[0], 1));
            }
            else
            {
                for (int i = 0; i < colors.Length; i++)
                    stops.Add(new GradientStop(colors[i], (double)i / (colors.Length - 1)));
            }
            var brush = new LinearGradientBrush(stops, new Point(0, 0.2), new Point(1, 0.8));
            brush.Freeze();
            return brush;
        }

        private static Brush CloneWithOpacity(SolidColorBrush src, double opacity)
        {
            var c = src.Color;
            var b = new SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)(c.A * opacity), c.R, c.G, c.B));
            b.Freeze();
            return b;
        }

        public static System.Windows.Media.Color ParseColor(string? hex, System.Windows.Media.Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex))
                return fallback;
            try
            {
                string s = hex.Trim();
                if (!s.StartsWith("#")) s = "#" + s;
                return (System.Windows.Media.Color)ColorConverter.ConvertFromString(s);
            }
            catch
            {
                return fallback;
            }
        }
    }
}
