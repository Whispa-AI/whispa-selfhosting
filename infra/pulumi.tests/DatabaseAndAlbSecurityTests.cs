using System.Linq;
using System.Text.Json;
using Whispa.Aws.Pulumi.Components;
using Xunit;

namespace Whispa.Aws.Pulumi.Tests;

/// <summary>
/// Pins RDS audit-log export & SSL enforcement and ALB path gating / access-log policy.
/// </summary>
public class DatabaseAndAlbSecurityTests
{
    [Fact]
    public void Database_Exports_Postgres_And_Upgrade_Logs_To_CloudWatch()
    {
        Assert.Contains("postgresql", DatabaseStack.CloudwatchLogsExports);
        Assert.Contains("upgrade", DatabaseStack.CloudwatchLogsExports);
    }

    [Fact]
    public void Database_Parameters_Enforce_Ssl_And_PgAudit()
    {
        var parameters = DatabaseStack.RequiredPostgresParameters();

        var forceSsl = parameters.Single(p => p.Name == "rds.force_ssl");
        Assert.Equal("1", forceSsl.Value);
        Assert.Equal("pending-reboot", forceSsl.ApplyMethod);

        var preload = parameters.Single(p => p.Name == "shared_preload_libraries");
        Assert.Contains("pgaudit", preload.Value);
    }

    [Fact]
    public void Alb_Backend_Rules_Hide_Api_Docs_When_Disabled_And_Keep_Priorities_Stable()
    {
        var hidden = ComputeStack.BackendPathRules(exposeApiDocs: false);
        var paths = hidden.Select(r => r.PathPattern).ToArray();

        Assert.Equal(new[] { "/api/*", "/auth/*", "/health", "/ws/*" }, paths);
        Assert.DoesNotContain("/docs", paths);
        Assert.DoesNotContain("/openapi.json", paths);
        Assert.DoesNotContain("/redoc", paths);

        var exposed = ComputeStack.BackendPathRules(exposeApiDocs: true);
        Assert.Equal(8, exposed.Length);
        Assert.Equal(exposed.Length, exposed.Select(r => r.Priority).Distinct().Count());

        // Core routes keep identical priorities whether docs are exposed or not.
        foreach (var rule in hidden)
        {
            Assert.Contains(rule, exposed);
        }
    }

    [Fact]
    public void AlbAccessLogsBucketPolicy_Allows_Elb_And_Denies_Insecure_Transport()
    {
        var bucketArn = "arn:aws:s3:::whispa-prod-alb-logs-123";
        var elbArn = "arn:aws:iam::783225319266:root";
        var statements = JsonDocument.Parse(ComputeStack.AlbAccessLogsBucketPolicy(bucketArn, elbArn))
            .RootElement.GetProperty("Statement").EnumerateArray().ToArray();

        var allow = statements.Single(s => s.GetProperty("Sid").GetString() == "AllowAlbAccessLogs");
        Assert.Equal(elbArn, allow.GetProperty("Principal").GetProperty("AWS").GetString());
        Assert.Equal("s3:PutObject", allow.GetProperty("Action").GetString());
        Assert.Equal($"{bucketArn}/*", allow.GetProperty("Resource").GetString());

        var deny = statements.Single(s => s.GetProperty("Sid").GetString() == "DenyInsecureTransport");
        Assert.Equal("Deny", deny.GetProperty("Effect").GetString());
        Assert.Equal(
            "false",
            deny.GetProperty("Condition").GetProperty("Bool").GetProperty("aws:SecureTransport").GetString());
    }
}
