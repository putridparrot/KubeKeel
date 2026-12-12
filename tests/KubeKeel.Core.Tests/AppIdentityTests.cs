namespace KubeKeel.Core.Tests;

public class AppIdentityTests
{
    [Fact]
    public void DisplayPaths_AreWrittenTheWayThisSystemWritesThem()
    {
        var path = AppIdentity.DisplayPath("logs/today.log");

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"%USERPROFILE%\.kubekeel\logs\today.log", path); // pastes into Explorer
        }
        else
        {
            Assert.Equal("~/.kubekeel/logs/today.log", path);
        }
    }

    [Fact]
    public void IsLocal_OnlyForAnAssemblyMarkedAsOne()
    {
        Assert.False(AppIdentity.IsLocal(typeof(AppIdentity).Assembly)); // not marked
        Assert.False(AppIdentity.IsLocal(null));
    }
}
