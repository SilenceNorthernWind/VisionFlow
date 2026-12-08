using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using VisionFlow.Data.Storage;

namespace VisionFlow.UI.Services;

public enum AppTheme
{
    System,
    Dark,
    Light
}

/// <summary>
/// 主题服务：支持跟随系统深浅色，或手动固定深色/浅色。
/// 通过修改 ResourceDictionary 中画刷的 Color 让使用了 StaticResource 的界面即时生效。
/// </summary>
public sealed class ThemeService
{
    private const string ThemeFileName = "ui.theme";
    private const string LightThemeUri = "pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Light.xaml";
    private const string DarkThemeUri = "pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesignTheme.Dark.xaml";

    private static readonly IReadOnlyDictionary<string, string> DarkPalette = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AppBackgroundBrush"] = "#FF1B2229",
        ["PanelBrush"] = "#FF232C34",
        ["PanelAltBrush"] = "#FF2A343D",
        ["CardBrush"] = "#FF303B45",
        ["InputBrush"] = "#FF1F272E",
        ["AppBorderBrush"] = "#FF3D4A54",
        ["AccentBrush"] = "#FF5BD8E8",
        ["AccentDimBrush"] = "#FF2F9AA8",
        ["TextPrimaryBrush"] = "#FFF3F7FA",
        ["TextSecondaryBrush"] = "#FFC3D0D9",
        ["TextMutedBrush"] = "#FF9BABB6",
        ["NodeBrush"] = "#FF2A353E",
        ["NodeBorderBrush"] = "#FF45535E",
        ["ChromeBrush"] = "#FF202A31",
        ["CanvasBackdropBrush"] = "#FF192128",
        ["GraphGridDotBrush"] = "#FF38444E",
        ["SplitterBrush"] = "#FF2A353D",
        ["NavBackgroundBrush"] = "#FF1F272E",
        ["OverlayBrush"] = "#99192128",
        ["PortRingBrush"] = "#FF192128",
        ["ProgressTrackBrush"] = "#FF36434C",
        ["EmptyIconBrush"] = "#FF52646F",
        ["BrandIconForegroundBrush"] = "#FF04232A",
        ["ImageBackdropBrush"] = "#FF151C21",
        ["BrandBadgeBrush"] = "#FF1E353C",
        ["HoverBrush"] = "#FF2A3640",
        ["NavHoverBrush"] = "#FF2A3640",
        ["NavSelectedBrush"] = "#FF33424D",
        ["PaletteHoverBrush"] = "#FF2C3A44",
        ["DataGridAltRowBrush"] = "#FF27313A",
        ["DataGridLineBrush"] = "#FF36434C",
        ["MutedChipBackgroundBrush"] = "#FF2A343D",
        ["DataGridHeaderBrush"] = "#FF2A343D"
    };

    private static readonly IReadOnlyDictionary<string, string> LightPalette = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["AppBackgroundBrush"] = "#FFFFFFFF",
        ["PanelBrush"] = "#FFFFFFFF",
        ["PanelAltBrush"] = "#FFF7F9FA",
        ["CardBrush"] = "#FFFFFFFF",
        ["InputBrush"] = "#FFFFFFFF",
        ["AppBorderBrush"] = "#FFD2DCE2",
        ["AccentBrush"] = "#FF008C9C",
        ["AccentDimBrush"] = "#FF007A88",
        ["TextPrimaryBrush"] = "#FF1B2529",
        ["TextSecondaryBrush"] = "#FF4F616B",
        ["TextMutedBrush"] = "#FF77888F",
        ["NodeBrush"] = "#FFFFFFFF",
        ["NodeBorderBrush"] = "#FFC9D5DC",
        ["ChromeBrush"] = "#FFFFFFFF",
        ["CanvasBackdropBrush"] = "#FFFFFFFF",
        ["GraphGridDotBrush"] = "#FFD7E1E6",
        ["SplitterBrush"] = "#FFDCE4E8",
        ["NavBackgroundBrush"] = "#FFFFFFFF",
        ["OverlayBrush"] = "#B3F2F5F7",
        ["PortRingBrush"] = "#FFFFFFFF",
        ["ProgressTrackBrush"] = "#FFE1E9ED",
        ["EmptyIconBrush"] = "#FFB3C1C8",
        ["BrandIconForegroundBrush"] = "#FF04232A",
        ["ImageBackdropBrush"] = "#FFFFFFFF",
        ["BrandBadgeBrush"] = "#FFE0F3F6",
        ["HoverBrush"] = "#FFEFF4F6",
        ["NavHoverBrush"] = "#FFEDF3F5",
        ["NavSelectedBrush"] = "#FFE2F2F4",
        ["PaletteHoverBrush"] = "#FFEDF4F6",
        ["DataGridAltRowBrush"] = "#FFF7FAFB",
        ["DataGridLineBrush"] = "#FFE3EAEE",
        ["MutedChipBackgroundBrush"] = "#FFF0F4F6",
        ["DataGridHeaderBrush"] = "#FFF7F9FA"
    };

    private ResourceDictionary? _materialDesignTheme;
    private bool _initialized;

    public ThemeService()
    {
        Mode = LoadMode();
    }

    public AppTheme Mode { get; private set; }

    public bool IsDark { get; private set; } = true;

    public event EventHandler? ThemeChanged;

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        var resources = Application.Current?.Resources;
        if (resources is not null)
        {
            _materialDesignTheme = resources.MergedDictionaries.FirstOrDefault(
                d => d.Source?.OriginalString.Contains("MaterialDesignTheme.", StringComparison.OrdinalIgnoreCase) == true);
        }

        Apply(Mode == AppTheme.System ? DetectSystemDark() : Mode == AppTheme.Dark);

        try
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch
        {
            // 某些受限环境下无法订阅系统事件，静默忽略。
        }
    }

    public void SetMode(AppTheme mode)
    {
        Mode = mode;
        SaveMode(mode);
        Apply(mode == AppTheme.System ? DetectSystemDark() : mode == AppTheme.Dark);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Mode != AppTheme.System) return;

        var systemDark = DetectSystemDark();
        if (systemDark == IsDark) return;

        Application.Current?.Dispatcher.Invoke(() => Apply(systemDark));
    }

    private void Apply(bool dark)
    {
        IsDark = dark;
        var palette = dark ? DarkPalette : LightPalette;

        foreach (var pair in palette)
        {
            SetBrush(pair.Key, pair.Value);
        }

        RebuildGraphGridBrush(palette);

        SwapMaterialDesignTheme(dark);
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void SetBrush(string key, string colorText)
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return;
        if (ColorConverter.ConvertFromString(colorText) is not Color color) return;

        var updated = false;

        // 画刷可能定义在嵌套的合并字典里（Themes/VisionFlowTheme.xaml），逐个字典查找。
        foreach (var dictionary in Enumerate(resources))
        {
            if (!dictionary.Keys.Cast<object>().Any(k => string.Equals(k as string, key, StringComparison.Ordinal)))
            {
                continue;
            }

            if (dictionary[key] is SolidColorBrush brush)
            {
                if (!brush.IsFrozen)
                {
                    brush.Color = color;
                }
                else
                {
                    dictionary[key] = new SolidColorBrush(color);
                }

                updated = true;
            }
        }

        if (!updated && resources[key] is SolidColorBrush cached && !cached.IsFrozen)
        {
            cached.Color = color;
        }

        // 同步同名的 Color 资源（例如 AppBackgroundBrush → AppBackgroundColor），
        // 这样后续通过 Color 新建的画刷也保持一致。
        if (key.EndsWith("Brush", StringComparison.Ordinal))
        {
            var colorKey = key[..^"Brush".Length] + "Color";
            foreach (var dictionary in Enumerate(resources))
            {
                if (dictionary.Keys.Cast<object>().Any(k => string.Equals(k as string, colorKey, StringComparison.Ordinal)))
                {
                    dictionary[colorKey] = color;
                }
            }
        }
    }

    private static IEnumerable<ResourceDictionary> Enumerate(ResourceDictionary root)
    {
        yield return root;
        foreach (var merged in root.MergedDictionaries)
        {
            foreach (var nested in Enumerate(merged))
            {
                yield return nested;
            }
        }
    }

    /// <summary>
    /// 画布网格是 DrawingBrush，内部静态引用背景与网格点画刷；
    /// 主题切换后重建一次，配合 DynamicResource 确保画布底色与网格同时变化。
    /// </summary>
    private static void RebuildGraphGridBrush(IReadOnlyDictionary<string, string> palette)
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return;

        if (!palette.TryGetValue("CanvasBackdropBrush", out var backdropText)
            || !palette.TryGetValue("GraphGridDotBrush", out var dotText))
        {
            return;
        }

        if (ColorConverter.ConvertFromString(backdropText) is not Color backdrop
            || ColorConverter.ConvertFromString(dotText) is not Color dot)
        {
            return;
        }

        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(
            new SolidColorBrush(backdrop),
            null,
            new RectangleGeometry(new Rect(0, 0, 24, 24))));
        drawing.Children.Add(new GeometryDrawing(
            new SolidColorBrush(dot),
            null,
            new EllipseGeometry(new Point(1, 1), 1, 1)));

        resources["GraphGridBrush"] = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 24, 24),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 24, 24),
            ViewboxUnits = BrushMappingMode.Absolute
        };
    }

    private void SwapMaterialDesignTheme(bool dark)
    {
        var resources = Application.Current?.Resources;
        if (resources is null) return;

        var targetUri = new Uri(dark ? DarkThemeUri : LightThemeUri, UriKind.Absolute);

        if (_materialDesignTheme is not null)
        {
            if (string.Equals(_materialDesignTheme.Source?.OriginalString, targetUri.OriginalString, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var index = resources.MergedDictionaries.IndexOf(_materialDesignTheme);
            var replacement = new ResourceDictionary { Source = targetUri };

            if (index >= 0)
            {
                resources.MergedDictionaries.RemoveAt(index);
                resources.MergedDictionaries.Insert(index, replacement);
            }
            else
            {
                resources.MergedDictionaries.Add(replacement);
            }

            _materialDesignTheme = replacement;
            return;
        }

        var existing = resources.MergedDictionaries.FirstOrDefault(
            d => d.Source?.OriginalString.Contains("MaterialDesignTheme.", StringComparison.OrdinalIgnoreCase) == true);

        if (existing is not null)
        {
            existing.Source = targetUri;
            _materialDesignTheme = existing;
        }
        else
        {
            var dictionary = new ResourceDictionary { Source = targetUri };
            resources.MergedDictionaries.Add(dictionary);
            _materialDesignTheme = dictionary;
        }
    }

    private static bool DetectSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");

            var value = key?.GetValue("AppsUseLightTheme");
            return value is int light && light == 0;
        }
        catch
        {
            return true;
        }
    }

    private static AppTheme LoadMode()
    {
        try
        {
            var path = Path.Combine(AppPaths.Root, ThemeFileName);
            if (!File.Exists(path)) return AppTheme.System;

            var text = File.ReadAllText(path).Trim();
            return Enum.TryParse<AppTheme>(text, ignoreCase: true, out var mode) ? mode : AppTheme.System;
        }
        catch
        {
            return AppTheme.System;
        }
    }

    private static void SaveMode(AppTheme mode)
    {
        try
        {
            var path = Path.Combine(AppPaths.Root, ThemeFileName);
            File.WriteAllText(path, mode.ToString());
        }
        catch
        {
            // 偏好写入失败不影响当前会话。
        }
    }
}
