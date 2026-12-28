using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class LoginCredentialStoreTests
{
    [Fact]
    public async Task ASaveWaitsForAReaderOfTheProfile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"login-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """{ "AutonomousLogin": { "LoginName": "" } }""");
        try
        {
            Task save;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                save = new AutonomousLoginCredentialStore(path).SaveLoginNameAsync("Meridian");
                await Task.Delay(200);
            }
            await save.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Contains("Meridian", await File.ReadAllTextAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
