using PawsOff.Protection;

namespace PawsOff.Tests;

public class VolumeStatusTests
{
    // Без этого OBS не запускался: он создаёт папку, которая уже есть.
    [Theory]
    [InlineData(80u, 0xC0000035)]
    [InlineData(39u, 0xC000007F)]
    [InlineData(225u, 0xC0000906)]
    [InlineData(303u, 0xC0000056)]
    public void Codes_unknown_to_winfsp_get_a_real_status(uint error, uint status) => Assert.Equal(unchecked((int)status), GuardedVolume.Status(error));
}
