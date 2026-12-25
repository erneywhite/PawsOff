using System.Runtime.InteropServices;

namespace PawsOff.Protection;

/// <summary>
/// Значок охраняемой папки: системная папка этой Windows, а в углу лапа. Рисуем сами: значок папки
/// в разных версиях разный, и класть чужую картинку в программу не нужно.
/// </summary>
internal static class FolderBadge
{
    private static readonly int[] Sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];

    /// <param name="mark">Что рисовать в углу.</param>
    /// <param name="name">Имя файлов в папке.</param>
    /// <returns>Путь к desktop.ini, который том отдаёт как свой.</returns>
    public static string Create(string directory, string mark = "PawsOff.Badge.ico", string name = "folder")
    {
        var icon = Path.Combine(directory, name + ".ico");
        var folder = Path.Combine(Environment.SystemDirectory, "imageres.dll");
        var badge = Path.Combine(AppContext.BaseDirectory, mark);
        // Номер -3 в imageres.dll это обычная закрытая папка.
        Replace(icon, Ico([.. Sizes.Select(s => Blend(Pixels(folder, -3, s), Pixels(badge, 0, s)))]));
        var ini = Path.Combine(directory, name + ".ini");
        Replace(ini, [0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes($"[.ShellClassInfo]\r\nIconResource={icon},0\r\n")]);
        return ini;
    }

    // Проводник может держать файл открытым: без нужды не пишем.
    private static void Replace(string path, byte[] content)
    {
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
            File.WriteAllBytes(path, content);
    }

    /// <summary>Накладывает верхнюю картинку на нижнюю. Точки BGRA, цвет не умножен на прозрачность.</summary>
    internal static byte[] Blend(byte[] under, byte[] over)
    {
        var result = new byte[under.Length];
        for (var i = 0; i < under.Length; i += 4)
        {
            int top = over[i + 3], bottom = under[i + 3] * (255 - top) / 255, alpha = top + bottom;
            if (alpha == 0)
                continue;
            for (var c = 0; c < 3; c++)
                result[i + c] = (byte)((over[i + c] * top + under[i + c] * bottom) / alpha);
            result[i + 3] = (byte)alpha;
        }

        return result;
    }

    internal static byte[] Ico(IReadOnlyList<byte[]> images)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)images.Count);
        var offset = 6 + 16 * images.Count;
        foreach (var image in images)
        {
            var size = Side(image);
            var length = 40 + image.Length + Mask(size);
            writer.Write((byte)size); // 256 записывается нулём
            writer.Write((byte)size);
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(length);
            writer.Write(offset);
            offset += length;
        }

        foreach (var image in images)
        {
            var size = Side(image);
            writer.Write(40);
            writer.Write(size);
            writer.Write(size * 2); // вместе с маской
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(new byte[24]);
            for (var y = size - 1; y >= 0; y--)
                writer.Write(image, y * size * 4, size * 4);
            writer.Write(new byte[Mask(size)]);
        }

        return stream.ToArray();

        static int Side(byte[] image) => (int)Math.Sqrt(image.Length / 4);
        static int Mask(int size) => (size + 31) / 32 * 4 * size;
    }

    private static byte[] Pixels(string file, int index, int size)
    {
        var icons = new IntPtr[1];
        if (PrivateExtractIcons(file, index, size, size, icons, null, 1, 0) != 1 || icons[0] == IntPtr.Zero)
            throw new IOException($"Нет значка {size}×{size}: {file}");
        try
        {
            if (!GetIconInfo(icons[0], out var info))
                throw Native.LastError();
            var screen = GetDC(IntPtr.Zero);
            try
            {
                // Отрицательная высота: строки сверху вниз.
                var header = new BitmapHeader { Size = 40, Width = size, Height = -size, Planes = 1, Bits = 32 };
                var pixels = new byte[size * size * 4];
                if (GetDIBits(screen, info.Color, 0, size, pixels, ref header, 0) != size)
                    throw new IOException($"Значок не прочитан: {file}");
                return pixels;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screen);
                DeleteObject(info.Color);
                DeleteObject(info.Mask);
            }
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int IsIcon, X, Y;
        public IntPtr Mask, Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Size, Width, Height;
        public short Planes, Bits;
        public int Compression, ImageSize, XPerMeter, YPerMeter, Used, Important;
        public int Palette;
    }

    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "PrivateExtractIconsW")]
    private static extern int PrivateExtractIcons(string file, int index, int width, int height, IntPtr[] icons, int[]? ids, int count, int flags);

    [DllImport("user32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);

    [DllImport("user32")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32")]
    private static extern int ReleaseDC(IntPtr window, IntPtr dc);

    [DllImport("gdi32")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, int start, int lines, byte[] pixels, ref BitmapHeader header, int usage);
}
