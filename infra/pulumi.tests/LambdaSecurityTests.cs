using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Pulumi;
using Pulumi.Testing;
using Whispa.Aws.Pulumi.Components;
using Whispa.Aws.Pulumi.Configuration;
using Xunit;

namespace Whispa.Aws.Pulumi.Tests;

/// <summary>
/// Pins AWS Connect & EventBridge Lambda security and logging invariants:
/// - Trust policy excludes connect.amazonaws.com and pins aws:SourceAccount.
/// - Code is packaged in memory via AssetArchive (no predictable /tmp zip files).
/// - Secrets come from Secrets Manager (CONNECT_API_KEY_SECRET_ARN).
/// - Handlers never dump raw events or caller PII into CloudWatch logs.
/// - Managed CloudWatch log groups live outside AWS Lambda's default
///   /aws/lambda/{functionName} namespace and each Function's LoggingConfig
///   routes logs to its managed group.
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

    [Theory]
    [InlineData("whispa", "dev", "connect-lambda", "/whispa/dev/lambda/connect-lambda")]
    [InlineData("whispa", "prod", "eventbridge-consumer", "/whispa/prod/lambda/eventbridge-consumer")]
    [InlineData("aws", "lambda", "connect-lambda", "/aws/lambda/lambda/connect-lambda")]
    public void ManagedLogGroupName_DoesNotCollide_With_AwsDefaultLambdaLogGroup(
        string projectName,
        string environment,
        string suffix,
        string expected)
    {
        var logGroupName = LambdaStack.ManagedLogGroupName(projectName, environment, suffix);
        var defaultAwsLogGroup = $"/aws/lambda/{projectName}-{environment}-{suffix}";

        Assert.Equal(expected, logGroupName);
        Assert.NotEqual(defaultAwsLogGroup, logGroupName);
        // AWS Lambda function names cannot contain '/', so a 4-segment path can
        // never collide with /aws/lambda/{functionName} (which always has 3 segments).
        Assert.Equal(4, logGroupName.Split('/', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task LambdaStack_Wires_Function_LoggingConfig_To_Managed_LogGroup()
    {
        var mocks = new LambdaTestMocks();
        await RunWithPulumiConfigAsync(
            mocks,
            new Dictionary<string, string>
            {
                ["aws:region"] = "ap-southeast-2",
                ["whispa:projectName"] = "whispa",
                ["whispa:environment"] = "dev",
                ["whispa:logRetentionDays"] = "30",
            },
            () =>
            {
                var config = new WhispaConfig();
                _ = new LambdaStack(
                    "connect-lambda",
                    config,
                    backendUrl: Output.Create("https://api.example.com"),
                    connectApiKeySecretArn: Output.Create("arn:aws:secretsmanager:ap-southeast-2:123456789012:secret:whispa/dev/connect-api-key"));
            });

        var logGroup = Assert.Single(mocks.Resources, r => r.Type == "aws:cloudwatch/logGroup:LogGroup");
        var function = Assert.Single(mocks.Resources, r => r.Type == "aws:lambda/function:Function");

        var logGroupName = Assert.IsType<string>(logGroup.Inputs["name"]);
        var functionName = Assert.IsType<string>(function.Inputs["name"]);

        Assert.Equal("/whispa/dev/lambda/connect-lambda", logGroupName);
        Assert.NotEqual($"/aws/lambda/{functionName}", logGroupName);
        Assert.DoesNotContain("/aws/lambda/", logGroupName);
        Assert.Equal(30, Convert.ToInt32(logGroup.Inputs["retentionInDays"]));

        var loggingConfig = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(function.Inputs["loggingConfig"]);
        Assert.Equal("Text", Assert.IsType<string>(loggingConfig["logFormat"]));
        Assert.Equal(logGroupName, Assert.IsType<string>(loggingConfig["logGroup"]));

        // AWSLambdaBasicExecutionRole covers custom CloudWatch log groups (Resource: "*"),
        // and no inline policy restricts logs:* to /aws/lambda/*.
        var basicExecAttachment = Assert.Single(
            mocks.Resources,
            r => r.Type == "aws:iam/rolePolicyAttachment:RolePolicyAttachment");
        Assert.Equal(
            "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole",
            Assert.IsType<string>(basicExecAttachment.Inputs["policyArn"]));
        Assert.All(
            mocks.Resources.Where(r => r.Type == "aws:iam/rolePolicy:RolePolicy"),
            r => Assert.DoesNotContain("/aws/lambda/", Assert.IsType<string>(r.Inputs["policy"])));
    }

    [Fact]
    public async Task EventBridgeStack_Wires_Function_LoggingConfig_To_Managed_LogGroup()
    {
        var mocks = new LambdaTestMocks();
        await RunWithPulumiConfigAsync(
            mocks,
            new Dictionary<string, string>
            {
                ["aws:region"] = "ap-southeast-2",
                ["whispa:projectName"] = "whispa",
                ["whispa:environment"] = "dev",
                ["whispa:logRetentionDays"] = "30",
                ["whispa:connectInstanceId"] = "a1b2c3d4-5678-90ab-cdef-EXAMPLE11111",
            },
            () =>
            {
                var config = new WhispaConfig();
                _ = new EventBridgeStack(
                    "eventbridge",
                    config,
                    backendUrl: Output.Create("https://api.example.com"),
                    connectApiKeySecretArn: Output.Create("arn:aws:secretsmanager:ap-southeast-2:123456789012:secret:whispa/dev/connect-api-key"));
            });

        var logGroup = Assert.Single(mocks.Resources, r => r.Type == "aws:cloudwatch/logGroup:LogGroup");
        var function = Assert.Single(mocks.Resources, r => r.Type == "aws:lambda/function:Function");

        var logGroupName = Assert.IsType<string>(logGroup.Inputs["name"]);
        var functionName = Assert.IsType<string>(function.Inputs["name"]);

        Assert.Equal("/whispa/dev/lambda/eventbridge-consumer", logGroupName);
        Assert.NotEqual($"/aws/lambda/{functionName}", logGroupName);
        Assert.DoesNotContain("/aws/lambda/", logGroupName);
        Assert.Equal(30, Convert.ToInt32(logGroup.Inputs["retentionInDays"]));

        var loggingConfig = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(function.Inputs["loggingConfig"]);
        Assert.Equal("Text", Assert.IsType<string>(loggingConfig["logFormat"]));
        Assert.Equal(logGroupName, Assert.IsType<string>(loggingConfig["logGroup"]));

        // AWSLambdaBasicExecutionRole covers custom CloudWatch log groups (Resource: "*"),
        // and no inline policy restricts logs:* to /aws/lambda/*.
        var basicExecAttachment = Assert.Single(
            mocks.Resources,
            r => r.Type == "aws:iam/rolePolicyAttachment:RolePolicyAttachment");
        Assert.Equal(
            "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole",
            Assert.IsType<string>(basicExecAttachment.Inputs["policyArn"]));
        Assert.All(
            mocks.Resources.Where(r => r.Type == "aws:iam/rolePolicy:RolePolicy"),
            r => Assert.DoesNotContain("/aws/lambda/", Assert.IsType<string>(r.Inputs["policy"])));
    }

    private static async Task RunWithPulumiConfigAsync(
        IMocks mocks,
        IDictionary<string, string> configValues,
        Action createResources)
    {
        var previousConfig = Environment.GetEnvironmentVariable("PULUMI_CONFIG");
        try
        {
            Environment.SetEnvironmentVariable("PULUMI_CONFIG", JsonSerializer.Serialize(configValues));
            await Deployment.TestAsync(
                mocks,
                new TestOptions
                {
                    ProjectName = "whispa-aws",
                    StackName = "dev",
                    IsPreview = false,
                },
                createResources);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PULUMI_CONFIG", previousConfig);
        }
    }

    private sealed record RecordedResource(string Type, string Name, ImmutableDictionary<string, object> Inputs);

    private sealed class LambdaTestMocks : IMocks
    {
        public ConcurrentBag<RecordedResource> Resources { get; } = [];

        public Task<(string? id, object state)> NewResourceAsync(MockResourceArgs args)
        {
            var type = args.Type ?? string.Empty;
            var name = args.Name ?? string.Empty;
            Resources.Add(new RecordedResource(type, name, args.Inputs));

            var outputs = ImmutableDictionary.CreateBuilder<string, object>();
            outputs.AddRange(args.Inputs);

            var logicalName = args.Inputs.TryGetValue("name", out var rawName) && rawName is string n && !string.IsNullOrEmpty(n)
                ? n
                : name;

            if (!outputs.ContainsKey("name"))
            {
                outputs["name"] = logicalName;
            }

            if (!outputs.ContainsKey("arn"))
            {
                outputs["arn"] = $"arn:aws:mock:ap-southeast-2:123456789012:{type}/{logicalName}";
            }

            return Task.FromResult<(string? id, object state)>((args.Id ?? $"{name}-id", outputs.ToImmutable()));
        }

        public Task<object> CallAsync(MockCallArgs args)
        {
            if (args.Token == "aws:index/getCallerIdentity:getCallerIdentity")
            {
                return Task.FromResult<object>(new Dictionary<string, object>
                {
                    ["accountId"] = "123456789012",
                    ["arn"] = "arn:aws:iam::123456789012:root",
                    ["id"] = "123456789012",
                    ["userId"] = "123456789012",
                });
            }

            return Task.FromResult<object>(new Dictionary<string, object>());
        }
    }
}
