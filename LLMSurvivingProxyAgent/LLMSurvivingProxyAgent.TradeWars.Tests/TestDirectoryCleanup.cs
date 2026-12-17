using Microsoft.Data.Sqlite;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

/// <summary>
/// Deletes a test's temporary directory. Pooled SQLite connections keep database files open on Windows, so pools
/// are cleared and the delete retried; a directory that still cannot be removed is left for the OS temp cleanup
/// rather than failing a test that already passed.
/// </summary>
internal static class TestDirectoryCleanup
{
    public static void Delete(string path)
    {
        SqliteConnection.ClearAllPools();
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                return;
            }
            catch (IOException) when (attempt < 9)
            {
            }
            catch (UnauthorizedAccessException) when (attempt < 9)
            {
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(100);
        }
    }

    /// <summary>Deletes a test database file, tolerating a handle that SQLite or the OS releases late.</summary>
    public static void DeleteFile(string path)
    {
        SqliteConnection.ClearAllPools();
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                return;
            }
            catch (IOException) when (attempt < 9)
            {
            }
            catch (UnauthorizedAccessException) when (attempt < 9)
            {
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(100);
        }
    }
}
