using System.Buffers.Binary;
using System.Text;

namespace PawsOff.Core.Catalog;

/// <summary>
/// Разбор ярлыка .lnk (формат MS-SHLLINK). Свой, а не через оболочку Windows: ярлыки пишет кто угодно,
/// а читает их служба с правами SYSTEM.
/// </summary>
public static class ShortcutFile
{
    public const int MaxSize = 1 << 20;

    /// <returns>Куда ведёт и с чем запускает; null, если это не ярлык на файл.</returns>
    public static (string Target, string Arguments)? Parse(ReadOnlySpan<byte> data)
    {
        try
        {
            return Read(data);
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException)
        {
            // Обрезанный или испорченный файл: срез вышел за границы.
            return null;
        }
    }

    private static (string, string)? Read(ReadOnlySpan<byte> data)
    {
        const uint idList = 1, linkInfo = 2, arguments = 0x20, unicode = 0x80;
        if (data.Length < 0x4C || U32(data, 0) != 0x4C)
            return null;
        var flags = U32(data, 20);
        var at = 0x4C;
        if ((flags & idList) != 0)
            at += 2 + U16(data, at);

        string? target = null;
        if ((flags & linkInfo) != 0)
        {
            var size = checked((int)U32(data, at));
            target = LocalPath(data.Slice(at, size));
            at += size;
        }

        var args = "";
        // Строки идут подряд: имя, относительный путь, рабочая папка, параметры, значок.
        for (var flag = 4u; flag <= 0x40; flag <<= 1)
        {
            if ((flags & flag) == 0)
                continue;
            var length = U16(data, at);
            var bytes = (flags & unicode) != 0 ? length * 2 : length;
            if (flag == arguments)
                args = ((flags & unicode) != 0 ? Encoding.Unicode : Ansi).GetString(data.Slice(at + 2, bytes));
            at += 2 + bytes;
        }

        // Путь с переменными вроде %ProgramFiles% лежит в отдельном блоке в конце.
        while (target is null && at + 8 <= data.Length && U32(data, at) is >= 8 and var block)
        {
            const uint environment = 0xA0000001;
            if (U32(data, at + 4) == environment)
                target = Environment.ExpandEnvironmentVariables(Text(data.Slice(at + 8 + 260, 520), wide: true));
            at = checked(at + (int)block);
        }

        return string.IsNullOrEmpty(target) ? null : (target, args);
    }

    private static string? LocalPath(ReadOnlySpan<byte> info)
    {
        if ((U32(info, 8) & 1) == 0)
            return null;
        var wide = U32(info, 4) >= 0x24;
        var start = checked((int)U32(info, wide ? 28 : 16));
        var suffix = checked((int)U32(info, wide ? 32 : 24));
        return Text(info[start..], wide) + (suffix == 0 ? "" : Text(info[suffix..], wide));
    }

    private static string Text(ReadOnlySpan<byte> data, bool wide)
    {
        var length = 0;
        if (wide)
        {
            while (U16(data, length) != 0)
                length += 2;
            return Encoding.Unicode.GetString(data[..length]);
        }

        length = data.IndexOf((byte)0);
        return Ansi.GetString(data[..length]);
    }

    private static Encoding Ansi => CodePagesEncodingProvider.Instance.GetEncoding(0) ?? Encoding.Latin1;
    private static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
    private static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
}
