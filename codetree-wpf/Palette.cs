using System.Windows.Media;

namespace CodeTree.Wpf;

public static class Palette
{
    public static Brush B(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public static readonly Brush Ink = B(0x1C, 0x24, 0x30);
    public static readonly Brush Muted = B(0x6B, 0x77, 0x87);
    public static readonly Brush Faint = B(0x98, 0xA2, 0xB0);
    public static readonly Brush CanvasBg = B(0xFA, 0xFB, 0xFD);
    public static readonly Brush White = B(0xFF, 0xFF, 0xFF);
    public static readonly Brush Line = B(0xE4, 0xE8, 0xEE);

    public static readonly Brush Blue = B(0x09, 0x69, 0xDA);
    public static readonly Brush BlueSoft = B(0xDD, 0xF4, 0xFF);
    public static readonly Brush Teal = B(0x0F, 0x76, 0x6E);

    public static readonly Brush Err = B(0xCF, 0x22, 0x2E);
    public static readonly Brush ErrFill = B(0xFF, 0xEB, 0xE9);
    public static readonly Brush ErrBadge = B(0xFF, 0xD7, 0xD5);
    public static readonly Brush ErrDark = B(0x82, 0x0E, 0x1A);

    public static readonly Brush Warn = B(0x9A, 0x67, 0x00);
    public static readonly Brush WarnFill = B(0xFF, 0xF8, 0xC5);
    public static readonly Brush WarnBadge = B(0xF5, 0xE7, 0xA6);
    public static readonly Brush WarnBorder = B(0xC6, 0x90, 0x26);

    public static readonly Brush Imp = B(0xBC, 0x4C, 0x00);
    public static readonly Brush ImpFill = B(0xFF, 0xF1, 0xE5);
    public static readonly Brush ImpBadge = B(0xFF, 0xE0, 0xC7);
    public static readonly Brush HitFill = B(0xFF, 0xE3, 0xCC);

    public static readonly Brush ChangedFill = B(0xDE, 0xF0, 0xFF);
    public static readonly Brush ChangedBadge = B(0xC8, 0xE4, 0xFF);

    public static readonly Brush Edge = B(0xC6, 0xD0, 0xDC);
    public static readonly Brush EdgeErr = B(0xE9, 0xA3, 0xA8);
    public static readonly Brush EdgeImp = B(0xF0, 0xBE, 0x96);

    public static readonly Brush Green = B(0x1A, 0x7F, 0x37);
    public static readonly Brush GreenFill = B(0xE6, 0xF4, 0xEA);
    public static readonly Brush CanvasInk = B(0x36, 0x41, 0x50);

    public static readonly Brush TypePurple = B(0x66, 0x39, 0xBA);
    public static readonly Brush TypeFill = B(0xFB, 0xEF, 0xFF);
    public static readonly Brush TypeBorder = B(0xD0, 0xB0, 0xF5);

    public static readonly Brush ProjBlue = B(0x05, 0x50, 0xAE);
    public static readonly Brush ProjFill = B(0xDD, 0xF4, 0xFF);
    public static readonly Brush ProjBorder = B(0x54, 0xAE, 0xFF);

    public static readonly Brush FolderFill = B(0xF3, 0xF4, 0xF6);
    public static readonly Brush FolderBorder = B(0xD0, 0xD7, 0xDE);
    public static readonly Brush FileBorder = B(0xC9, 0xD1, 0xD9);
    public static readonly Brush KindGray = B(0x57, 0x60, 0x6A);
    public static readonly Brush LeafGreen = B(0x11, 0x63, 0x29);

    public static readonly Brush SolutionFill = B(0x24, 0x29, 0x2F);
    public static readonly Brush SolutionKind = B(0xC9, 0xD1, 0xD9);

    public static readonly FontFamily UiFamily = new("Microsoft YaHei UI");
    public static readonly FontFamily MonoFamily = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
}
