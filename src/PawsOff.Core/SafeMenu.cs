using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace PawsOff.Core;

/// <summary>
/// «Убрать в сейф» в меню Проводника. Проводник сам отдаёт нам все выделенные файлы разом (DropTarget): обычная команда
/// запускала бы программу на каждый файл. Лежит в ветке пользователя, поэтому сверяем всё время, как и ссылку в панели.
/// Это старое меню: Windows 10 и «Показать дополнительные параметры». В новое меню Windows 11 ведёт пакет из src/PawsOff.Menu,
/// он берёт отсюда надпись, значок и сам ответ, показывать ли пункт.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SafeMenu(string root = "Software")
{
    public const string Id = "{B0C1F0A6-52E5-4F0C-9E7C-3B5C0A4D7E21}";
    /// <summary>Принять файлы от Проводника и передать окну.</summary>
    public const string Take = "--take";
    private string Class => $@"{root}\Classes\CLSID\{Id}";
    private string Verb => $@"{root}\Classes\AllFilesystemObjects\shell\PawsOff.Safe";

    /// <param name="app">Наше окно; null: сейфа нет, пункт убрать.</param>
    /// <returns>Что-то поменяли.</returns>
    public bool Sync(string? app, string text, string icon)
    {
        try
        {
            return app is null ? Remove() : SidebarLink.Write(
            [
                (Class, "", text, RegistryValueKind.String),
                (Class + @"\LocalServer32", "", $"\"{app}\" {Take}", RegistryValueKind.String),
                (Verb + @"\DropTarget", "CLSID", Id, RegistryValueKind.String),
                (Verb, "MUIVerb", text, RegistryValueKind.String),
                (Verb, "Icon", icon, RegistryValueKind.String),
                // Без этого пункт пропадает, когда выделено больше пятнадцати файлов.
                (Verb, "MultiSelectModel", "Player", RegistryValueKind.String),
            ]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Обойдёмся без пункта: в открытый сейф можно и перетащить.
            return false;
        }
    }

    private bool Remove()
    {
        using (var known = Registry.CurrentUser.OpenSubKey(Class))
        using (var shown = Registry.CurrentUser.OpenSubKey(Verb))
        {
            if (known is null && shown is null)
                return false;
        }

        Registry.CurrentUser.DeleteSubKeyTree(Verb, throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(Class, throwOnMissingSubKey: false);
        return true;
    }
}
