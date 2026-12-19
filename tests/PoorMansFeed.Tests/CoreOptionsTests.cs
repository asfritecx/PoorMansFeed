using System.Reflection;
using PoorMansFeed.Core;

namespace PoorMansFeed.Tests;

/// <summary>Every request names the app and its build, so providers and logs can tell its traffic apart.</summary>
public sealed class CoreOptionsTests
{
    [Fact]
    public void The_default_user_agent_is_the_app_and_its_build_version()
    {
        // The tests build from the same Directory.Build.props as the app, so their version is the app's
        string version = typeof(CoreOptionsTests).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        string agent = new CoreOptions().UserAgent;

        Assert.Equal("PoorMansFeed/" + version, agent);
        Assert.Matches(@"^PoorMansFeed/[0-9]+\.[0-9]+\.[0-9]+$", agent);
    }
}
