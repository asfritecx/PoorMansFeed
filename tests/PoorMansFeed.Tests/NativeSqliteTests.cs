using Microsoft.Data.Sqlite;

namespace PoorMansFeed.Tests;

/// <summary>
/// The native SQLite comes from a package, so a package update can change it with no line of code moving.
/// When this fails, read what the new SQLite changes and fixes before raising the version here.
/// </summary>
public sealed class NativeSqliteTests : IDisposable
{
    private readonly DbTempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void The_tests_load_the_SQLite_the_release_was_checked_on()
    {
        using SqliteConnection connection = Open(":memory:");
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version(), sqlite_source_id()";
        using SqliteDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal("3.54.1", reader.GetString(0));
        // The id names the exact sources, which a rebuilt package can change under the same version number
        Assert.Equal("2026-10-16 14:45:20 555e07ef33f69a0957d24d8e555b702464a131d6f1607f4c3c1e4551e8e6ca76",
            reader.GetString(1));
    }

    [Fact]
    public void The_native_SQLite_is_built_the_way_the_app_uses_it()
    {
        using SqliteConnection connection = Open(_temp.FilePath("native.db"));

        // The services run their SQLite work on thread-pool threads, which is safe only in a serialized build
        Assert.Contains("THREADSAFE=1", CompileOptions(connection));
        // The app never asks for memory-mapped I/O, so it runs with whatever the build starts a connection with
        Assert.Equal(0L, Scalar(connection, "PRAGMA mmap_size"));
        // The rolling list and the history turn foreign keys off themselves; their tests bite only while this is on
        Assert.Equal(1L, Scalar(connection, "PRAGMA foreign_keys"));
    }

    private static SqliteConnection Open(string dataSource)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = dataSource, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static List<string> CompileOptions(SqliteConnection connection)
    {
        var options = new List<string>();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA compile_options";
        using SqliteDataReader reader = command.ExecuteReader();
        while (reader.Read())
            options.Add(reader.GetString(0));
        return options;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
