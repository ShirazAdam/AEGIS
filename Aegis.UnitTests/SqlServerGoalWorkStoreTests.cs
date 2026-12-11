using System.Security.Cryptography;
using System.Text;
using Aegis.Orchestration;
using Aegis.Persistence;

namespace Aegis.UnitTests;

public sealed class SqlServerGoalWorkStoreTests
{
    [Fact]
    public async Task SubmitAsyncRejectsContentDigestThatDoesNotMatchGoalBeforeOpeningDatabase()
    {
        const string goalText = "Prepare a report";
        var tenantId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var submission = new GoalSubmissionRecord(
            tenantId,
            operationId,
            operationId,
            GoalSubmissionService.StableId(tenantId, operationId, "goal"),
            GoalSubmissionService.StableId(tenantId, operationId, "goal-task"),
            "subject",
            "subject",
            goalText,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(goalText))),
            DateTimeOffset.UtcNow)
        {
            GoalText = "Different goal text"
        };
        var store = new SqlServerGoalWorkStore(
            "Data Source=127.0.0.1,1;Initial Catalog=Aegis;Connect Timeout=1;Encrypt=False");

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            async () => await store.SubmitAsync(submission));

        Assert.Equal("submission", exception.ParamName);
        Assert.Contains("digest", exception.Message, StringComparison.OrdinalIgnoreCase);
    }
}
