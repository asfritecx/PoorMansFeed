using System.Diagnostics;

namespace PoorMansFeed;

/// <summary>
/// Closes the service as the app exits. SQLite keeps config.db's journal beside the file, under its exclusive lock,
/// until the connection is closed.
/// </summary>
internal static class ExitClose
{
    // Far longer than a save takes. A start-up step can be waiting on a keychain prompt, and the exit doesn't wait
    // with it.
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>False when the service was still busy after <paramref name="patience"/>, or its close failed.</summary>
    internal static bool Run(IDisposable service, TimeSpan patience)
    {
        ArgumentNullException.ThrowIfNull(service);
        try
        {
            // Off the UI thread, which only waits. A close that times out leaves the journal, and the next open rolls
            // back a save the exit cut short, as after a crash.
            if (Task.Run(service.Dispose).Wait(patience))
            {
                return true;
            }

            Trace.TraceWarning("The service was still busy at exit, so it wasn't closed.");
            return false;
        }
        catch (AggregateException ex)
        {
            // By type alone: a storage exception's message can name the data folder
            Trace.TraceWarning($"The service couldn't be closed at exit ({ex.InnerException?.GetType().FullName}).");
            return false;
        }
    }
}
