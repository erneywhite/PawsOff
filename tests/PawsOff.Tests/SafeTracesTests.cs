using System.Text;
using PawsOff.App;

namespace PawsOff.Tests;

public class SafeTracesTests
{
    [Theory]
    [InlineData(@"C:\Users\me\Сейф\паспорт.pdf", true)]
    [InlineData(@"c:\users\me\сейф\Фото\1.png", true)]
    [InlineData(@"C:\Users\me\Сейф", false)]
    [InlineData(@"C:\Users\me\Сейф 2\паспорт.pdf", false)]
    [InlineData(@"C:\Users\me\Documents\паспорт.pdf", false)]
    [InlineData(null, false)]
    public void Only_what_is_inside_the_safe_is_ours(string? path, bool ours) =>
        Assert.Equal(ours, SafeTraces.IsInside(path, [@"C:\Users\me\Сейф\"]));

    [Fact]
    public void Order_loses_only_removed_numbers_and_keeps_its_end()
    {
        byte[] Order(params int[] numbers) => [.. numbers.SelectMany(BitConverter.GetBytes)];
        Assert.Equal(Order(4, 0, -1), SafeTraces.Without(Order(4, 2, 0, 1, -1), new HashSet<int> { 1, 2 }));
        Assert.Equal(Order(-1), SafeTraces.Without(Order(3, -1), new HashSet<int> { 3 }));
    }

    [Fact]
    public void Name_ends_at_zero_and_broken_lists_are_not_given_to_Windows()
    {
        Assert.Equal("паспорт.pdf", SafeTraces.NameOf([.. Encoding.Unicode.GetBytes("паспорт.pdf\0"), 7, 0, 9]));
        Assert.True(SafeTraces.IsWholeList([4, 0, 1, 2, 0, 0], 0));
        Assert.False(SafeTraces.IsWholeList([200, 0, 1, 2, 0, 0], 0));
        Assert.False(SafeTraces.IsWholeList([1, 0, 0, 0], 0));
        Assert.False(SafeTraces.IsWholeList([4, 0, 1, 2], 0));
        Assert.False(SafeTraces.IsWholeList([0, 0], 8));
    }
}
