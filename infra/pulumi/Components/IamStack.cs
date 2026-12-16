using System;
using System.Linq;
using Pulumi;
using Pulumi.Aws;
using Pulumi.Aws.Iam;
using System.Text.Json;
using Whispa.Aws.Pulumi.Configuration;

namespace Whispa.Aws.Pulumi.Components;

/// <summary>
/// Creates least-privilege IAM roles and policies for ECS tasks:
/// - Backend Task Execution Role (ECR pulls, CloudWatch logs, Secrets Manager)
/// - Backend Task Role (S3 audio bucket, SES, optional Bedrock/Connect/KVS/Transcribe)
/// - Frontend Task Execution Role (ECR pulls, CloudWatch logs — NO Secrets Manager)
/// - Frontend Task Role (zero application AWS permissions)
/// </summary>
public class IamStack : ComponentResource
{
    /// <summary>Backend ECS Task Execution Role ARN</summary>
    public Output<string> TaskExecutionRoleArn { get; }

    /// <summary>Backend ECS Task Role ARN</summary>
    public Output<string> TaskRoleArn { get; }

    /// <summary>Frontend ECS Task Execution Role ARN (no Secrets Manager access)</summary>
    public Output<string> FrontendTaskExecutionRoleArn { get; }

    /// <summary>Frontend ECS Task Role ARN (no application AWS permissions)</summary>
    public Output<string> FrontendTaskRoleArn { get; }

