using System.Security.AccessControl;
using PawsOff.Protection;

namespace PawsOff.Tests;

/// <summary>Браузер раздаёт права внутри своей папки: их должны видеть и файлы внутри, а соседи нет.</summary>
public sealed class VisibleRightsTests
{
    private const string Usual = "O:SYG:SYD:P(A;OICI;FA;;;SY)", Network = "O:SYG:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;S-1-15-3-1024-1)", Rule = "S-1-15-3-1024-1";

    private static byte[] Bytes(string sddl)
    {
        var descriptor = new RawSecurityDescriptor(sddl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static string Text(byte[] descriptor) => new RawSecurityDescriptor(descriptor, 0).GetSddlForm(AccessControlSections.All);

    private readonly VisibleRights _rights = new(Bytes(Usual));

    [Fact]
    public void Rights_reach_everything_inside_and_nothing_beside()
    {
        Assert.Equal(Usual, Text(_rights.Of(@"\Default\Network", true)));
        Assert.True(_rights.Set(@"\Default\Network", Bytes(Network)));
        Assert.Equal(Network, Text(_rights.Of(@"\default\network\", true)));
        Assert.Equal("O:SYG:SYD:AI(A;ID;FA;;;SY)(A;ID;FA;;;" + Rule + ")", Text(_rights.Of(@"\Default\Network\Cookies", false)));
        Assert.Equal("O:SYG:SYD:AI(A;OICIID;FA;;;SY)(A;OICIID;FA;;;" + Rule + ")", Text(_rights.Of(@"\Default\Network\a\b", true)));
        foreach (var beside in new[] { @"\", "", @"\Default", @"\Default\Login Data", @"\Default\Network2\Cookies" })
            Assert.Equal(Usual, Text(_rights.Of(beside, false)));
    }

    [Fact]
    public void Rule_for_one_kind_or_one_level_goes_no_further()
    {
        _rights.Set(@"\a", Bytes("O:SYG:SYD:P(A;;FA;;;BA)(A;OI;FA;;;SY)(A;CINP;FA;;;BU)"));
        Assert.Equal("O:SYG:SYD:AI(A;ID;FA;;;SY)", Text(_rights.Of(@"\a\file", false)));
        Assert.Equal("O:SYG:SYD:AI(A;OIIOID;FA;;;SY)(A;ID;FA;;;BU)", Text(_rights.Of(@"\a\folder", true)));
    }

    [Fact]
    public void One_level_rule_stops_and_nothing_to_inherit_gives_usual_rights()
    {
        _rights.Set(@"\a", Bytes("O:SYG:SYD:P(A;OICI;FA;;;SY)(A;CINP;FA;;;BU)"));
        Assert.Equal("O:SYG:SYD:AI(A;OICIID;FA;;;SY)", Text(_rights.Of(@"\a\one\two", true)));
        _rights.Set(@"\b", Bytes("O:SYG:SYD:P(A;;FA;;;SY)"));
        Assert.Equal(Usual, Text(_rights.Of(@"\b\file", false)));
    }

    [Fact]
    public void Rights_move_and_vanish_together_with_the_file()
    {
        _rights.Set(@"\a\x", Bytes(Network));
        _rights.Move(@"\a", @"\b");
        Assert.Equal(Usual, Text(_rights.Of(@"\a\x", true)));
        Assert.Equal(Network, Text(_rights.Of(@"\b\x", true)));
        _rights.Remove(@"\b");
        Assert.Equal(Usual, Text(_rights.Of(@"\b\x", true)));
    }
}
