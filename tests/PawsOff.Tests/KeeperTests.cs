using System.Collections;
using PawsOff.Hosting;
using PawsOff.Service;

namespace PawsOff.Tests;

public class KeeperTests
{
    [Fact]
    public void Restart_delay_grows_and_resets_after_a_healthy_run()
    {
        var delay = new RestartDelay();
        double Next(double lived) => delay.Next(TimeSpan.FromSeconds(lived)).TotalSeconds;

        Assert.Equal([1, 2, 4], new[] { Next(0), Next(1), Next(1) });
        for (var i = 0; i < 100; i++)
            Next(0);
        Assert.Equal(60, Next(0));
        Assert.Equal(1, Next(31));
    }

    [Fact]
    public void Elevated_window_does_not_get_variables_set_by_the_user()
    {
        const string hook = "DOTNET_STARTUP_HOOKS";
        Environment.SetEnvironmentVariable(hook, @"C:\evil.dll");
        try
        {
            var block = UserEnvironment.Block(new Hashtable { ["Path"] = @"C:\Windows" }, @"C:\Users\demo", "demo");
            var variables = block.Split('\0');

            Assert.DoesNotContain(variables, v => v.StartsWith(hook, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(@"LOCALAPPDATA=C:\Users\demo\AppData\Local", variables);
            Assert.Contains(@"Path=C:\Windows", variables);
            Assert.EndsWith("\0\0", block);
        }
        finally
        {
            Environment.SetEnvironmentVariable(hook, null);
        }
    }
}