    /// <summary>
    /// ECS tasks trust policy with confused-deputy protection scoped to this AWS account.
    /// </summary>
    public static string EcsTasksAssumeRolePolicy(string accountId) =>
        JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new[]
            {
                new
                {
                    Effect = "Allow",
                    Principal = new { Service = "ecs-tasks.amazonaws.com" },
                    Action = "sts:AssumeRole",
                    Condition = new
                    {
                        StringEquals = new Dictionary<string, string>
                        {
                            ["aws:SourceAccount"] = accountId,
                        },
                        ArnLike = new Dictionary<string, string>
                        {
                            ["aws:SourceArn"] = $"arn:aws:ecs:*:{accountId}:*",
                        },
                    },
                },
            },
        });

    /// <summary>
    /// Scoped ECS task scale-in protection policy pinned to this account, region, and cluster.
    /// </summary>
    public static string BuildTaskProtectionPolicy(string region, string accountId, string clusterName) =>
        JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new[]
            {
                new
                {
                    Sid = "TaskScaleInProtection",
                    Effect = "Allow",
                    Action = new[] { "ecs:UpdateTaskProtection" },
                    Resource = $"arn:aws:ecs:{region}:{accountId}:task/{clusterName}/*",
                },
            },
        });

    /// <summary>
    /// Scoped Kinesis Video Streams policy pinned to this account, region, and stream prefix.
    /// </summary>
    public static string BuildKvsPolicy(string region, string accountId, string kvsStreamPrefix) =>
        JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new object[]
            {
                new
                {
                    Sid = "KinesisVideoListStreams",
                    Effect = "Allow",
                    Action = new[] { "kinesisvideo:ListStreams" },
                    Resource = "*",
                },
                new
                {
                    Sid = "KinesisVideoAccess",
                    Effect = "Allow",
                    Action = new[]
                    {
                        "kinesisvideo:GetDataEndpoint",
                        "kinesisvideo:GetMedia",
                        "kinesisvideo:DescribeStream",
                    },
                    Resource = $"arn:aws:kinesisvideo:{region}:{accountId}:stream/{kvsStreamPrefix}-*",
                },
            },
        });

    public IamStack(
        string name,
        WhispaConfig config,
        Output<string> audioBucketArn,
        Output<string> dbPasswordSecretArn,
        Output<string> appSecretsArn,
        Output<string> apiKeysSecretArn,
        Output<string> backendLogGroupArn,
        Output<string> frontendLogGroupArn,
        Output<string> superuserPasswordSecretArn,
        ComponentResourceOptions? options = null)
        : base("whispa:iam:IamStack", name, options)
    {
        var accountId = Output.Create(GetCallerIdentity.InvokeAsync()).Apply(id => id.AccountId);
        var ecsTasksAssumeRolePolicy = accountId.Apply(EcsTasksAssumeRolePolicy);

        // ===================
        // Task Execution Role
        // ===================
        // Used by ECS agent to:
        // - Pull container images
        // - Write logs to CloudWatch
        // - Read secrets from Secrets Manager

        var taskExecutionRole = new Role($"{name}-task-execution-role", new RoleArgs
        {
            Name = config.ResourceName("ecs-task-execution"),
            AssumeRolePolicy = ecsTasksAssumeRolePolicy,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("ecs-task-execution"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // Attach AWS managed policy for basic ECS task execution
        new RolePolicyAttachment($"{name}-task-execution-managed", new RolePolicyAttachmentArgs
        {
            Role = taskExecutionRole.Name,
            PolicyArn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy",
        }, new CustomResourceOptions { Parent = this });

        // Custom policy for reading secrets
        var secretsReadPolicy = Output.All(dbPasswordSecretArn, appSecretsArn, apiKeysSecretArn, superuserPasswordSecretArn)
            .Apply(arns =>
            {
                // Filter out empty ARNs (superuser secret is optional)
                var resources = arns.Where(arn => !string.IsNullOrEmpty(arn)).ToArray();
                return JsonSerializer.Serialize(new
                {
                    Version = "2012-10-17",
                    Statement = new[]
                    {
                        new
                        {
                            Sid = "ReadSecrets",
                            Effect = "Allow",
                            Action = new[] { "secretsmanager:GetSecretValue" },
                            Resource = resources,
                        },
                    },
                });
            });

        new RolePolicy($"{name}-task-execution-secrets", new RolePolicyArgs
        {
            Role = taskExecutionRole.Name,
            Policy = secretsReadPolicy,
        }, new CustomResourceOptions { Parent = this });

        TaskExecutionRoleArn = taskExecutionRole.Arn;

        // ===================
        // Task Role
        // ===================
        // Used by the application to:
        // - Send emails via SES
        // - Read/write to S3 audio bucket
        // - (Optional) Access Kinesis Video Streams for AWS Connect

        var taskRole = new Role($"{name}-task-role", new RoleArgs
        {
            Name = config.ResourceName("ecs-task"),
            AssumeRolePolicy = ecsTasksAssumeRolePolicy,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("ecs-task"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // SES email sending policy
        var sesPolicy = JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new[]
            {
                new
                {
                    Sid = "SendEmail",
                    Effect = "Allow",
                    Action = new[] { "ses:SendEmail", "ses:SendRawEmail" },
                    Resource = "*",
                    Condition = new
                    {
                        StringEquals = new Dictionary<string, string>
                        {
                            ["ses:FromAddress"] = config.MailFrom,
                        },
                    },
                },
            },
        });

        new RolePolicy($"{name}-task-ses", new RolePolicyArgs
        {
            Role = taskRole.Name,
            Policy = sesPolicy,
        }, new CustomResourceOptions { Parent = this });

        // S3 audio bucket policy
        var s3Policy = audioBucketArn.Apply(bucketArn => JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new[]
            {
                new
                {
                    Sid = "AudioBucketAccess",
                    Effect = "Allow",
                    Action = new[]
                    {
                        "s3:GetObject",
                        "s3:PutObject",
                        "s3:DeleteObject",
                        "s3:ListBucket",
                    },
                    Resource = new[]
                    {
                        bucketArn,
                        $"{bucketArn}/*",
                    },
                },
            },
        }));

        new RolePolicy($"{name}-task-s3", new RolePolicyArgs
        {
            Role = taskRole.Name,
            Policy = s3Policy,
        }, new CustomResourceOptions { Parent = this });

        // CloudWatch logs policy (scoped to backend log group only)
        var logsPolicy = backendLogGroupArn.Apply(arn => JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new[]
            {
                new
                {
                    Sid = "WriteLogs",
                    Effect = "Allow",
                    Action = new[]
                    {
                        "logs:CreateLogStream",
                        "logs:PutLogEvents",
                    },
                    Resource = new[] { $"{arn}:*" },
                },
            },
        }));

        new RolePolicy($"{name}-task-logs", new RolePolicyArgs
        {
            Role = taskRole.Name,
            Policy = logsPolicy,
        }, new CustomResourceOptions { Parent = this });

        // ECS Exec policy (SSM messages + CloudWatch audit log delivery) — only
        // attached when ECS Exec is enabled on the backend service.
        if (config.EnableEcsExec)
        {
            var execAuditLogGroupArn = accountId.Apply(id =>
                $"arn:aws:logs:{config.AwsRegion}:{id}:log-group:/ecs/{config.ResourceName("exec-audit")}");

            var ecsExecPolicy = execAuditLogGroupArn.Apply(auditArn => JsonSerializer.Serialize(new
            {
                Version = "2012-10-17",
                Statement = new object[]
                {
                    new
                    {
                        Sid = "EcsExec",
                        Effect = "Allow",
                        Action = new[]
                        {
                            "ssmmessages:CreateControlChannel",
                            "ssmmessages:CreateDataChannel",
                            "ssmmessages:OpenControlChannel",
                            "ssmmessages:OpenDataChannel",
                            "ssm:UpdateInstanceInformation",
                        },
                        Resource = "*",
                    },
                    new
                    {
                        Sid = "EcsExecAuditLogGroups",
                        Effect = "Allow",
                        Action = new[] { "logs:DescribeLogGroups" },
                        Resource = "*",
                    },
                    new
                    {
                        Sid = "EcsExecAuditLogs",
                        Effect = "Allow",
                        Action = new[]
                        {
                            "logs:CreateLogStream",
                            "logs:DescribeLogStreams",
                            "logs:PutLogEvents",
                        },
                        Resource = new[] { auditArn, $"{auditArn}:*" },
                    },
                },
            }));

            new RolePolicy($"{name}-task-exec", new RolePolicyArgs
            {
                Role = taskRole.Name,
                Policy = ecsExecPolicy,
            }, new CustomResourceOptions { Parent = this });
        }

        // Task scale-in protection: the backend marks itself protected while it
        // holds live voice calls, so a rolling deploy waits for the drain to
        // finish instead of cutting calls off (whispa docs/zero-downtime-deploys.md).
        // The task-local agent endpoint acts as the task itself; this grant is the
        // only prerequisite. Scoped to this stack's region, account, and cluster.
        var taskProtectionPolicy = accountId.Apply(id =>
            BuildTaskProtectionPolicy(config.AwsRegion, id, config.ResourceName("cluster")));

        new RolePolicy($"{name}-task-protection", new RolePolicyArgs
        {
            Role = taskRole.Name,
            Policy = taskProtectionPolicy,
        }, new CustomResourceOptions { Parent = this });

        // AWS Bedrock policy (for bedrock/* LLM models and cross-region inference profiles).
        // Gated on the provider, not on bedrockRegion (which now always has a value):
        // the default provider is Bedrock, so a zero-config deployment gets these grants.
        if (config.UseBedrock)
        {
            var bedrockPolicy = accountId
                .Apply(id => JsonSerializer.Serialize(new
                {
                    Version = "2012-10-17",
                    Statement = new[]
                    {
                        new
                        {
                            Sid = "BedrockInvokeModel",
                            Effect = "Allow",
                            Action = new[]
                            {
                                "bedrock:InvokeModel",
                                "bedrock:InvokeModelWithResponseStream",
                            },
                            Resource = new[]
                            {
                                $"arn:aws:bedrock:*::foundation-model/*",
                                $"arn:aws:bedrock:*:{id}:inference-profile/*",
                            },
                        },
                    },
                }));

            new RolePolicy($"{name}-task-bedrock", new RolePolicyArgs
            {
                Role = taskRole.Name,
                Policy = bedrockPolicy,
            }, new CustomResourceOptions { Parent = this });
        }

        var provider = (config.TranscriptionProvider ?? string.Empty).Trim().ToLowerInvariant();
        var needsTranscribe = provider is "amazon" or "aws" or "transcribe" or "amazon-transcribe";

        if (config.EnableAwsConnect)
        {
            if (string.IsNullOrWhiteSpace(config.ConnectInstanceId))
            {
                throw new InvalidOperationException(
                    "enableAwsConnect is true but connectInstanceId is not set.");
            }

            var kvsPolicy = accountId.Apply(id =>
                BuildKvsPolicy(config.AwsRegion, id, config.KvsStreamPrefix));

            new RolePolicy($"{name}-task-kvs", new RolePolicyArgs
            {
                Role = taskRole.Name,
                Policy = kvsPolicy,
            }, new CustomResourceOptions { Parent = this });

            var connectPolicy = accountId
                .Apply(id => JsonSerializer.Serialize(new
                {
                    Version = "2012-10-17",
                    Statement = new[]
                    {
                        new
                        {
                            Sid = "AWSConnectAccess",
                            Effect = "Allow",
                            Action = new[]
                            {
                                "connect:ListInstances",
                                "connect:DescribeInstance",
                                "connect:ListUsers",
                                "connect:DescribeUser",
                                "connect:GetContactAttributes",
                                "connect:StartContactStreaming",
                                "connect:StopContactStreaming",
                            },
                            Resource = new[]
                            {
                                $"arn:aws:connect:{config.AwsRegion}:{id}:instance/{config.ConnectInstanceId}",
                                $"arn:aws:connect:{config.AwsRegion}:{id}:instance/{config.ConnectInstanceId}/*",
                            },
                        },
                    },
                }));

            new RolePolicy($"{name}-task-connect", new RolePolicyArgs
            {
                Role = taskRole.Name,
                Policy = connectPolicy,
            }, new CustomResourceOptions { Parent = this });
        }

        if (needsTranscribe || config.EnableAwsConnect)
        {
            var transcribePolicy = JsonSerializer.Serialize(new
            {
                Version = "2012-10-17",
                Statement = new[]
                {
                    new
                    {
                        Sid = "TranscribeAccess",
                        Effect = "Allow",
                        Action = new[]
                        {
                            "transcribe:StartStreamTranscription",
                            "transcribe:StartStreamTranscriptionWebSocket",
                        },
                        Resource = "*",
                    },
                },
            });

            new RolePolicy($"{name}-task-transcribe", new RolePolicyArgs
            {
                Role = taskRole.Name,
                Policy = transcribePolicy,
            }, new CustomResourceOptions { Parent = this });
        }

        TaskRoleArn = taskRole.Arn;

        // ===================
        // Frontend IAM Roles (Isolated / Least Privilege)
        // ===================
        // The internet-facing Next.js frontend only needs image pulls and
        // CloudWatch Logs from its execution role, and zero application AWS
        // permissions from its task role. Keeping these separate prevents a
        // frontend compromise from reading Secrets Manager, S3, SES, Bedrock,
        // or Connect.

        var frontendTaskExecutionRole = new Role($"{name}-frontend-execution-role", new RoleArgs
        {
            Name = config.ResourceName("ecs-frontend-execution"),
            AssumeRolePolicy = ecsTasksAssumeRolePolicy,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("ecs-frontend-execution"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        new RolePolicyAttachment($"{name}-frontend-execution-managed", new RolePolicyAttachmentArgs
        {
            Role = frontendTaskExecutionRole.Name,
            PolicyArn = "arn:aws:iam::aws:policy/service-role/AmazonECSTaskExecutionRolePolicy",
        }, new CustomResourceOptions { Parent = this });

        FrontendTaskExecutionRoleArn = frontendTaskExecutionRole.Arn;

        var frontendTaskRole = new Role($"{name}-frontend-task-role", new RoleArgs
        {
            Name = config.ResourceName("ecs-frontend-task"),
            AssumeRolePolicy = ecsTasksAssumeRolePolicy,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("ecs-frontend-task"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // Explicitly scope frontend log stream writes to the frontend log group only.
        var frontendLogsPolicy = frontendLogGroupArn.Apply(arn => JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new[]
            {
                new
                {
                    Sid = "WriteFrontendLogs",
                    Effect = "Allow",
                    Action = new[]
                    {
                        "logs:CreateLogStream",
                        "logs:PutLogEvents",
                    },
                    Resource = new[] { $"{arn}:*" },
                },
            },
        }));

        new RolePolicy($"{name}-frontend-task-logs", new RolePolicyArgs
        {
            Role = frontendTaskRole.Name,
            Policy = frontendLogsPolicy,
        }, new CustomResourceOptions { Parent = this });

        FrontendTaskRoleArn = frontendTaskRole.Arn;

        RegisterOutputs();
    }
}
