using System.Text;
using System.Windows.Media;

namespace Zentwik.UI.Services;

/// <summary>颜色数学：HSL ↔ RGB 互转 + 品牌色衍生</summary>
public static class ColorMath
{
    /// <summary>RGB → HSL</summary>
    public static (double H, double S, double L) RgbToHsl(byte r, byte g, byte b)
    {
        double rd = r / 255.0, gd = g / 255.0, bd = b / 255.0;

        double max = Math.Max(rd, Math.Max(gd, bd));
        double min = Math.Min(rd, Math.Min(gd, bd));
        double l = (max + min) / 2.0;

        if (max == min)
        {
            // 灰色：色相无意义
            return (0, 0, l * 100.0);
        }

        double d = max - min;
        double s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);

        double h;
        if (max == rd) h = (gd - bd) / d + (gd < bd ? 6 : 0);
        else if (max == gd) h = (bd - rd) / d + 2;
        else h = (rd - gd) / d + 4;
        h *= 60.0;

        return (h, s * 100.0, l * 100.0);
    }

    /// <summary>HSL → RGB</summary>
    public static (byte R, byte G, byte B) HslToRgb(double h, double s, double l)
    {
        // 先把 H 归一到 [0,360)
        h = ((h % 360.0) + 360.0) % 360.0;
        s = Math.Clamp(s, 0.0, 100.0) / 100.0;
        l = Math.Clamp(l, 0.0, 100.0) / 100.0;

        double c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = l - c / 2.0;

        double rd, gd, bd;
        if (h < 60) { rd = c; gd = x; bd = 0; }
        else if (h < 120) { rd = x; gd = c; bd = 0; }
        else if (h < 180) { rd = 0; gd = c; bd = x; }
        else if (h < 240) { rd = 0; gd = x; bd = c; }
        else if (h < 300) { rd = x; gd = 0; bd = c; }
        else { rd = c; gd = 0; bd = x; }

        return (
            (byte)Math.Round((rd + m) * 255.0),
            (byte)Math.Round((gd + m) * 255.0),
            (byte)Math.Round((bd + m) * 255.0));
    }

    /// <summary>品牌色（twik）衍生算法</summary>
    public static Color DeriveBrandColor(Color accent, bool isDark)
    {
        var (h, s, l) = RgbToHsl(accent.R, accent.G, accent.B);

        double nh = (h + 20.0) % 360.0;
        double ns = Math.Min(100.0, s + 15.0);
        double nl = isDark ? Math.Min(100.0, l + 20.0) : Math.Max(0.0, l - 20.0);

        var (r, g, b) = HslToRgb(nh, ns, nl);
        return Color.FromRgb(r, g, b);
    }

    /// <summary>派生品牌色的三层调色板（主色 / 中间调 / 高光）</summary>
    public static (Color Main, Color Mid, Color Light) DeriveBrandPalette(Color brand)
    {
        var (h, s, l) = RgbToHsl(brand.R, brand.G, brand.B);

        // 中间调：压暗到主色的 72%
        var (mr, mg, mb) = HslToRgb(h, s, l * 0.72);

        // 高光：略提亮但明显比主色亮
        var (lr, lg, lb) = HslToRgb(h, Math.Min(100.0, s * 0.55), Math.Min(100.0, l * 0.92 + 6.0));

        return (
            brand,
            Color.FromRgb(mr, mg, mb),
            Color.FromRgb(lr, lg, lb)
        );
    }

    /// <summary>解析 HEX</summary>
    public static bool TryParseHex(string? text, out Color color)
    {
        color = Colors.Black;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string s = text.Trim();
        if (s.StartsWith('#')) s = s[1..];

        if (s.Length == 3)
        {
            // #RGB → #RRGGBB
            s = string.Concat(s[0], s[0], s[1], s[1], s[2], s[2]);
        }

        if (s.Length != 6) return false;

        if (!int.TryParse(s, System.Globalization.NumberStyles.HexNumber,
                          System.Globalization.CultureInfo.InvariantCulture, out int value))
        {
            return false;
        }

        color = Color.FromRgb(
            (byte)((value >> 16) & 0xFF),
            (byte)((value >> 8) & 0xFF),
            (byte)(value & 0xFF));
        return true;
    }

    /// <summary>格式化为 #RRGGBB 大写</summary>
    public static string ToHex(Color color)
    {
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }
}
