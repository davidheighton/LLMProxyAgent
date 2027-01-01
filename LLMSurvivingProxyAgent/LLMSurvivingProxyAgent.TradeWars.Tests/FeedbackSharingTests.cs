using LLMSurvivingProxyAgent.Core;
using LLMSurvivingProxyAgent.Runtime;

namespace LLMSurvivingProxyAgent.TradeWars.Tests;

public sealed class FeedbackSharingTests
{
    [Fact]
    public async Task ANoteWaitsForAnotherPilotToFinishWithTheFile()
    {
        string folder = Directory.CreateTempSubdirectory("feedback-share-").FullName;
        try
        {
            string path = Path.Combine(folder, DeveloperFeedbackLog.FileName);
            var other = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            Task release = Task.Run(async () =>
            {
                await Task.Delay(200);
                await other.DisposeAsync();
            });
            DeveloperFeedbackLog.Append(new DeveloperFeedbackEntry(DateTimeOffset.UtcNow, "a", "pilot", "idea", "shared", null), folder);
            await release;
            Assert.Equal("shared", Assert.Single(DeveloperFeedbackLog.Read(folder)).Text);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
