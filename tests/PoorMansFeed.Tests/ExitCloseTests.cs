using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;
using PoorMansFeed.Core;

namespace PoorMansFeed.Tests;

public sealed class ExitCloseTests : IDisposable
{
    private static readonly DateTimeOffset T = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

    private readonly ServiceTempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Closing_the_service_at_exit_lets_SQLite_remove_config_dbs_journal()
    {
        string journal = _temp.Paths.ConfigPath + "-journal";
        using var http = new HttpClient();
        var service = new IpInfoService(_temp.Paths, http, new CoreOptions(), new FakeTimeProvider(T),
                                        new InMemorySecretStore(), new InMemorySecretStore(), () => false);
        StartupResult started = await service.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(StartupFailure.None, started.Failure);
        // Under its exclusive lock SQLite keeps the journal for as long as the connection is open
        Assert.True(File.Exists(journal));

        Assert.True(ExitClose.Run(service, Long));

        Assert.False(File.Exists(journal));
        Assert.True(File.Exists(_temp.Paths.ConfigPath));
    }

    [Fact]
    public void A_service_that_is_still_busy_doesnt_hold_the_exit()
    {
        var release = new ManualResetEventSlim();
        var closed = new ManualResetEventSlim();
        var busy = new Closing(() =>
        {
            release.Wait();
            closed.Set();
        });

        try
        {
            Assert.False(ExitClose.Run(busy, TimeSpan.FromMilliseconds(50)));
            Assert.False(closed.IsSet);
        }
        finally
        {
            release.Set();
        }

        Assert.True(closed.Wait(Long));
    }

    [Fact]
    public void A_close_that_fails_doesnt_stop_the_exit()
    {
        var failing = new Closing(() => throw new IOException("The disk is gone."));

        Assert.False(ExitClose.Run(failing, Long));
    }

    [Fact]
    public void The_exit_waits_for_a_close_that_takes_a_moment()
    {
        int closes = 0;
        var slow = new Closing(() =>
        {
            Thread.Sleep(100);
            Interlocked.Increment(ref closes);
        });

        Assert.True(ExitClose.Run(slow, Long));
        Assert.Equal(1, closes);
    }

    [Fact]
    public void The_app_closes_the_service_when_it_exits()
    {
        string app = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "PoorMansFeed", "App.axaml.cs"));

        Assert.Contains("desktop.Exit += (_, _) => ExitClose.Run(ipinfo, ExitClose.Patience);", app, StringComparison.Ordinal);
    }

    private sealed class Closing(Action close) : IDisposable
    {
        public void Dispose() => close();
    }

    private static string RepositoryRoot([CallerFilePath] string testFile = "")
    {
        for (DirectoryInfo? directory = new FileInfo(testFile).Directory; directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "PoorMansFeed.slnx")))
                return directory.FullName;
        }

        throw new InvalidOperationException("The repository root wasn't found.");
    }
}
