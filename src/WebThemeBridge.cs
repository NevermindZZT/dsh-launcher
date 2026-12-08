using System.Drawing;
using System.Text.Json;
using Microsoft.Web.WebView2.WinForms;

namespace DshLauncher;

/// <summary>
/// 将当前 dsh 页面或系统调色板同步为隔离 WebView2 窗口的设计令牌（无 !important 样式覆盖）。
/// </summary>
internal static class WebThemeBridge
{
    public static void Apply(WebView2 web, ThemeHelper.Palette palette)
    {
        var core = web.CoreWebView2;
        if (core == null) return;

        var isDark = palette.WindowBack.GetBrightness() < 0.55f;
        var surface = isDark
            ? ThemeHelper.Lighten(palette.WindowBack, 7)
            : Color.White;
        var surface2 = isDark
            ? ThemeHelper.Lighten(palette.Surface, 9)
            : ThemeHelper.Darken(palette.Surface, 6);
        var hover = isDark
            ? ThemeHelper.Lighten(palette.Surface, 18)
            : ThemeHelper.Darken(palette.Surface, 11);

        var payload = JsonSerializer.Serialize(new
        {
            background = Css(palette.WindowBack),
            surface = Css(surface),
            surface2 = Css(surface2),
            surfaceAlt = Css(palette.SurfaceAlt),
            hover = Css(hover),
            text = Css(palette.Text),
            muted = Css(palette.MutedText),
            border = Css(palette.Border),
            accent = Css(palette.Accent),
            accentText = Css(ThemeHelper.ContrastingText(palette.Accent)),
            danger = isDark ? "#f87171" : "#dc2626",
            success = isDark ? "#4ade80" : "#16a34a",
            warning = isDark ? "#fbbf24" : "#d97706",
            dark = isDark,
        });

        var script = """
(function(){
  var t = __THEME__;
  var scheme = t.dark ? 'dark' : 'light';
  var root = document.documentElement;
  var vars = {
    '--bg': t.background,
    '--bg-glow': 'color-mix(in srgb, ' + t.accent + ' ' + (t.dark ? '11%' : '8%') + ', transparent)',
    '--surface': t.surface,
    '--surface-2': t.surface2,
    '--surfaceAlt': t.surfaceAlt,
    '--surface-hover': t.hover,
    '--text': t.text,
    '--text-muted': t.muted,
    '--muted': t.muted,
    '--border': 'color-mix(in srgb, ' + t.text + ' ' + (t.dark ? '10%' : '12%') + ', transparent)',
    '--border-strong': 'color-mix(in srgb, ' + t.text + ' ' + (t.dark ? '18%' : '22%') + ', transparent)',
    '--inner-highlight': t.dark ? 'rgba(255,255,255,.045)' : 'rgba(255,255,255,.75)',
    '--shadow-card': t.dark ? '0 8px 24px rgba(0,0,0,.22)' : '0 4px 16px rgba(15,23,42,.06)',
    '--accent': t.accent,
    '--accent-text': t.accentText,
    '--accent-soft': 'color-mix(in srgb, ' + t.accent + ' 15%, transparent)',
    '--danger': t.danger,
    '--danger-soft': 'color-mix(in srgb, ' + t.danger + ' 14%, transparent)',
    '--success': t.success,
    '--success-soft': 'color-mix(in srgb, ' + t.success + ' 14%, transparent)',
    '--warning': t.warning,
    '--warning-soft': 'color-mix(in srgb, ' + t.warning + ' 14%, transparent)',
    '--dsh-launcher-bg': t.background,
    '--dsh-launcher-fg': t.text,
    '--dsh-launcher-accent': t.accent
  };
  Object.keys(vars).forEach(function(k){ root.style.setProperty(k, vars[k]); });
  root.style.colorScheme = scheme;
  var old = document.getElementById('dsh-launcher-theme-bridge');
  if (old) old.remove();
})();
""".Replace("__THEME__", payload, StringComparison.Ordinal);

        _ = core.ExecuteScriptAsync(script);
    }

    private static string Css(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
