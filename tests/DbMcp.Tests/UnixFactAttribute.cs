using Xunit;

namespace DbMcp.Tests;

// A test of the Linux (and macOS) code path: skipped on Windows, which encrypts with DPAPI instead.
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "Linux and macOS only: Windows encrypts connection strings with DPAPI.";
    }
}
