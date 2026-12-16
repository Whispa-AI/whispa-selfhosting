using System.Linq;
using System.Text.Json;
using Pulumi;
using Whispa.Aws.Pulumi.Components;
using Xunit;

namespace Whispa.Aws.Pulumi.Tests;

/// <summary>
/// Pins AWS Connect & EventBridge Lambda security invariants:
/// - Trust policy excludes connect.amazonaws.com and pins aws:SourceAccount.
/// - Code is packaged in memory via AssetArchive (no predictable /tmp zip files).
/// - Secrets come from Secrets Manager (CONNECT_API_KEY_SECRET_ARN).
/// - Handlers never dump raw events or caller PII into CloudWatch logs.
/// </summary>
public class LambdaSecurityTests
{
    [Fact]
    public void LambdaAssumeRolePolicy_Trusts_Only_Lambda_For_This_Account()
    {
        var statement = JsonDocument.Parse(LambdaStack.LambdaAssumeRolePolicy("123456789012"))
            .RootElement.GetProperty("Statement").EnumerateArray().Single();

        Assert.Equal("Allow", statement.GetProperty("Effect").GetString());
        Assert.Equal("sts:AssumeRole", statement.GetProperty("Action").GetString());
        Assert.Equal(
            "lambda.amazonaws.com",
            statement.GetProperty("Principal").GetProperty("Service").GetString());
        Assert.Equal(
            "123456789012",
            statement.GetProperty("Condition").GetProperty("StringEquals").GetProperty("aws:SourceAccount").GetString());
    }

    [Fact]
    public void ConnectLambda_Uses_SecretsManager_And_Avoids_Raw_Event_Logging()
    {
        var code = LambdaStack.GetLambdaCode();

        Assert.Contains("CONNECT_API_KEY_SECRET_ARN", code);
        Assert.Contains("get_secret_value", code);
        Assert.DoesNotContain("Event received:", code);
        Assert.DoesNotContain("Payload for Whispa:", code);
    }

    [Fact]
    public void EventBridgeLambda_Uses_SecretsManager_And_Minimizes_Logs()
    {
        var code = EventBridgeStack.GetLambdaCode();

        Assert.Contains("CONNECT_API_KEY_SECRET_ARN", code);
        Assert.Contains("GetSecretValueCommand", code);
        Assert.DoesNotContain("body: text", code);
    }

    [Fact]
    public void LambdaPackages_Are_InMemory_AssetArchives()
    {
        var connectArchive = LambdaStack.CreateCodeArchive();
        var ebArchive = EventBridgeStack.CreateCodeArchive();

        Assert.IsType<AssetArchive>(connectArchive);
        Assert.IsType<AssetArchive>(ebArchive);
    }
}
