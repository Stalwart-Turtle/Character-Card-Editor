using System.Windows.Media;

namespace CharacterCardEditor;

/// <summary>Midnight Lavender palette shared between the XAML theme and the
/// code-behind (toggles, reorder list, dialogs). Keep in sync with the brush
/// colours declared in App.xaml / MainWindow.xaml.</summary>
internal static class Theme
{
    public static readonly SolidColorBrush Bg = Frozen(Color.FromRgb(0x11, 0x13, 0x1B));
    public static readonly SolidColorBrush Sidebar = Frozen(Color.FromRgb(0x19, 0x1C, 0x27));
    public static readonly SolidColorBrush Panel = Frozen(Color.FromRgb(0x20, 0x24, 0x30));
    public static readonly SolidColorBrush Line = Frozen(Color.FromRgb(0x34, 0x39, 0x4A));
    public static readonly SolidColorBrush Text = Frozen(Color.FromRgb(0xE8, 0xEA, 0xF4));
    public static readonly SolidColorBrush Accent = Frozen(Color.FromRgb(0xB5, 0xA5, 0xFF));
    /// <summary>Muted secondary text (descriptions, metadata) — derived from the palette.</summary>
    public static readonly SolidColorBrush Muted = Frozen(Color.FromRgb(0x8F, 0x96, 0xAD));
    /// <summary>Lavender tint used behind the selected field / active toggle — derived.</summary>
    public static readonly SolidColorBrush Tint = Frozen(Color.FromRgb(0x2A, 0x27, 0x40));
    public static readonly SolidColorBrush Transparent = Brushes.Transparent;

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}