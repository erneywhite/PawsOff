using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Principal;
using Microsoft.Win32;

namespace PawsOff.Ipc;

/// <summary>
/// Имя канала может занять любая программа, пока нас нет. Тогда переезжаем на случайное и записываем его туда, куда
/// без прав администратора не написать. Кто на том конце, проверяют по-прежнему: имя только помогает найти.
/// </summary>
public sealed class PipeAddress(string home, Action<string>? busy = null)
{
    private const string Parent = @"SOFTWARE\PawsOff", Child = "Pipes", Key = Parent + @"\" + Child;
    // Когда обе стороны в одном процессе: служба в консоли и тесты.
    private static readonly ConcurrentDictionary<string, string> Moved = new();

    private string? _moved;

    public string Name => _moved ?? home;

    /// <param name="first">Своих экземпляров канала сейчас нет.</param>
    public NamedPipeServerStream Open(bool first, Func<string, bool, NamedPipeServerStream> create)
    {
        try
        {
            var pipe = create(Name, first);
            if (first)
                Publish();
            return pipe;
        }
        catch (Exception ex) when (first && ex is IOException or UnauthorizedAccessException)
        {
            var taken = Name;
            _moved = $"{home}.{Guid.NewGuid():N}";
            // Сначала канал, потом запись: новое имя уже не перехватить.
            var pipe = create(Name, true);
            Publish();
            busy?.Invoke(taken);
            return pipe;
        }
    }

    private void Publish()
    {
        if (Name == home)
            Moved.TryRemove(home, out _);
        else
            Moved[home] = Name;
        using var user = WindowsIdentity.GetCurrent();
        if (!user.IsSystem)
            return;
        try
        {
            // Общий ключ постоянный, временный только наш: внутри временного постоянного уже не создать.
            using var parent = Registry.LocalMachine.CreateSubKey(Parent);
            using var key = parent.CreateSubKey(Child, RegistryKeyPermissionCheck.Default, RegistryOptions.Volatile);
            if (Name == home)
                key.DeleteValue(home, throwOnMissingValue: false);
            else
                key.SetValue(home, Name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Канал уже открыт, бросать его незачем: переезжать снова было бы так же бесполезно.
        }
    }

    /// <summary>Где этот канал сейчас.</summary>
    public static string Find(string name)
    {
        if (Moved.TryGetValue(name, out var moved))
            return moved;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(Key);
            return key?.GetValue(name) as string ?? name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return name;
        }
    }
}
