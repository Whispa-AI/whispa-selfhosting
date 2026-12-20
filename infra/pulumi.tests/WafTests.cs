using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Whispa.Aws.Pulumi.Components;
using Whispa.Aws.Pulumi.Configuration;
using Xunit;

namespace Whispa.Aws.Pulumi.Tests;

/// <summary>
/// Pins managed ALB WAF configuration validation, managed rule groups,
/// Count/Block mode transitions, default upload-safe Count overrides, and
/// AWS WAFv2 naming/description constraints.
/// </summary>
public class WafTests
{
    // AWS WAFv2 documented patterns for Web ACL description and metric/ACL names.
    private static readonly Regex AwsDescriptionPattern =
        new(@"^[\w+=:#@/\-,\.][\w+=:#@/\-,\.\s]+[\w+=:#@/\-,\.]$", RegexOptions.Compiled);

    private static readonly Regex AwsMetricNamePattern =
        new(@"^[0-9A-Za-z_-]{1,128}$", RegexOptions.Compiled);

    [Fact]
    public void ValidateWafConfig_Rejects_Both_EnableWaf_And_WafWebAclArn()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WhispaConfig.ValidateWafConfig(
                enableWaf: true,
                wafWebAclArn: "arn:aws:wafv2:ap-southeast-2:123456789012:regional/webacl/existing/abc",
                wafMode: "count"));

        Assert.Contains("cannot both be set", ex.Message);
    }

    [Theory]
    [InlineData("enforce")]
    [InlineData("allow")]
    [InlineData("monitor")]
    public void ValidateWafConfig_Rejects_Unknown_Mode(string invalidMode)
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            WhispaConfig.ValidateWafConfig(enableWaf: true, wafWebAclArn: null, wafMode: invalidMode));

        Assert.Contains("wafMode", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("count")]
    [InlineData("COUNT")]
    [InlineData("block")]
    [InlineData("Block")]
    public void ValidateWafConfig_Accepts_Valid_Modes(string? mode)
    {
        WhispaConfig.ValidateWafConfig(enableWaf: true, wafWebAclArn: null, wafMode: mode);
    }

    [Fact]
    public void ValidateWafConfig_Rejects_Unknown_Managed_Rule_Group_Override()
    {
        var overrides = new Dictionary<string, string[]>
        {
            ["AWSManagedRulesDoesNotExist"] = ["SomeRule"],
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            WhispaConfig.ValidateWafConfig(enableWaf: true, wafWebAclArn: null, wafMode: "block", overrides));

        Assert.Contains("unknown managed rule group", ex.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("rule with spaces")]
    [InlineData("rule/slash")]
    public void ValidateWafConfig_Rejects_Invalid_SubRule_Name(string invalidRule)
    {
        var overrides = new Dictionary<string, string[]>
        {
            ["AWSManagedRulesCommonRuleSet"] = [invalidRule],
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            WhispaConfig.ValidateWafConfig(enableWaf: true, wafWebAclArn: null, wafMode: "block", overrides));

        Assert.Contains("invalid rule name", ex.Message);
    }

    [Fact]
    public void BuildRuleSpecs_CountMode_Overrides_All_Managed_Groups_To_Count()
    {
        var specs = WafStack.BuildRuleSpecs("count");

        Assert.Equal(3, specs.Length);
        Assert.Equal(
            new[]
            {
                "AWSManagedRulesAmazonIpReputationList",
                "AWSManagedRulesKnownBadInputsRuleSet",
                "AWSManagedRulesCommonRuleSet",
            },
            specs.Select(s => s.Name).ToArray());
        Assert.Equal(new[] { 0, 1, 2 }, specs.Select(s => s.Priority).ToArray());
        Assert.All(specs, s =>
        {
            Assert.Equal("AWS", s.VendorName);
            Assert.True(s.OverrideToCount);
        });
    }

    [Fact]
    public void BuildRuleSpecs_BlockMode_Enforces_Groups_While_Keeping_Body_Size_In_Count()
    {
        var specs = WafStack.BuildRuleSpecs("block");

        Assert.All(specs, s => Assert.False(s.OverrideToCount));

        var common = specs.Single(s => s.Name == "AWSManagedRulesCommonRuleSet");
        Assert.Contains("SizeRestrictions_BODY", common.CountOverrideRules);

        var reputation = specs.Single(s => s.Name == "AWSManagedRulesAmazonIpReputationList");
        Assert.Empty(reputation.CountOverrideRules);
    }

    [Fact]
    public void BuildRuleSpecs_Merges_Custom_Count_Overrides_Without_Duplicates()
    {
        var custom = new Dictionary<string, string[]>
        {
            ["AWSManagedRulesCommonRuleSet"] = ["SizeRestrictions_BODY", "NoUserAgent_HEADER"],
            ["AWSManagedRulesKnownBadInputsRuleSet"] = ["Log4JRCE_BODY"],
        };

        var specs = WafStack.BuildRuleSpecs("block", custom);

        var common = specs.Single(s => s.Name == "AWSManagedRulesCommonRuleSet");
        Assert.Equal(new[] { "NoUserAgent_HEADER", "SizeRestrictions_BODY" }, common.CountOverrideRules);

        var badInputs = specs.Single(s => s.Name == "AWSManagedRulesKnownBadInputsRuleSet");
        Assert.Equal(new[] { "Log4JRCE_BODY" }, badInputs.CountOverrideRules);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("block")]
    public void BuildDescription_Matches_Aws_WafV2_Pattern(string mode)
    {
        var description = WafStack.BuildDescription(mode);
        Assert.Matches(AwsDescriptionPattern, description);
    }

    [Theory]
    [InlineData("whispa-dev-waf", "whispa-dev-waf")]
    [InlineData("whispa-acme.demo-waf", "whispa-acme-demo-waf")]
    [InlineData("AWSManagedRulesCommonRuleSet", "AWSManagedRulesCommonRuleSet")]
    public void SanitizeMetricName_Produces_Valid_Aws_WafV2_Name(string raw, string expected)
    {
        var sanitized = WafStack.SanitizeMetricName(raw);
        Assert.Equal(expected, sanitized);
        Assert.Matches(AwsMetricNamePattern, sanitized);
    }
}
