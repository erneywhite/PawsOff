using PawsOff.Core;
using PawsOff.Protection;

namespace PawsOff.Tests;

public sealed class PluginsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("pawsoff-plugins").FullName;
    private string Dll => Path.Combine(_folder, "mine", "bin", "64bit", "mine.dll");

    public PluginsTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Dll)!);
        File.WriteAllText(Dll, "первая версия");
    }

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void Known_plugin_passes_and_its_new_version_does_not()
    {
        var known = Plugins.Unsigned([_folder]);
        Assert.Equal(Dll, Assert.Single(known).Path);
        Assert.Empty(new Plugins([_folder], known).Unknown());

        File.WriteAllText(Dll, "вторая версия");
        Assert.Equal(Dll, Assert.Single(new Plugins([_folder], known).Unknown()).Path);
    }

    [Fact]
    public void Another_file_next_to_a_known_one_is_noticed()
    {
        var known = Plugins.Unsigned([_folder]);
        var stranger = Path.Combine(_folder, "evil.dll");
        File.WriteAllText(stranger, "чужой");
        Assert.Equal(stranger, Assert.Single(new Plugins([_folder], known).Unknown()).Path);
    }

    [Fact]
    public void Locked_file_is_never_known()
    {
        using var held = new FileStream(Dll, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var locked = Plugins.Unsigned([_folder]);
        Assert.Equal("", Assert.Single(locked).Hash);
        Assert.Single(new Plugins([_folder], []).Unknown());
    }

    [Fact]
    public void Signed_plugin_needs_no_answer()
    {
        // У библиотеки .NET подпись Microsoft лежит внутри файла, а не в каталоге Windows.
        File.Copy(typeof(object).Assembly.Location, Dll, true);
        Assert.Empty(Plugins.Unsigned([_folder]));
    }

    [Fact]
    public void Crowded_folder_is_refused_not_skipped()
    {
        for (var i = 0; i < 1001; i++)
            File.WriteAllText(Path.Combine(_folder, $"a{i:0000}.dll"), "x");
        var all = Plugins.Unsigned([_folder]);
        // Даже если всё это признали своим, лишнее не пройдёт.
        Assert.Equal("", Assert.Single(new Plugins([_folder], all).Unknown()).Hash);
    }

    [Fact]
    public void Program_without_plugin_folders_is_not_checked() => Assert.Empty(new Plugins([], []).Unknown());

    [Fact]
    public void Missing_folder_is_fine() => Assert.Empty(Plugins.Unsigned([Path.Combine(_folder, "нет")]));
}
