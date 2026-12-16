using Whispa.Aws.Pulumi.Configuration;
using Xunit;

namespace Whispa.Aws.Pulumi.Tests;

/// <summary>
/// Which environments count as production. A production environment that is
/// not recognised loses deletion protection on its database and load balancer
/// and is deleted without a final snapshot.
/// </summary>
public class ProductionEnvironmentTests
{
    [Theory]
    [InlineData("prod")]
    [InlineData("PROD")]
    [InlineData("production")]
    [InlineData("PRODUCTION")]
    [InlineData("corp-prod")]
    [InlineData("acme-prod")]
    [InlineData("acme_prod")]
    [InlineData("acme-production")]
    [InlineData("acme_production")]
    public void Production_Environment_Names_Are_Recognised(string environment)
    {
        Assert.True(WhispaConfig.IsProductionEnvironment(environment));
    }

    [Theory]
    [InlineData("")]
    [InlineData("dev")]
    [InlineData("test")]
    [InlineData("staging")]
    [InlineData("corp-test")]
    [InlineData("prod-copy")]
    [InlineData("preprod")]
    public void Other_Names_Are_Not_Production(string environment)
    {
        Assert.False(WhispaConfig.IsProductionEnvironment(environment));
    }
}
