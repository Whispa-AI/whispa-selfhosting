using System.Linq;
using System.Text.Json;
using Whispa.Aws.Pulumi.Components;
using Xunit;

namespace Whispa.Aws.Pulumi.Tests;

/// <summary>
/// Pins IAM confused-deputy trust conditions, least-privilege resource scoping,
/// and Fargate container capability hardening.
/// </summary>
public class IamAndIsolationTests
{
    [Fact]
    public void EcsTasksAssumeRolePolicy_Restricts_To_This_Account()
    {
        var statement = JsonDocument.Parse(IamStack.EcsTasksAssumeRolePolicy("123456789012"))
            .RootElement.GetProperty("Statement").EnumerateArray().Single();

        Assert.Equal("Allow", statement.GetProperty("Effect").GetString());
        Assert.Equal("sts:AssumeRole", statement.GetProperty("Action").GetString());
        Assert.Equal(
            "ecs-tasks.amazonaws.com",
            statement.GetProperty("Principal").GetProperty("Service").GetString());
        var condition = statement.GetProperty("Condition");
        Assert.Equal(
            "123456789012",
            condition.GetProperty("StringEquals").GetProperty("aws:SourceAccount").GetString());
        Assert.Equal(
            "arn:aws:ecs:*:123456789012:*",
            condition.GetProperty("ArnLike").GetProperty("aws:SourceArn").GetString());
    }

    [Fact]
    public void TaskProtectionPolicy_Scopes_Region_Account_And_Cluster()
    {
        var statement = JsonDocument.Parse(
                IamStack.BuildTaskProtectionPolicy("ap-southeast-2", "123456789012", "whispa-prod-cluster"))
            .RootElement.GetProperty("Statement").EnumerateArray().Single();

        Assert.Equal(
            "arn:aws:ecs:ap-southeast-2:123456789012:task/whispa-prod-cluster/*",
            statement.GetProperty("Resource").GetString());
    }

    [Fact]
    public void KvsPolicy_Scopes_Stream_Arn_To_Region_And_Account()
    {
        var statements = JsonDocument.Parse(
                IamStack.BuildKvsPolicy("ap-southeast-2", "123456789012", "connect-stream"))
            .RootElement.GetProperty("Statement").EnumerateArray().ToArray();

        var access = statements.Single(s => s.GetProperty("Sid").GetString() == "KinesisVideoAccess");
        Assert.Equal(
            "arn:aws:kinesisvideo:ap-southeast-2:123456789012:stream/connect-stream-*",
            access.GetProperty("Resource").GetString());
    }

    [Fact]
    public void S3ReplicationAssumeRolePolicy_Restricts_To_Account_And_Source_Bucket()
    {
        var bucketArn = "arn:aws:s3:::whispa-prod-audio-12345";
        var statement = JsonDocument.Parse(
                StorageStack.ReplicationAssumeRolePolicy("123456789012", bucketArn))
            .RootElement.GetProperty("Statement").EnumerateArray().Single();

        Assert.Equal(
            "s3.amazonaws.com",
            statement.GetProperty("Principal").GetProperty("Service").GetString());
        var condition = statement.GetProperty("Condition");
        Assert.Equal(
            "123456789012",
            condition.GetProperty("StringEquals").GetProperty("aws:SourceAccount").GetString());
        Assert.Equal(
            bucketArn,
            condition.GetProperty("ArnLike").GetProperty("aws:SourceArn").GetString());
    }

    [Fact]
    public void DefaultLinuxParameters_Drops_All_Capabilities()
    {
        var json = JsonSerializer.Serialize(ComputeStack.DefaultLinuxParameters());
        var drop = JsonDocument.Parse(json)
            .RootElement.GetProperty("capabilities").GetProperty("drop")
            .EnumerateArray().Select(e => e.GetString()).ToArray();

        Assert.Equal(new[] { "ALL" }, drop);
    }
}
