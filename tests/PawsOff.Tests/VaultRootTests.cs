using PawsOff.Protection;

namespace PawsOff.Tests;

/// <summary>Служба работает от SYSTEM: ссылка внутри охраняемой папки не должна вывести её наружу.</summary>
public sealed class VaultRootTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pawsoff-root").FullName;
    private readonly VaultRoot _root;
    private string Outside => Path.Combine(_dir, "outside");
    private string Vault => Path.Combine(_dir, "vault");

    public VaultRootTests()
    {
        Directory.CreateDirectory(Path.Combine(Vault, "sub"));
        Directory.CreateDirectory(Path.Combine(Outside, "deep"));
        // Соседняя папка с тем же началом имени.
        Directory.CreateDirectory(Vault + "-other");
        File.WriteAllText(Path.Combine(Outside, "secret.txt"), "чужое");
        File.WriteAllText(Path.Combine(Vault, "sub", "own.txt"), "своё");
        SystemFolders.CreateLink(Path.Combine(Vault, "link"), Outside);
        SystemFolders.CreateLink(Path.Combine(Vault, "near"), Vault + "-other");
        _root = new VaultRoot(Vault);
    }

    public void Dispose()
    {
        Directory.Delete(Path.Combine(Vault, "link"));
        Directory.Delete(Path.Combine(Vault, "near"));
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void Own_files_open_and_outside_ones_do_not()
    {
        using (var own = _root.Open(@"\sub\own.txt", Native.GenericRead))
            Assert.False(own.IsInvalid);
        using (var top = _root.Open(@"\", Native.ReadAttributes))
            Assert.True(_root.IsRoot(_root.Locate(top)!));
        Assert.True(_root.Open(@"\link\secret.txt", Native.GenericRead).IsInvalid);
        Assert.Equal(5, System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
        Assert.True(_root.Open(@"\link\deep", Native.ReadAttributes).IsInvalid);
    }

    [Fact]
    public void Nothing_is_created_outside()
    {
        foreach (var name in new[] { "link", "near" })
        {
            Assert.True(_root.Create($@"\{name}\new.txt", Native.GenericRead, 0).IsInvalid);
            Assert.True(_root.Create($@"\{name}\newdir", Native.GenericRead, Native.PosixSemantics | (uint)FileAttributes.Directory).IsInvalid);
        }

        Assert.Equal(2, Directory.GetFileSystemEntries(Outside).Length);
        Assert.Empty(Directory.GetFileSystemEntries(Vault + "-other"));
        using var own = _root.Create(@"\sub\new.txt", Native.GenericRead, 0);
        Assert.False(own.IsInvalid);
    }

    [Fact]
    public void Nothing_moves_across_the_border()
    {
        Assert.False(_root.Move(@"\sub\own.txt", @"\link\own.txt", true));
        Assert.False(_root.Move(@"\link\secret.txt", @"\sub\secret.txt", true));
        Assert.True(File.Exists(Path.Combine(Outside, "secret.txt")));
        Assert.True(_root.Move(@"\sub\own.txt", @"\own2.txt", false));
        Assert.True(File.Exists(Path.Combine(Vault, "own2.txt")));
    }

    [Fact]
    public void Open_folder_is_found_after_its_parent_is_renamed()
    {
        Directory.CreateDirectory(Path.Combine(Vault, "a", "b"));
        using var folder = _root.Open(@"\a\b", Native.ReadAttributes);
        // На место открытой папки встала ссылка с тем же именем: список надо брать не оттуда.
        Directory.Move(Path.Combine(Vault, "a", "b"), Path.Combine(Vault, "moved"));
        Assert.EndsWith(@"\vault\moved", _root.Locate(folder));
    }

    [Fact]
    public void Folder_under_a_link_is_not_a_place_to_work_in()
    {
        Assert.Throws<IOException>(() => SystemFolders.HoldParent(Path.Combine(Vault, "link", "tdata")).Dispose());
        using (SystemFolders.HoldParent(Path.Combine(Vault, "sub", "tdata")))
            Assert.ThrowsAny<IOException>(() => Directory.Move(Path.Combine(Vault, "sub"), Path.Combine(Vault, "gone")));
    }
}
