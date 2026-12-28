namespace LLMSurvivingProxyAgent.CorpusBuilder;

internal static class StagingFolder
{
    /// <summary>
    /// Deletes a temporary staging folder. Windows holds a new file for a moment while it is scanned, and that must not fail a build whose
    /// package is already written (one test run in many failed so, 2026-12-26). After two seconds the folder is left to the temp cleanup.
    /// </summary>
    public static void Delete(string directory)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}
