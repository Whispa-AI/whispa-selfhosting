using System;
using System.Collections.Generic;
using System.Linq;
using Pulumi;
using Pulumi.Aws.CloudWatch;
using Pulumi.Aws.Ecs;
using Pulumi.Aws.Ecs.Inputs;
using Pulumi.Aws.Alb;
using Pulumi.Aws.Alb.Inputs;
using Pulumi.Aws.S3;
using Pulumi.Aws.S3.Inputs;
using Pulumi.Aws.WafV2;
using Pulumi.Command.Local;
using System.Collections.Immutable;
using Whispa.Aws.Pulumi.Configuration;
using System.Text.Json;

namespace Whispa.Aws.Pulumi.Components;

/// <summary>
/// Creates ECS Fargate compute infrastructure:
/// - Application Load Balancer with HTTPS
/// - ECS Cluster
/// - Task Definitions (backend, frontend)
/// - ECS Services
/// - Target Groups and Listeners
/// </summary>
public class ComputeStack : ComponentResource
{
    /// <summary>ALB DNS name</summary>
    public Output<string> AlbDnsName { get; }

    /// <summary>ALB hosted zone ID (for Route53 alias records)</summary>
    public Output<string> AlbZoneId { get; }

    /// <summary>Backend service URL (internal)</summary>
    public Output<string> BackendUrl { get; }

    /// <summary>Frontend URL (public)</summary>
    public Output<string> FrontendUrl { get; }

    /// <summary>Backend ECS service ARN</summary>
    public Output<string> BackendServiceArn { get; }

    /// <summary>Frontend ECS service ARN</summary>
    public Output<string> FrontendServiceArn { get; }

    /// <summary>ALB ARN suffix, the LoadBalancer dimension of its CloudWatch metrics</summary>
    public Output<string> AlbArnSuffix { get; }

    /// <summary>Backend target group ARN suffix, the TargetGroup dimension of its CloudWatch metrics</summary>
    public Output<string> BackendTargetGroupArnSuffix { get; }

    /// <summary>Frontend target group ARN suffix, the TargetGroup dimension of its CloudWatch metrics</summary>
    public Output<string> FrontendTargetGroupArnSuffix { get; }

    /// <summary>
    /// Drops all Linux capabilities on Fargate containers (neither the FastAPI
    /// backend nor the Next.js frontend requires elevated capabilities).
    /// </summary>
    public static object DefaultLinuxParameters() => new
    {
        capabilities = new
        {
            drop = new[] { "ALL" },
        },
    };

    /// <summary>
    /// Path-based ALB listener rules routed to the backend target group, keeping
    /// existing priorities stable and omitting interactive docs paths unless enabled.
    /// </summary>
    public static (string NameSuffix, int Priority, string PathPattern)[] BackendPathRules(bool exposeApiDocs)
    {
        var rules = new List<(string NameSuffix, int Priority, string PathPattern)>
        {
            ("0", 10, "/api/*"),
            ("1", 11, "/auth/*"),
            ("2", 12, "/health"),
        };

        if (exposeApiDocs)
        {
            rules.Add(("3", 13, "/docs"));
            rules.Add(("4", 14, "/docs/*"));
            rules.Add(("5", 15, "/openapi.json"));
            rules.Add(("6", 16, "/redoc"));
        }

        rules.Add(("7", 17, "/ws/*"));
        return rules.ToArray();
    }

