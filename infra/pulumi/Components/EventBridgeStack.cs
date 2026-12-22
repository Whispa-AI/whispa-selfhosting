using System.Collections.Generic;
using System.Text.Json;
using Pulumi;
using Pulumi.Aws;
using Pulumi.Aws.CloudWatch;
using Pulumi.Aws.CloudWatch.Inputs;
using Pulumi.Aws.Iam;
using Pulumi.Aws.Lambda;
using Pulumi.Aws.Lambda.Inputs;
using Whispa.Aws.Pulumi.Configuration;

namespace Whispa.Aws.Pulumi.Components;

/// <summary>
/// Creates the EventBridge consumer Lambda and rule for forwarding
/// Amazon Connect contact events (agent connect/disconnect, transfers)
/// to the Whispa backend.
/// </summary>
public class EventBridgeStack : ComponentResource
{
    /// <summary>EventBridge consumer Lambda ARN</summary>
    public Output<string> FunctionArn { get; }

    /// <summary>EventBridge consumer Lambda name</summary>
    public Output<string> FunctionName { get; }

    /// <summary>EventBridge rule name</summary>
    public Output<string> RuleName { get; }

    /// <summary>Managed CloudWatch log group name</summary>
    public Output<string> LogGroupName { get; }

    /// <summary>
    /// Builds an in-memory Pulumi AssetArchive for the EventBridge consumer Lambda
    /// (avoids predictable temp files in /tmp).
    /// </summary>
    public static AssetArchive CreateCodeArchive() =>
        new(new Dictionary<string, AssetOrArchive>
        {
            ["index.mjs"] = new StringAsset(GetLambdaCode()),
        });

