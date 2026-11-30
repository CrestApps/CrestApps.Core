namespace CrestApps.Core.Tests.Support;

/// <summary>
/// Provides a uniquely named SQLite database file in the temporary folder and removes it when disposed.
/// </summary>
/// <remarks>
/// The connection string turns pooling off. Microsoft.Data.Sqlite would otherwise keep a closed connection open in
/// its pool, Windows cannot delete a file that is still open, and the pool is only emptied while the test process
/// exits.
/// </remarks>
internal sealed class TemporarySqliteDatabase : IDisposable
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TemporarySqliteDatabase"/> class.
    /// </summary>
    public TemporarySqliteDatabase()
    {
        DatabasePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");
        ConnectionString = $"Data Source={DatabasePath};Pooling=False";
    }

    /// <summary>
    /// Gets the full path of the database file.
    /// </summary>
    public string DatabasePath { get; }

    /// <summary>
    /// Gets the connection string every connection to the database must use, so none of them is pooled.
    /// </summary>
    public string ConnectionString { get; }

    /// <summary>
    /// Deletes the database file.
    /// </summary>
    /// <remarks>
    /// Another process, such as a virus scanner, can still hold the new file for a moment. Then the file is left in
    /// the temporary folder, rather than failing a test that passed.
    /// </remarks>
    public void Dispose()
    {
        try
        {
            File.Delete(DatabasePath);
        }
        catch (IOException)
        {
        }
    }
}
