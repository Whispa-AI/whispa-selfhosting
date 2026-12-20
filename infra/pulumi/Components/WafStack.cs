using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Pulumi;
using Pulumi.Aws.WafV2;
using Pulumi.Aws.WafV2.Inputs;
using Whispa.Aws.Pulumi.Configuration;

namespace Whispa.Aws.Pulumi.Components;

/// <summary>
/// Provisions a regional AWS WAFv2 Web ACL with AWS managed rule groups for the
/// Application Load Balancer. Starts in Count mode by default so operators can
/// verify real traffic in CloudWatch metrics before enforcing blocking.
/// Request sampling and full request logging stay disabled so customer request
/// payloads and headers are not stored in AWS WAF.
/// </summary>
public class WafStack : ComponentResource
{
    public const string ModeCount = "count";
    public const string ModeBlock = "block";
    public const string AwsVendorName = "AWS";

    /// <summary>
    /// Managed rule groups attached in priority order (total capacity: 925 WCU,
    /// within the 1,500 WCU default Web ACL limit).
    /// </summary>
    public static readonly string[] ManagedRuleGroups =
    [
        "AWSManagedRulesAmazonIpReputationList",
        "AWSManagedRulesKnownBadInputsRuleSet",
        "AWSManagedRulesCommonRuleSet",
    ];

    /// <summary>
    /// Sub-rules kept in Count mode by default even when wafMode is "block".
    /// Whispa accepts multipart audio, CSV and screenshot uploads (> 8 KB) through
    /// the ALB; AWSManagedRulesCommonRuleSet's SizeRestrictions_BODY rejects bodies
    /// over 8 KB and would block those uploads. The backend enforces per-endpoint
    /// upload size limits.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string[]> DefaultRuleCountOverrides =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["AWSManagedRulesCommonRuleSet"] = ["SizeRestrictions_BODY"],
        };

    private static readonly Regex InvalidMetricCharRegex = new(@"[^0-9A-Za-z_-]", RegexOptions.Compiled);

    public sealed record RuleSpec(
        string Name,
        int Priority,
        string VendorName,
        bool OverrideToCount,
        string[] CountOverrideRules);

    public Output<string> WebAclArn { get; }
    public Output<string> WebAclName { get; }

    public WafStack(
        string name,
        WhispaConfig config,
        ComponentResourceOptions? options = null)
        : base("whispa:security:WafStack", name, options)
    {
        var webAclName = SanitizeMetricName(config.ResourceName("waf"));
        var specs = BuildRuleSpecs(config.WafMode, config.WafRuleCountOverrides);

        var rules = specs.Select(spec =>
        {
            var managedGroupArgs = new WebAclRuleStatementManagedRuleGroupStatementArgs
            {
                Name = spec.Name,
                VendorName = spec.VendorName,
            };

            if (spec.CountOverrideRules.Length > 0)
            {
                managedGroupArgs.RuleActionOverrides = spec.CountOverrideRules
                    .Select(ruleName => new WebAclRuleStatementManagedRuleGroupStatementRuleActionOverrideArgs
                    {
                        Name = ruleName,
                        ActionToUse = new WebAclRuleStatementManagedRuleGroupStatementRuleActionOverrideActionToUseArgs
                        {
                            Count = new WebAclRuleStatementManagedRuleGroupStatementRuleActionOverrideActionToUseCountArgs(),
                        },
                    })
                    .ToArray();
            }

            return new WebAclRuleArgs
            {
                Name = spec.Name,
                Priority = spec.Priority,
                OverrideAction = spec.OverrideToCount
                    ? new WebAclRuleOverrideActionArgs { Count = new WebAclRuleOverrideActionCountArgs() }
                    : new WebAclRuleOverrideActionArgs { None = new WebAclRuleOverrideActionNoneArgs() },
                Statement = new WebAclRuleStatementArgs
                {
                    ManagedRuleGroupStatement = managedGroupArgs,
                },
                VisibilityConfig = new WebAclRuleVisibilityConfigArgs
                {
                    CloudwatchMetricsEnabled = true,
                    MetricName = SanitizeMetricName(spec.Name),
                    SampledRequestsEnabled = false,
                },
            };
        }).ToArray();

        var acl = new WebAcl($"{name}-acl", new WebAclArgs
        {
            Name = webAclName,
            Description = BuildDescription(config.WafMode),
            Scope = "REGIONAL",
            DefaultAction = new WebAclDefaultActionArgs
            {
                Allow = new WebAclDefaultActionAllowArgs(),
            },
            Rules = rules,
            VisibilityConfig = new WebAclVisibilityConfigArgs
            {
                CloudwatchMetricsEnabled = true,
                MetricName = webAclName,
                SampledRequestsEnabled = false,
            },
            Tags = new InputMap<string>
            {
                ["Name"] = webAclName,
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        WebAclArn = acl.Arn;
        WebAclName = acl.Name;

        RegisterOutputs(new Dictionary<string, object?>
        {
            ["webAclArn"] = WebAclArn,
            ["webAclName"] = WebAclName,
        });
    }

    /// <summary>
    /// Builds deterministic managed rule specifications for the requested mode and
    /// per-group sub-rule Count overrides.
    /// </summary>
    public static RuleSpec[] BuildRuleSpecs(
        string wafMode,
        IReadOnlyDictionary<string, string[]>? customRuleCountOverrides = null)
    {
        var normalizedMode = NormalizeMode(wafMode);
        var overrideToCount = normalizedMode == ModeCount;

        return ManagedRuleGroups.Select((group, priority) =>
        {
            var overrides = new HashSet<string>(StringComparer.Ordinal);
            if (DefaultRuleCountOverrides.TryGetValue(group, out var defaults))
            {
                foreach (var rule in defaults)
                {
                    overrides.Add(rule);
                }
            }

            if (customRuleCountOverrides is not null && customRuleCountOverrides.TryGetValue(group, out var custom))
            {
                foreach (var rule in custom)
                {
                    overrides.Add(rule.Trim());
                }
            }

            return new RuleSpec(
                Name: group,
                Priority: priority,
                VendorName: AwsVendorName,
                OverrideToCount: overrideToCount,
                CountOverrideRules: overrides.OrderBy(r => r, StringComparer.Ordinal).ToArray());
        }).ToArray();
    }

    public static string NormalizeMode(string? wafMode) =>
        string.IsNullOrWhiteSpace(wafMode) ? ModeCount : wafMode.Trim().ToLowerInvariant();

    /// <summary>
    /// AWS WAFv2 descriptions permit only [\w+=:#@/\-,\.\s] (no parentheses, etc.).
    /// </summary>
    public static string BuildDescription(string wafMode) =>
        NormalizeMode(wafMode) == ModeBlock
            ? "AWS managed rules in Block mode. No request sampling or request logging."
            : "AWS managed rules in Count mode pending traffic review. No request sampling or request logging.";

    /// <summary>
    /// AWS WAFv2 Web ACL and CloudWatch metric names allow [0-9A-Za-z_-] up to 128 chars.
    /// </summary>
    public static string SanitizeMetricName(string raw)
    {
        var sanitized = InvalidMetricCharRegex.Replace(raw.Trim(), "-");
        return sanitized.Length <= 128 ? sanitized : sanitized[..128];
    }
}
