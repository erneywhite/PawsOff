using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace PawsOff.App;

/// <summary>Копирование ключа: в журнал буфера (Win+V) и в облако Windows он попасть не должен.</summary>
public static class SecretClipboard
{
    private static string? _copied;

    /// <summary>Ключ проверен, в буфере он больше не нужен: читать буфер может любая программа.</summary>
    public static void Forget()
    {
        try
        {
            if (_copied is not null && Clipboard.ContainsText() && Clipboard.GetText() == _copied)
                Clipboard.Clear();
        }
        catch (ExternalException)
        {
            // Буфер занят другой программой.
        }

        _copied = null;
    }

    public static bool Copy(string text)
    {
        var data = new DataObject();
        data.SetText(text);
        // Договорённость Windows: ноль запрещает журнал и синхронизацию, первый формат понимают и сторонние менеджеры буфера.
        foreach (var format in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            data.SetData(format, new MemoryStream(new byte[4]));
        try
        {
            Clipboard.SetDataObject(data, copy: true);
            _copied = text;
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }
}
