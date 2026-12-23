using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace PawsOff.App;

/// <summary>Копирование ключа: в журнал буфера (Win+V) и в облако Windows он попасть не должен.</summary>
public static class SecretClipboard
{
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
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }
}
