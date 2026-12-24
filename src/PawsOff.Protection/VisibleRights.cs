using System.Collections.Concurrent;
using System.Security.AccessControl;

namespace PawsOff.Protection;

/// <summary>
/// Права, которые программа раздала внутри своей папки. Браузеры так пускают к кукам сетевой процесс из отдельной
/// песочницы, а вкладки оставляют без доступа. На настоящих файлах прав не меняем: они доступны только SYSTEM.
/// Кого пускать, по-прежнему решает проверка программы, здесь только то, что видит Windows.
/// shortcut: на диск не пишем. Chrome раздаёт права при каждом запуске, для других программ проверить.
/// </summary>
/// <param name="usual">Права всего, чему программа ничего не назначала.</param>
internal sealed class VisibleRights(byte[] usual)
{
    private const int Most = 10_000;
    private readonly ConcurrentDictionary<string, byte[]> _own = new(StringComparer.OrdinalIgnoreCase);

    public byte[] Of(string path, bool directory)
    {
        if (_own.IsEmpty)
            return usual;
        path = Clean(path);
        if (_own.TryGetValue(path, out var own))
            return own;
        for (var cut = path.LastIndexOf('\\'); cut >= 0; cut = path.LastIndexOf('\\', cut - 1))
        {
            if (_own.TryGetValue(path[..cut], out var above))
            {
                // По шагу на каждую папку: правило «только на один уровень» дальше не идёт.
                for (var next = path.IndexOf('\\', cut + 1); next >= 0; next = path.IndexOf('\\', next + 1))
                    above = Inherited(above, true);
                // Наследовать нечего: Windows дала бы тогда обычные права, а пустой список закрыл бы файл от всех.
                return Inherited(above, directory) is var result && new RawSecurityDescriptor(result, 0).DiscretionaryAcl is { Count: > 0 } ? result : usual;
            }

            if (cut == 0)
                break;
        }

        return usual;
    }

    /// <returns>false, если назначений слишком много.</returns>
    public bool Set(string path, byte[] descriptor)
    {
        path = Clean(path);
        if (_own.Count >= Most && !_own.ContainsKey(path))
            return false;
        _own[path] = descriptor;
        return true;
    }

    public void Move(string from, string to)
    {
        if (_own.IsEmpty)
            return;
        (from, to) = (Clean(from), Clean(to));
        Remove(to);
        foreach (var path in Inside(from))
        {
            if (_own.TryRemove(path, out var descriptor))
                _own[to + path[from.Length..]] = descriptor;
        }
    }

    public void Remove(string path)
    {
        if (_own.IsEmpty)
            return;
        foreach (var inside in Inside(Clean(path)))
            _own.TryRemove(inside, out _);
    }

    private string[] Inside(string path) =>
        [.. _own.Keys.Where(k => k.Equals(path, StringComparison.OrdinalIgnoreCase) || k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))];

    // Корень тома приходит и как «\», и пустым.
    private static string Clean(string path) => path.TrimEnd('\\');

    /// <summary>То же, что Windows сделала бы сама, создавая здесь файл или папку.</summary>
    private static byte[] Inherited(byte[] above, bool directory)
    {
        var parent = new RawSecurityDescriptor(above, 0);
        var list = new RawAcl(GenericAcl.AclRevisionDS, 8);
        foreach (var rule in parent.DiscretionaryAcl ?? new RawAcl(GenericAcl.AclRevisionDS, 0))
        {
            var flags = rule.AceFlags;
            var (files, folders) = (flags.HasFlag(AceFlags.ObjectInherit), flags.HasFlag(AceFlags.ContainerInherit));
            if (directory ? !files && !folders : !files)
                continue;
            var copy = rule.Copy();
            if (!directory || flags.HasFlag(AceFlags.NoPropagateInherit))
            {
                if (directory && !folders)
                    continue;
                copy.AceFlags = AceFlags.Inherited;
            }
            else
            {
                // Правило только для файлов папку не касается, но дальше к файлам в ней идёт.
                copy.AceFlags = (folders ? flags & ~AceFlags.InheritOnly : flags | AceFlags.InheritOnly) | AceFlags.Inherited;
            }

            list.InsertAce(list.Count, copy);
        }

        var result = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclAutoInherited | ControlFlags.SelfRelative,
            parent.Owner, parent.Group, null, list);
        var bytes = new byte[result.BinaryLength];
        result.GetBinaryForm(bytes, 0);
        return bytes;
    }
}