    public EventBridgeStack(
        string name,
        WhispaConfig config,
        Output<string> backendUrl,
        Output<string> connectApiKeySecretArn,
        ComponentResourceOptions? options = null)
        : base("whispa:eventbridge:EventBridgeStack", name, options)
    {
        var functionName = config.ResourceName("eventbridge-consumer");
        var accountId = Output.Create(GetCallerIdentity.InvokeAsync()).Apply(id => id.AccountId);

        // =====================
        // Managed CloudWatch Log Group
        // =====================

        // Dedicated non-default path (outside /aws/lambda/{functionName}) avoids
        // ResourceAlreadyExistsException when upgrading existing deployments
        // whose default log group was already auto-created by AWS Lambda.
        var logGroup = new LogGroup($"{name}-log-group", new LogGroupArgs
        {
            Name = LambdaStack.ManagedLogGroupName(config.ProjectName, config.Environment, "eventbridge-consumer"),
            RetentionInDays = config.LogRetentionDays,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("eventbridge-consumer-logs"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // =====================
        // IAM Role for Lambda
        // =====================

        var lambdaRole = new Role($"{name}-role", new RoleArgs
        {
            Name = config.ResourceName("eventbridge-consumer-role"),
            AssumeRolePolicy = accountId.Apply(LambdaStack.LambdaAssumeRolePolicy),
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("eventbridge-consumer-role"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        new RolePolicyAttachment($"{name}-basic-execution", new RolePolicyAttachmentArgs
        {
            Role = lambdaRole.Name,
            PolicyArn = "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole",
        }, new CustomResourceOptions { Parent = this });

        new RolePolicy($"{name}-secret-read", new RolePolicyArgs
        {
            Role = lambdaRole.Name,
            Policy = connectApiKeySecretArn.Apply(secretArn => JsonSerializer.Serialize(new
            {
                Version = "2012-10-17",
                Statement = new[]
                {
                    new
                    {
                        Sid = "ReadConnectApiKey",
                        Effect = "Allow",
                        Action = new[] { "secretsmanager:GetSecretValue" },
                        Resource = secretArn,
                    },
                },
            })),
        }, new CustomResourceOptions { Parent = this });

        // =====================
        // Lambda Function
        // =====================

        // Webhook URL: backend /awsconnect/eventbridge endpoint
        var webhookUrl = backendUrl.Apply(url => $"{url.TrimEnd('/')}/awsconnect/eventbridge");

        var lambda = new Function($"{name}-function", new FunctionArgs
        {
            Name = functionName,
            Runtime = Runtime.NodeJS22dX,
            Handler = "index.handler",
            Role = lambdaRole.Arn,
            Code = CreateCodeArchive(),
            Timeout = 30,
            MemorySize = 128,
            LoggingConfig = LambdaStack.CreateLoggingConfig(logGroup.Name),
            Environment = new FunctionEnvironmentArgs
            {
                Variables = new InputMap<string>
                {
                    ["WEBHOOK_URL"] = webhookUrl,
                    ["CONNECT_API_KEY_SECRET_ARN"] = connectApiKeySecretArn,
                },
            },
            Tags = new InputMap<string>
            {
                ["Name"] = functionName,
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this, DependsOn = { logGroup } });

        // =====================
        // EventBridge Rule
        // =====================

        var instanceArn = Output.Format(
            $"arn:aws:connect:{config.AwsRegion}:{accountId}:instance/{config.ConnectInstanceId}");

        var eventPattern = instanceArn.Apply(arn => JsonSerializer.Serialize(new
        {
            source = new[] { "aws.connect" },
            detail_type = new[] { "Amazon Connect Contact Event" },
            detail = new
            {
                instanceArn = new[] { arn },
            },
        }));

        // EventBridge uses "detail-type" with a hyphen in the JSON pattern,
        // but System.Text.Json serializes "detail_type" with an underscore.
        // Fix by replacing the key after serialization.
        eventPattern = eventPattern.Apply(p => p.Replace("detail_type", "detail-type"));

        var ruleName = config.ResourceName("connect-events");

        var rule = new EventRule($"{name}-rule", new EventRuleArgs
        {
            Name = ruleName,
            Description = "Routes Amazon Connect contact events to Whispa EventBridge consumer Lambda",
            EventPattern = eventPattern,
            Tags = new InputMap<string>
            {
                ["Name"] = ruleName,
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // =====================
        // EventBridge Target
        // =====================

        new EventTarget($"{name}-target", new EventTargetArgs
        {
            Rule = rule.Name,
            Arn = lambda.Arn,
            RetryPolicy = new EventTargetRetryPolicyArgs
            {
                MaximumRetryAttempts = 2,
                MaximumEventAgeInSeconds = 300,
            },
        }, new CustomResourceOptions { Parent = this });

        // =====================
        // Lambda Permission
        // =====================

        new Permission($"{name}-eventbridge-permission", new PermissionArgs
        {
            Function = lambda.Name,
            Action = "lambda:InvokeFunction",
            Principal = "events.amazonaws.com",
            SourceArn = rule.Arn,
            StatementId = "AllowEventBridgeInvoke",
        }, new CustomResourceOptions { Parent = this });

        FunctionArn = lambda.Arn;
        FunctionName = lambda.Name;
        RuleName = rule.Name;
        LogGroupName = logGroup.Name;

        RegisterOutputs();
    }

    /// <summary>
    /// Returns the EventBridge consumer Lambda code (Node.js/ESM).
    /// Fetches the Connect API key from Secrets Manager at cold start and logs
    /// only non-PII delivery metadata.
    /// </summary>
    public static string GetLambdaCode() => """
import {
  GetSecretValueCommand,
  SecretsManagerClient,
} from "@aws-sdk/client-secrets-manager";

const WEBHOOK_URL = process.env.WEBHOOK_URL;
const CONNECT_API_KEY_SECRET_ARN = process.env.CONNECT_API_KEY_SECRET_ARN || "";
const secretsClient = CONNECT_API_KEY_SECRET_ARN
  ? new SecretsManagerClient({})
  : null;
let cachedApiKey = null;

async function getApiKey() {
  if (cachedApiKey !== null) {
    return cachedApiKey;
  }
  if (secretsClient && CONNECT_API_KEY_SECRET_ARN) {
    const resp = await secretsClient.send(
      new GetSecretValueCommand({ SecretId: CONNECT_API_KEY_SECRET_ARN }),
    );
    const raw = (resp.SecretString || "").trim();
    if (raw.startsWith("{")) {
      const parsed = JSON.parse(raw);
      cachedApiKey = String(parsed.CONNECT_API_KEY || "").trim();
    } else {
      cachedApiKey = raw;
    }
    return cachedApiKey;
  }
  cachedApiKey = (process.env.CONNECT_API_KEY || "").trim();
  return cachedApiKey;
}

export const handler = async (event) => {
  const contactId = event?.detail?.contactId || "unknown";
  try {
    const apiKey = await getApiKey();
    const res = await fetch(WEBHOOK_URL, {
      method: "POST",
      headers: {
        "content-type": "application/json",
        ...(apiKey ? { "x-api-key": apiKey } : {}),
      },
      body: JSON.stringify(event),
    });

    console.log("Forwarded Connect event", {
      contactId,
      status: res.status,
      ok: res.ok,
    });

    return {
      statusCode: res.ok ? 200 : 502,
      body: JSON.stringify({ ok: res.ok, status: res.status }),
    };
  } catch (err) {
    console.error("Failed to forward Connect event", {
      contactId,
      error: err instanceof Error ? err.name : "Error",
    });
    return {
      statusCode: 500,
      body: JSON.stringify({ ok: false }),
    };
  }
};
""";
}