    /// <summary>
    /// Bucket policy allowing the regional AWS ELB service account to deliver
    /// ALB access logs while denying non-TLS transport.
    /// </summary>
    public static string AlbAccessLogsBucketPolicy(string bucketArn, string elbAccountArn) =>
        JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new object[]
            {
                new
                {
                    Sid = "AllowAlbAccessLogs",
                    Effect = "Allow",
                    Principal = new { AWS = elbAccountArn },
                    Action = "s3:PutObject",
                    Resource = $"{bucketArn}/*",
                },
                new
                {
                    Sid = "DenyInsecureTransport",
                    Effect = "Deny",
                    Principal = "*",
                    Action = "s3:*",
                    Resource = new[] { bucketArn, $"{bucketArn}/*" },
                    Condition = new
                    {
                        Bool = new Dictionary<string, string>
                        {
                            ["aws:SecureTransport"] = "false",
                        },
                    },
                },
            },
        });

    public ComputeStack(
        string name,
        WhispaConfig config,
        Input<string> certificateArn,
        Output<string> vpcId,
        Output<ImmutableArray<string>> publicSubnetIds,
        Output<ImmutableArray<string>> privateSubnetIds,
        Output<string> albSecurityGroupId,
        Output<string> ecsSecurityGroupId,
        Output<string> frontendEcsSecurityGroupId,
        Output<string> taskExecutionRoleArn,
        Output<string> taskRoleArn,
        Output<string> frontendTaskExecutionRoleArn,
        Output<string> frontendTaskRoleArn,
        Output<string> dbEndpoint,
        Output<int> dbPort,
        Output<string> audioBucketName,
        Output<string> backendLogGroupName,
        Output<string> frontendLogGroupName,
        Output<string> dbPasswordSecretArn,
        Output<string> appSecretsArn,
        Output<string> apiKeysSecretArn,
        Output<string> superuserPasswordSecretArn,
        // Inbound UDP media path (optional; see MediaIngressStack).
        Output<string>? mediaAdvertiseAddress = null,
        int[]? mediaPorts = null,
        Output<ImmutableArray<string>>? mediaTargetGroupArns = null,
        IReadOnlyList<Resource>? mediaListeners = null,
        // Managed or BYO regional WAFv2 Web ACL ARN (optional; see WafStack).
        Input<string>? wafWebAclArn = null,
        ComponentResourceOptions? options = null)
        : base("whispa:compute:ComputeStack", name, options)
    {
        var region = config.AwsRegion;
        // Media ingress is opt-in; absent it, the address resolves empty and the
        // backend falls back to its non-media audio source.
        var mediaAddress = mediaAdvertiseAddress ?? Output.Create(string.Empty);
        var mediaUdpPorts = mediaPorts ?? [];

        // Backend and frontend ship in lockstep: a newer frontend calls APIs an
        // older backend rejects. A full-ref override on one side is how they drift.
        var backendVersion = GetVersionFromImage(config.BackendImage);
        var frontendVersion = GetVersionFromImage(config.FrontendImage);
        if (backendVersion != frontendVersion)
        {
            Log.Warn(
                $"Backend image version '{backendVersion}' differs from frontend '{frontendVersion}'. " +
                "Unless this skew is deliberate, remove the whispa:backendImage/whispa:frontendImage override.",
                this);
        }

        // ===================
        // Application Load Balancer
        // ===================

        LoadBalancerAccessLogsArgs? albAccessLogs = null;
        BucketPolicy? albLogsPolicy = null;
        if (config.EnableAlbAccessLogs)
        {
            var albLogsBucket = new Bucket($"{name}-alb-logs", new BucketArgs
            {
                BucketPrefix = $"{config.ProjectName}-{config.Environment}-alb-logs-",
                ForceDestroy = !config.DeletionProtection,
                Tags = new InputMap<string>
                {
                    ["Name"] = config.ResourceName("alb-logs"),
                    ["Project"] = config.ProjectName,
                    ["Environment"] = config.Environment,
                },
            }, new CustomResourceOptions { Parent = this });

            var albLogsPab = new BucketPublicAccessBlock($"{name}-alb-logs-pab", new BucketPublicAccessBlockArgs
            {
                Bucket = albLogsBucket.Id,
                BlockPublicAcls = true,
                BlockPublicPolicy = true,
                IgnorePublicAcls = true,
                RestrictPublicBuckets = true,
            }, new CustomResourceOptions { Parent = this });

            new BucketServerSideEncryptionConfigurationV2($"{name}-alb-logs-sse", new BucketServerSideEncryptionConfigurationV2Args
            {
                Bucket = albLogsBucket.Id,
                Rules = new[]
                {
                    new BucketServerSideEncryptionConfigurationV2RuleArgs
                    {
                        ApplyServerSideEncryptionByDefault = new BucketServerSideEncryptionConfigurationV2RuleApplyServerSideEncryptionByDefaultArgs
                        {
                            SseAlgorithm = "AES256",
                        },
                    },
                },
            }, new CustomResourceOptions { Parent = this });

            new BucketLifecycleConfigurationV2($"{name}-alb-logs-lifecycle", new BucketLifecycleConfigurationV2Args
            {
                Bucket = albLogsBucket.Id,
                Rules = new[]
                {
                    new BucketLifecycleConfigurationV2RuleArgs
                    {
                        Id = "expire-alb-logs",
                        Status = "Enabled",
                        Filter = new BucketLifecycleConfigurationV2RuleFilterArgs(),
                        Expiration = new BucketLifecycleConfigurationV2RuleExpirationArgs
                        {
                            Days = config.AlbAccessLogsRetentionDays,
                        },
                    },
                },
            }, new CustomResourceOptions { Parent = this });

            var elbAccountArn = global::Pulumi.Aws.Elb.GetServiceAccount.Invoke().Apply(a => a.Arn);
            albLogsPolicy = new BucketPolicy($"{name}-alb-logs-policy", new BucketPolicyArgs
            {
                Bucket = albLogsBucket.Id,
                Policy = Output.Tuple(albLogsBucket.Arn, elbAccountArn)
                    .Apply(v => AlbAccessLogsBucketPolicy(v.Item1, v.Item2)),
            }, new CustomResourceOptions { Parent = this, DependsOn = { albLogsPab } });

            albAccessLogs = new LoadBalancerAccessLogsArgs
            {
                Bucket = albLogsBucket.BucketName,
                Enabled = true,
            };
        }

        var albArgs = new LoadBalancerArgs
        {
            Name = config.ResourceName("alb"),
            Internal = false,
            LoadBalancerType = "application",
            SecurityGroups = new[] { albSecurityGroupId },
            Subnets = publicSubnetIds,
            DropInvalidHeaderFields = true,
            EnableDeletionProtection = config.DeletionProtection,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("alb"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        };
        if (albAccessLogs is not null)
        {
            albArgs.AccessLogs = albAccessLogs;
        }

        var albOptions = new CustomResourceOptions { Parent = this };
        if (albLogsPolicy is not null)
        {
            albOptions.DependsOn = new InputList<Resource> { albLogsPolicy };
        }

        var alb = new LoadBalancer($"{name}-alb", albArgs, albOptions);

        var effectiveWafWebAclArn = wafWebAclArn
            ?? (string.IsNullOrWhiteSpace(config.WafWebAclArn) ? null : (Input<string>)config.WafWebAclArn);
        if (effectiveWafWebAclArn is not null)
        {
            new WebAclAssociation($"{name}-alb-waf", new WebAclAssociationArgs
            {
                ResourceArn = alb.Arn,
                WebAclArn = effectiveWafWebAclArn,
            }, new CustomResourceOptions { Parent = this });
        }

        AlbDnsName = alb.DnsName;
        AlbZoneId = alb.ZoneId;
        AlbArnSuffix = alb.ArnSuffix;

        // Backend target group
        // AWS Target Group names must be <= 32 chars and unique per region
        var backendTgName = TruncateTargetGroupName(config.ProjectName, config.Environment, "be");
        var backendTg = new TargetGroup($"{name}-backend-tg", new TargetGroupArgs
        {
            Name = backendTgName,
            Port = 8000,
            Protocol = "HTTP",
            VpcId = vpcId,
            TargetType = "ip",
            HealthCheck = new TargetGroupHealthCheckArgs
            {
                Path = "/health",
                Protocol = "HTTP",
                Port = "8000",
                // A 10s interval lets a new task pass its two checks in ~20s
                // rather than up to a minute, the longest wait in a rollout.
                // Nine failures keep the 90s a task had before ECS replaces it.
                HealthyThreshold = 2,
                UnhealthyThreshold = 9,
                Timeout = 5,
                Interval = 10,
                Matcher = "200",
            },
            // Long API requests (imports, exports) get this long to finish
            // on the old task.
            DeregistrationDelay = 30,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("backend-tg"),
            },
        }, new CustomResourceOptions { Parent = this });

        BackendTargetGroupArnSuffix = backendTg.ArnSuffix;

        // Frontend target group
        var frontendTgName = TruncateTargetGroupName(config.ProjectName, config.Environment, "fe");
        var frontendTg = new TargetGroup($"{name}-frontend-tg", new TargetGroupArgs
        {
            Name = frontendTgName,
            Port = 3000,
            Protocol = "HTTP",
            VpcId = vpcId,
            TargetType = "ip",
            HealthCheck = new TargetGroupHealthCheckArgs
            {
                Path = "/",
                Protocol = "HTTP",
                Port = "3000",
                HealthyThreshold = 2,
                UnhealthyThreshold = 9,
                Timeout = 5,
                Interval = 10,
                Matcher = "200",
            },
            // Page and asset requests are short, so the old task need not
            // linger the 30s the backend's gets.
            DeregistrationDelay = 10,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("frontend-tg"),
            },
        }, new CustomResourceOptions { Parent = this });

        FrontendTargetGroupArnSuffix = frontendTg.ArnSuffix;

        // HTTP listener - redirect to HTTPS
        new Listener($"{name}-http-listener", new ListenerArgs
        {
            LoadBalancerArn = alb.Arn,
            Port = 80,
            Protocol = "HTTP",
            DefaultActions = new[]
            {
                new ListenerDefaultActionArgs
                {
                    Type = "redirect",
                    Redirect = new ListenerDefaultActionRedirectArgs
                    {
                        Port = "443",
                        Protocol = "HTTPS",
                        StatusCode = "HTTP_301",
                    },
                },
            },
        }, new CustomResourceOptions { Parent = this });

        // HTTPS listener - route to frontend by default, backend via host/path rules
        var httpsListener = new Listener($"{name}-https-listener", new ListenerArgs
        {
            LoadBalancerArn = alb.Arn,
            Port = 443,
            Protocol = "HTTPS",
            // TLS 1.2 limited to AEAD suites (no CBC), plus hybrid post-quantum key exchange.
            SslPolicy = "ELBSecurityPolicy-TLS13-1-2-Res-PQ-2025-09",
            CertificateArn = certificateArn,
            DefaultActions = new[]
            {
                new ListenerDefaultActionArgs
                {
                    Type = "forward",
                    TargetGroupArn = frontendTg.Arn,
                },
            },
        }, new CustomResourceOptions { Parent = this });

        // Redirect www.<domain> to the canonical apex/subdomain so cookies and CORS
        // always stay on FrontendUrl (matches DnsStack's www CNAME and CertificateStack's www SAN).
        if (!config.DomainName.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            new ListenerRule($"{name}-www-redirect-rule", new ListenerRuleArgs
            {
                ListenerArn = httpsListener.Arn,
                Priority = 4,
                Conditions = new[]
                {
                    new ListenerRuleConditionArgs
                    {
                        HostHeader = new ListenerRuleConditionHostHeaderArgs
                        {
                            Values = new[] { $"www.{config.DomainName}" },
                        },
                    },
                },
                Actions = new[]
                {
                    new ListenerRuleActionArgs
                    {
                        Type = "redirect",
                        Redirect = new ListenerRuleActionRedirectArgs
                        {
                            Protocol = "HTTPS",
                            Port = "443",
                            Host = config.DomainName,
                            Path = "/#{path}",
                            Query = "#{query}",
                            StatusCode = "HTTP_301",
                        },
                    },
                },
            }, new CustomResourceOptions { Parent = this });
        }

        // Route all requests for the API domain to backend
        if (!string.IsNullOrWhiteSpace(config.ApiDomainName) &&
            !string.Equals(config.ApiDomainName, config.DomainName, StringComparison.OrdinalIgnoreCase))
        {
            new ListenerRule($"{name}-backend-host-rule", new ListenerRuleArgs
            {
                ListenerArn = httpsListener.Arn,
                Priority = 5,
                Conditions = new[]
                {
                    new ListenerRuleConditionArgs
                    {
                        HostHeader = new ListenerRuleConditionHostHeaderArgs
                        {
                            Values = new[] { config.ApiDomainName },
                        },
                    },
                },
                Actions = new[]
                {
                    new ListenerRuleActionArgs
                    {
                        Type = "forward",
                        TargetGroupArn = backendTg.Arn,
                    },
                },
            }, new CustomResourceOptions { Parent = this });
        }

        // Route /api/* and other backend paths to backend (interactive docs gated by exposeApiDocs)
        foreach (var (suffix, priority, pathPattern) in BackendPathRules(config.ExposeApiDocs))
        {
            new ListenerRule($"{name}-backend-rule-{suffix}", new ListenerRuleArgs
            {
                ListenerArn = httpsListener.Arn,
                Priority = priority,
                Conditions = new[]
                {
                    new ListenerRuleConditionArgs
                    {
                        PathPattern = new ListenerRuleConditionPathPatternArgs
                        {
                            Values = new[] { pathPattern },
                        },
                    },
                },
                Actions = new[]
                {
                    new ListenerRuleActionArgs
                    {
                        Type = "forward",
                        TargetGroupArn = backendTg.Arn,
                    },
                },
            }, new CustomResourceOptions { Parent = this });
        }

        // ===================
        // ECS Cluster
        // ===================

        ClusterConfigurationArgs? clusterConfiguration = null;
        if (config.EnableEcsExec)
        {
            var execAuditLogGroup = new LogGroup($"{name}-ecs-exec-audit", new LogGroupArgs
            {
                Name = $"/ecs/{config.ResourceName("exec-audit")}",
                RetentionInDays = config.LogRetentionDays,
                Tags = new InputMap<string>
                {
                    ["Name"] = config.ResourceName("ecs-exec-audit"),
                    ["Project"] = config.ProjectName,
                    ["Environment"] = config.Environment,
                },
            }, new CustomResourceOptions { Parent = this });

            clusterConfiguration = new ClusterConfigurationArgs
            {
                ExecuteCommandConfiguration = new ClusterConfigurationExecuteCommandConfigurationArgs
                {
                    Logging = "OVERRIDE",
                    LogConfiguration = new ClusterConfigurationExecuteCommandConfigurationLogConfigurationArgs
                    {
                        CloudWatchLogGroupName = execAuditLogGroup.Name,
                        CloudWatchEncryptionEnabled = false,
                    },
                },
            };
        }

        var clusterArgs = new ClusterArgs
        {
            Name = config.ResourceName("cluster"),
            Settings = new[]
            {
                new ClusterSettingArgs
                {
                    Name = "containerInsights",
                    Value = "enabled",
                },
            },
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("cluster"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        };
        if (clusterConfiguration is not null)
        {
            clusterArgs.Configuration = clusterConfiguration;
        }

        var cluster = new Cluster($"{name}-cluster", clusterArgs, new CustomResourceOptions { Parent = this });

        // ===================
        // Backend Task Definition
        // ===================

        var backendContainerDef = Output.Tuple(
            dbEndpoint,
            dbPort,
            audioBucketName,
            backendLogGroupName,
            dbPasswordSecretArn,
            appSecretsArn,
            apiKeysSecretArn,
            superuserPasswordSecretArn
        ).Apply(values => config.ExtraSecrets.Apply(extraSecrets =>
            mediaAddress.Apply(mediaAdvertise =>
        {
            var dbHost = values.Item1;
            var dbPortValue = values.Item2;
            var bucket = values.Item3;
            var logGroup = values.Item4;
            var dbSecretArn = values.Item5;
            var appSecretArn = values.Item6;
            var apiSecretArn = values.Item7;
            var superuserSecretArn = values.Item8;

            return JsonSerializer.Serialize(new[]
            {
                new
                {
                    name = "backend",
                    image = config.BackendImage,
                    essential = true,
                    linuxParameters = DefaultLinuxParameters(),
                    // SIGTERM -> SIGKILL window (Fargate default is 30s, max 120s).
                    // Normally the drain machinery empties the task BEFORE ECS stops
                    // it, so this is headroom for call finalization on non-drain
                    // stops (whispa docs/zero-downtime-deploys.md).
                    stopTimeout = 120,
                    portMappings = new[]
                    {
                        new { containerPort = 8000, protocol = "tcp" },
                    }.Concat(
                        // ECS registers a target by container port, so each
                        // forwarded media port must be declared here too.
                        mediaUdpPorts.Select(p => new { containerPort = p, protocol = "udp" })
                    ).ToArray(),
                    environment = new[]
                    {
                        // Database
                        new { name = "DB_HOST", value = dbHost },
                        new { name = "DB_PORT", value = dbPortValue.ToString() },
                        new { name = "DB_NAME", value = config.DbName },
                        new { name = "DB_USER", value = config.DbUsername },

                        // Email
                        new { name = "AWS_SES_REGION", value = config.SesRegion },
                        new { name = "MAIL_FROM", value = config.MailFrom },
                        new { name = "MAIL_FROM_NAME", value = config.MailFromName },
                        new { name = "FEEDBACK_EMAIL", value = config.FeedbackEmail },
                        new { name = "CLIENT_NAME", value = config.ClientName },

                        // URLs
                        new { name = "FRONTEND_URL", value = config.FrontendUrl },
                        new { name = "CORS_ORIGINS", value = config.CorsOrigins },

                        // Bootstrap superuser
                        new { name = "SUPERUSER_EMAIL", value = config.SuperuserEmail },

                        // S3
                        new { name = "S3_AUDIO_BUCKET", value = bucket },
                        new { name = "S3_AUDIO_REGION", value = region },

                        // Transcription
                        new { name = "TELEPHONY_TRANSCRIPTION_PROVIDER", value = config.TranscriptionProvider },

                        // Auto-seeding: entrypoint.prod.sh reads SEED_SCENARIOS after migrations.
                        // Empty = no seeding. "all" = every scenario. "a,b,c" = filter list.
                        new { name = "SEED_SCENARIOS", value = config.SeedScenarios ?? "" },

                        // Feature flags
                        new { name = "SHOW_SIGNUP_CTA", value = config.ShowSignupCta.ToString().ToLower() },

                        // Observability
                        new { name = "SENTRY_ENVIRONMENT", value = config.Environment },
                        new { name = "SENTRY_DSN", value = config.SentryDsn ?? "" },
                        new { name = "LANGFUSE_PUBLIC_KEY", value = config.LangfusePublicKey ?? "" },
                        new { name = "LANGFUSE_HOST", value = config.LangfuseHost ?? "" },

                        // LLM base URL (if custom)
                        new { name = "LLM_BASE_URL", value = config.LlmBaseUrl ?? "" },
                        new { name = "AZURE_OPENAI_ENDPOINT", value = config.AzureOpenAiEndpoint ?? "" },
                        new { name = "AZURE_API_VERSION", value = config.AzureApiVersion },

                        // LLM model configuration
                        new { name = "LLM_MODEL_DEFAULT", value = config.LlmModelDefault ?? "" },
                        new { name = "LLM_MODEL_ACTION_CARDS", value = config.LlmModelActionCards ?? "" },
                        new { name = "LLM_MODEL_IDENTITY_VERIFICATION", value = config.LlmModelIdentityVerification ?? "" },
                        new { name = "LLM_MODEL_COACHING", value = config.LlmModelCoaching ?? "" },
                        new { name = "LLM_MODEL_SUMMARY", value = config.LlmModelSummary ?? "" },
                        new { name = "LLM_MODEL_SUMMARY_FALLBACK", value = config.LlmModelSummaryFallback ?? "" },
                        new { name = "LLM_MODEL_TAGGING", value = config.LlmModelTagging ?? "" },
                        new { name = "LLM_MODEL_OUTCOME", value = config.LlmModelOutcome ?? "" },
                        new { name = "LLM_MODEL_OUTCOME_FALLBACK", value = config.LlmModelOutcomeFallback ?? "" },
                        new { name = "LLM_MODEL_CLIENT", value = config.LlmModelClient ?? "" },
                        new { name = "LLM_MODEL_CLASSIFICATION", value = config.LlmModelClassification ?? "" },
                        new { name = "LLM_MODEL_CHAT", value = config.LlmModelChat ?? "" },
                        new { name = "LLM_MODEL_SCORECARD", value = config.LlmModelScorecard ?? "" },
                        new { name = "LLM_MODEL_NARRATIVE", value = config.LlmModelNarrative ?? "" },
                        new { name = "LLM_MODEL_SUPERVISOR", value = config.LlmModelSupervisor ?? "" },

                        // LLM provider (drives the backend's zero-config default model)
                        new { name = "LLM_PROVIDER", value = config.LlmProvider },

                        // AWS Bedrock (region for bedrock/* model prefixes; defaults to deploy region)
                        new { name = "AWS_BEDROCK_REGION", value = config.BedrockRegion },

                        // AWS service regions (default to deployment region)
                        new { name = "AWS_TRANSCRIBE_REGION", value = config.AwsRegion },
                        new { name = "AWS_CONNECT_REGION", value = config.AwsRegion },

                        // AI voice calls (LiveKit). An empty LIVEKIT_URL keeps the in-process
                        // worker dormant (run_worker short-circuits), so these are safe to emit
                        // unconditionally — the worker only registers once URL + key + secret are set.
                        new { name = "LIVEKIT_URL", value = config.LiveKitUrl ?? "" },
                        new { name = "LIVEKIT_SIP_OUTBOUND_TRUNK_ID", value = config.LiveKitSipOutboundTrunkId ?? "" },
                        // Per-environment default so a dev worker never shares a job pool with prod
                        // or a developer's laptop (jobs round-robin across a shared agent name).
                        new { name = "LIVEKIT_AI_AGENT_NAME", value = config.LiveKitAiAgentName ?? $"whispa-ai-collector-{config.Environment}" },

                        // Streaming STT endpoint. Falls back to AssemblyAI's managed cloud; set
                        // assemblyaiStreamingBaseUrl to a self-hosted endpoint for data residency.
                        // (Must be non-empty: an empty value would override the backend default.)
                        new { name = "ASSEMBLYAI_STREAMING_BASE_URL", value = config.AssemblyaiStreamingBaseUrl ?? "wss://streaming.assemblyai.com" },

                        // STT per-call keyterm biasing. On by default; AssemblyAI bills it
                        // separately, so opt out per deployment via sttDynamicKeyterms. Domain
                        // defaults add the built-in AU collections vocabulary on top of any
                        // scenario-seeded stt_keyterms.
                        new { name = "STT_DYNAMIC_KEYTERMS_ENABLED", value = config.SttDynamicKeyterms.ToString().ToLower() },
                        new { name = "STT_KEYTERM_DOMAIN_DEFAULTS", value = config.SttKeytermDomainDefaults.ToString().ToLower() },
                    }
                    // The address TCN sends RTP to. It must be the load
                    // balancer's static address, not the task's own: the task
                    // only ever sees a private interface address, and the
                    // provider sends media strictly to what we advertise.
                    .Concat(mediaUdpPorts.Length > 0 && !string.IsNullOrEmpty(mediaAdvertise)
                        ? new[]
                        {
                            new { name = "TCN_MEDIA_ADVERTISE_ADDRESS", value = mediaAdvertise },
                            new
                            {
                                name = "TCN_MEDIA_RTP_PORTS",
                                value = string.Join(",", mediaUdpPorts),
                            },
                        }
                        : [])
                    .Concat(config.ExtraEnv.Select(kv => new { name = kv.Key, value = kv.Value })).ToArray(),
                    secrets = BuildSecretsList(
                        appSecretArn,
                        apiSecretArn,
                        dbSecretArn,
                        superuserSecretArn,
                        config.HasLlmApiKey,
                        config.HasAzureOpenAiApiKey,
                        config.HasDeepgramApiKey,
                        config.HasElevenlabsApiKey,
                        config.HasAssemblyaiApiKey,
                        config.HasLiveKit,
                        config.HasLangfuseSecretKey,
                        config.EnableAwsConnect
                    ).Concat(extraSecrets.Keys.Select(k => new { name = k, valueFrom = $"{apiSecretArn}:{k}::" })).ToArray(),
                    logConfiguration = new
                    {
                        logDriver = "awslogs",
                        options = new Dictionary<string, string>
                        {
                            ["awslogs-group"] = logGroup,
                            ["awslogs-region"] = region,
                            ["awslogs-stream-prefix"] = "ecs",
                        },
                    },
                    healthCheck = new
                    {
                        command = new[] { "CMD-SHELL", "curl -f http://localhost:8000/health || exit 1" },
                        // Same pacing as the target group check: first
                        // pass ~10s after start, 90s of failures to unhealthy.
                        interval = 10,
                        timeout = 5,
                        retries = 9,
                        startPeriod = 60,
                    },
                },
            });
        })));

        var backendTaskDef = new TaskDefinition($"{name}-backend-task", new TaskDefinitionArgs
        {
            Family = config.ResourceName("backend"),
            RequiresCompatibilities = new[] { "FARGATE" },
            NetworkMode = "awsvpc",
            Cpu = config.BackendCpu.ToString(),
            Memory = config.BackendMemory.ToString(),
            ExecutionRoleArn = taskExecutionRoleArn,
            TaskRoleArn = taskRoleArn,
            ContainerDefinitions = backendContainerDef,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("backend-task"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // ===================
        // Frontend Task Definition
        // ===================

        var frontendContainerDef = frontendLogGroupName.Apply(logGroup =>
        {
            return JsonSerializer.Serialize(new[]
            {
                new
                {
                    name = "frontend",
                    image = config.FrontendImage,
                    essential = true,
                    linuxParameters = DefaultLinuxParameters(),
                    portMappings = new[]
                    {
                        new { containerPort = 3000, protocol = "tcp" },
                    },
                    environment = new[]
                    {
                        // Next.js runtime config - API calls go through ALB
                        new { name = "NEXT_PUBLIC_API_BASE_URL", value = $"https://{(string.IsNullOrWhiteSpace(config.ApiDomainName) ? config.DomainName : config.ApiDomainName)}" },
                        // Version display - extract tag from image, ignore "latest"
                        new { name = "NEXT_PUBLIC_APP_VERSION", value = GetVersionFromImage(config.FrontendImage) },
                    },
                    logConfiguration = new
                    {
                        logDriver = "awslogs",
                        options = new Dictionary<string, string>
                        {
                            ["awslogs-group"] = logGroup,
                            ["awslogs-region"] = region,
                            ["awslogs-stream-prefix"] = "ecs",
                        },
                    },
                },
            });
        });

        var frontendTaskDef = new TaskDefinition($"{name}-frontend-task", new TaskDefinitionArgs
        {
            Family = config.ResourceName("frontend"),
            RequiresCompatibilities = new[] { "FARGATE" },
            NetworkMode = "awsvpc",
            Cpu = config.FrontendCpu.ToString(),
            Memory = config.FrontendMemory.ToString(),
            ExecutionRoleArn = frontendTaskExecutionRoleArn,
            TaskRoleArn = frontendTaskRoleArn,
            ContainerDefinitions = frontendContainerDef,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("frontend-task"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // ===================
        // ECS Services
        // ===================

        var backendService = new Service($"{name}-backend-service", new ServiceArgs
        {
            Name = config.ResourceName("backend"),
            Cluster = cluster.Arn,
            TaskDefinition = backendTaskDef.Arn,
            DesiredCount = config.DesiredCount,
            // Observed time-to-healthy is ~95s (migrations + seeds + warmups)
            // against a 60s container-health startPeriod; without this grace a
            // slow boot (long migration) has the circuit breaker kill a good deploy.
            HealthCheckGracePeriodSeconds = 180,
            LaunchType = "FARGATE",
            NetworkConfiguration = new ServiceNetworkConfigurationArgs
            {
                Subnets = privateSubnetIds,
                SecurityGroups = new[] { ecsSecurityGroupId },
                AssignPublicIp = false,
            },
            // One entry per target group: the ALB's HTTP group plus, when
            // media ingress is on, the UDP group behind each forwarded port.
            LoadBalancers = mediaTargetGroupArns is null
                ? new InputList<ServiceLoadBalancerArgs>
                {
                    new ServiceLoadBalancerArgs
                    {
                        TargetGroupArn = backendTg.Arn,
                        ContainerName = "backend",
                        ContainerPort = 8000,
                    },
                }
                : mediaTargetGroupArns.Apply(arns =>
                {
                    var balancers = new List<ServiceLoadBalancerArgs>
                    {
                        new()
                        {
                            TargetGroupArn = backendTg.Arn,
                            ContainerName = "backend",
                            ContainerPort = 8000,
                        },
                    };
                    for (var i = 0; i < arns.Length && i < mediaUdpPorts.Length; i++)
                    {
                        balancers.Add(new ServiceLoadBalancerArgs
                        {
                            TargetGroupArn = arns[i],
                            ContainerName = "backend",
                            ContainerPort = mediaUdpPorts[i],
                        });
                    }
                    return balancers;
                }),
            DeploymentCircuitBreaker = new ServiceDeploymentCircuitBreakerArgs
            {
                Enable = true,
                Rollback = true,
            },
            EnableExecuteCommand = config.EnableEcsExec,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("backend-service"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions
        {
            Parent = this,
            // Registering a target group whose load balancer has no listener yet
            // is rejected with "target group does not have an associated load
            // balancer", so the media listeners are dependencies too.
            DependsOn = mediaListeners is null
                ? new InputList<Resource> { httpsListener }
                : new InputList<Resource> { httpsListener }.Concat(
                    mediaListeners.ToArray()),
        });

        var backendRollout = WaitForRollout($"{name}-backend-rollout", config, cluster, backendService, backendTaskDef);

        var frontendService = new Service($"{name}-frontend-service", new ServiceArgs
        {
            Name = config.ResourceName("frontend"),
            Cluster = cluster.Arn,
            TaskDefinition = frontendTaskDef.Arn,
            DesiredCount = config.DesiredCount,
            LaunchType = "FARGATE",
            NetworkConfiguration = new ServiceNetworkConfigurationArgs
            {
                Subnets = privateSubnetIds,
                SecurityGroups = new[] { frontendEcsSecurityGroupId },
                AssignPublicIp = false,
            },
            LoadBalancers = new[]
            {
                new ServiceLoadBalancerArgs
                {
                    TargetGroupArn = frontendTg.Arn,
                    ContainerName = "frontend",
                    ContainerPort = 3000,
                },
            },
            DeploymentCircuitBreaker = new ServiceDeploymentCircuitBreakerArgs
            {
                Enable = true,
                Rollback = true,
            },
            EnableExecuteCommand = false,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("frontend-service"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions
        {
            Parent = this,
            // Frontend never goes live ahead of a backend that failed to roll
            // out: a new frontend against the rolled-back backend calls APIs
            // the old backend rejects. whispa:parallelRollouts trades that
            // guarantee for a deploy that takes one rollout instead of two.
            DependsOn = config.ParallelRollouts
                ? new InputList<Resource> { httpsListener }
                : new InputList<Resource> { httpsListener, backendRollout },
        });

        WaitForRollout($"{name}-frontend-rollout", config, cluster, frontendService, frontendTaskDef);

        // Backend is accessed via ALB path-based routing, not directly on port 8000
        var apiDomain = string.IsNullOrWhiteSpace(config.ApiDomainName) ? config.DomainName : config.ApiDomainName;
        BackendUrl = Output.Format($"https://{apiDomain}");
        FrontendUrl = Output.Format($"https://{config.DomainName}");
        BackendServiceArn = backendService.Id;
        FrontendServiceArn = frontendService.Id;

        RegisterOutputs();
    }

    /// <summary>
    /// Fails `pulumi up` unless the service's new task definition finishes rolling
    /// out. The circuit breaker rolls a failed deployment back after the service
    /// update has already succeeded, so without this a failed release reports
    /// success (see infra/rollout-gate). Re-runs whenever the task definition
    /// changes. A .NET tool, so it runs wherever this program does (including
    /// Windows CI) with no shell or AWS CLI; it uses the same AWS credentials.
    /// Built with this program (see Whispa.Aws.Pulumi.csproj), so the command
    /// only runs it: parallel rollouts would otherwise build it twice at once.
    /// </summary>
    private Command WaitForRollout(
        string name, WhispaConfig config, Cluster cluster, Service service, TaskDefinition taskDefinition)
    {
        var environment = new InputMap<string> { ["AWS_REGION"] = config.AwsRegion };
        if (!string.IsNullOrWhiteSpace(config.AwsProfile))
            environment.Add("AWS_PROFILE", config.AwsProfile);

        return new Command(name, new CommandArgs
        {
            // Arguments rather than environment references: the command runs
            // under sh or cmd.exe depending on the OS, and ARNs and names have
            // no spaces to quote.
            Create = Output.Format(
                $"dotnet run --project ../rollout-gate -c Release --no-build -v q -- {cluster.Name} {service.Name} {taskDefinition.Arn}"),
            Environment = environment,
        }, new CustomResourceOptions { Parent = this, DependsOn = { service } });
    }

    /// <summary>
    /// Creates a deterministic target group name that fits within AWS's 32-char limit.
    /// Uses a hash suffix if the full name would be too long.
    /// </summary>
    private static string TruncateTargetGroupName(string project, string environment, string suffix)
    {
        var fullName = $"{project}-{environment}-{suffix}";
        if (fullName.Length <= 32)
            return fullName;

        // If too long, truncate and add a short hash for uniqueness
        var hash = Math.Abs($"{project}{environment}".GetHashCode()).ToString("x8").Substring(0, 6);
        var maxPrefixLen = 32 - suffix.Length - hash.Length - 2; // 2 for the dashes
        var prefix = $"{project}-{environment}".Substring(0, Math.Min(maxPrefixLen, $"{project}-{environment}".Length));
        return $"{prefix}-{hash}-{suffix}";
    }

    /// <summary>
    /// Builds the list of secrets to inject into the backend container.
    /// Only includes optional API keys (Deepgram, ElevenLabs, AssemblyAI) if they are configured.
    /// </summary>
    private static object[] BuildSecretsList(
        string appSecretArn,
        string apiSecretArn,
        string dbSecretArn,
        string superuserPasswordSecretArn,
        bool hasLlmApiKey,
        bool hasAzureOpenAiApiKey,
        bool hasDeepgram,
        bool hasElevenlabs,
        bool hasAssemblyai,
        bool hasLiveKit,
        bool hasLangfuseSecretKey,
        bool enableAwsConnect
    )
    {
        var secrets = new List<object>
        {
            // JWT keys from app secrets (always required)
            new { name = "ACCESS_SECRET_KEY", valueFrom = $"{appSecretArn}:ACCESS_SECRET_KEY::" },
            new { name = "RESET_PASSWORD_SECRET_KEY", valueFrom = $"{appSecretArn}:RESET_PASSWORD_SECRET_KEY::" },
            new { name = "VERIFICATION_SECRET_KEY", valueFrom = $"{appSecretArn}:VERIFICATION_SECRET_KEY::" },
            new { name = "REFRESH_SECRET_KEY", valueFrom = $"{appSecretArn}:REFRESH_SECRET_KEY::" },

            // Database password (stored as plain secret string)
            new { name = "DB_PASSWORD", valueFrom = dbSecretArn },

            // Bootstrap superuser password
            new { name = "SUPERUSER_PASSWORD", valueFrom = superuserPasswordSecretArn },
        };

        // LLM API key (optional when using Bedrock)
        if (hasLlmApiKey)
        {
            secrets.Add(new { name = "LLM_API_KEY", valueFrom = $"{apiSecretArn}:LLM_API_KEY::" });
        }

        if (hasAzureOpenAiApiKey)
        {
            secrets.Add(new { name = "AZURE_OPENAI_API_KEY", valueFrom = $"{apiSecretArn}:AZURE_OPENAI_API_KEY::" });
        }

        // Only include optional transcription provider keys if configured
        if (hasDeepgram)
        {
            secrets.Add(new { name = "DEEPGRAM_API_KEY", valueFrom = $"{apiSecretArn}:DEEPGRAM_API_KEY::" });
        }

        if (hasElevenlabs)
        {
            secrets.Add(new { name = "ELEVENLABS_API_KEY", valueFrom = $"{apiSecretArn}:ELEVENLABS_API_KEY::" });
        }

        if (hasAssemblyai)
        {
            secrets.Add(new { name = "ASSEMBLYAI_API_KEY", valueFrom = $"{apiSecretArn}:ASSEMBLYAI_API_KEY::" });
        }

        // LiveKit credentials for AI voice calls (both required for the worker to register)
        if (hasLiveKit)
        {
            secrets.Add(new { name = "LIVEKIT_API_KEY", valueFrom = $"{apiSecretArn}:LIVEKIT_API_KEY::" });
            secrets.Add(new { name = "LIVEKIT_API_SECRET", valueFrom = $"{apiSecretArn}:LIVEKIT_API_SECRET::" });
        }

        if (hasLangfuseSecretKey)
        {
            secrets.Add(new { name = "LANGFUSE_SECRET_KEY", valueFrom = $"{apiSecretArn}:LANGFUSE_SECRET_KEY::" });
        }

        // Connect API key for Lambda-to-backend authentication
        if (enableAwsConnect)
        {
            secrets.Add(new { name = "CONNECT_API_KEY", valueFrom = $"{appSecretArn}:CONNECT_API_KEY::" });
        }

        return secrets.ToArray();
    }

    /// <summary>
    /// Extracts a meaningful version from a container image tag.
    /// Returns empty string for "latest" or untagged images.
    /// </summary>
    private static string GetVersionFromImage(string image)
    {
        if (!image.Contains(':'))
            return "";
        var tag = image.Split(':').Last();
        return string.Equals(tag, "latest", StringComparison.OrdinalIgnoreCase) ? "" : tag;
    }
}
