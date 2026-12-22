using System.Collections.Generic;
using System.Text.Json;
using Pulumi;
using Pulumi.Aws;
using Pulumi.Aws.CloudWatch;
using Pulumi.Aws.Iam;
using Pulumi.Aws.Lambda;
using Pulumi.Aws.Lambda.Inputs;
using Whispa.Aws.Pulumi.Configuration;

namespace Whispa.Aws.Pulumi.Components;

/// <summary>
/// Creates the AWS Connect integration Lambda function.
/// This Lambda is invoked by AWS Connect Contact Flows to notify Whispa
/// when calls start, enabling real-time transcription via KVS.
/// </summary>
public class LambdaStack : ComponentResource
{
    /// <summary>Lambda function ARN</summary>
    public Output<string> FunctionArn { get; }

    /// <summary>Lambda function name</summary>
    public Output<string> FunctionName { get; }

    /// <summary>Managed CloudWatch log group name</summary>
    public Output<string> LogGroupName { get; }

    /// <summary>
    /// Builds a Pulumi-managed CloudWatch log group name for a Lambda function
    /// outside AWS Lambda's default <c>/aws/lambda/{functionName}</c> namespace.
    /// Avoiding the default prefix prevents <c>ResourceAlreadyExistsException</c>
    /// when upgrading deployments where AWS Lambda already auto-created the
    /// default log group on first invocation.
    /// </summary>
    public static string ManagedLogGroupName(string projectName, string environment, string suffix) =>
        $"/{projectName}/{environment}/lambda/{suffix}";

    /// <summary>
    /// Builds a Lambda <see cref="FunctionLoggingConfigArgs"/> routing logs to
    /// a Pulumi-managed CloudWatch log group in plain-text format.
    /// </summary>
    public static FunctionLoggingConfigArgs CreateLoggingConfig(Input<string> logGroupName) =>
        new()
        {
            LogFormat = "Text",
            LogGroup = logGroupName,
        };

    /// <summary>
    /// Lambda execution trust policy scoped to lambda.amazonaws.com and this AWS account.
    /// AWS Connect invokes the function via lambda:InvokeFunction resource permission
    /// and never needs sts:AssumeRole on the execution role.
    /// </summary>
    public static string LambdaAssumeRolePolicy(string accountId) =>
        JsonSerializer.Serialize(new
        {
            Version = "2012-10-17",
            Statement = new[]
            {
                new
                {
                    Effect = "Allow",
                    Principal = new { Service = "lambda.amazonaws.com" },
                    Action = "sts:AssumeRole",
                    Condition = new
                    {
                        StringEquals = new Dictionary<string, string>
                        {
                            ["aws:SourceAccount"] = accountId,
                        },
                    },
                },
            },
        });

    /// <summary>
    /// Builds an in-memory Pulumi AssetArchive for the Lambda function (avoids
    /// predictable temp files in /tmp).
    /// </summary>
    public static AssetArchive CreateCodeArchive() =>
        new(new Dictionary<string, AssetOrArchive>
        {
            ["lambda_function.py"] = new StringAsset(GetLambdaCode()),
        });

    public LambdaStack(
        string name,
        WhispaConfig config,
        Output<string> backendUrl,
        Output<string> connectApiKeySecretArn,
        ComponentResourceOptions? options = null)
        : base("whispa:lambda:LambdaStack", name, options)
    {
        var functionName = config.ResourceName("connect-lambda");
        var accountId = Output.Create(GetCallerIdentity.InvokeAsync()).Apply(id => id.AccountId);

        // Managed CloudWatch Log Group with bounded retention. Uses a dedicated
        // non-default path (outside /aws/lambda/{functionName}) so upgrading
        // existing deployments never collides with AWS Lambda's auto-created
        // default log group.
        var logGroup = new LogGroup($"{name}-log-group", new LogGroupArgs
        {
            Name = ManagedLogGroupName(config.ProjectName, config.Environment, "connect-lambda"),
            RetentionInDays = config.LogRetentionDays,
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("connect-lambda-logs"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // Create IAM role for Lambda execution
        var lambdaRole = new Role($"{name}-role", new RoleArgs
        {
            Name = config.ResourceName("connect-lambda-role"),
            AssumeRolePolicy = accountId.Apply(LambdaAssumeRolePolicy),
            Tags = new InputMap<string>
            {
                ["Name"] = config.ResourceName("connect-lambda-role"),
                ["Project"] = config.ProjectName,
                ["Environment"] = config.Environment,
            },
        }, new CustomResourceOptions { Parent = this });

        // Attach basic Lambda execution policy (CloudWatch logs)
        new RolePolicyAttachment($"{name}-basic-execution", new RolePolicyAttachmentArgs
        {
            Role = lambdaRole.Name,
            PolicyArn = "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole",
        }, new CustomResourceOptions { Parent = this });

        // Narrow read-only access to the dedicated Connect API key secret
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

        // Create Lambda function with in-memory archive and Secrets Manager reference
        var lambda = new Function($"{name}-function", new FunctionArgs
        {
            Name = functionName,
            Runtime = Runtime.Python3d12,
            Handler = "lambda_function.lambda_handler",
            Role = lambdaRole.Arn,
            Code = CreateCodeArchive(),
            Timeout = 30,
            MemorySize = 128,
            LoggingConfig = CreateLoggingConfig(logGroup.Name),
            Environment = new FunctionEnvironmentArgs
            {
                Variables = new InputMap<string>
                {
                    // Backend URL is passed via environment variable
                    // The Lambda will append /awsconnect/call-started
                    ["WHISPA_API_URL"] = backendUrl,
                    // Secrets Manager ARN holding the Connect API key (fetched at cold start)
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

        // Grant AWS Connect permission to invoke this Lambda
        new Permission($"{name}-connect-permission", new PermissionArgs
        {
            Function = lambda.Name,
            Action = "lambda:InvokeFunction",
            Principal = "connect.amazonaws.com",
            SourceAccount = accountId,
            StatementId = "AllowAWSConnect",
        }, new CustomResourceOptions { Parent = this });

        FunctionArn = lambda.Arn;
        FunctionName = lambda.Name;
        LogGroupName = logGroup.Name;

        RegisterOutputs();
    }

    /// <summary>
    /// Returns the Lambda function Python code.
    /// Embedded directly to avoid file path issues during deployment.
    /// </summary>
    public static string GetLambdaCode() => """"
# AWS Connect Contact Flow Lambda for Whispa Integration.
#
# This Lambda is invoked from an AWS Connect Contact Flow when a call starts.
# It extracts call metadata and forwards it to the Whispa backend to start
# audio capture and transcription.

import json
import os
import urllib.error
import urllib.request

import boto3

WHISPA_API_URL = os.environ.get("WHISPA_API_URL", "")
CONNECT_API_KEY_SECRET_ARN = os.environ.get("CONNECT_API_KEY_SECRET_ARN", "")
_cached_api_key = None


def _get_api_key():
    """Fetch and cache the Connect API key from Secrets Manager (or legacy env fallback)."""
    global _cached_api_key
    if _cached_api_key is not None:
        return _cached_api_key
    if CONNECT_API_KEY_SECRET_ARN:
        client = boto3.client("secretsmanager")
        resp = client.get_secret_value(SecretId=CONNECT_API_KEY_SECRET_ARN)
        secret_string = (resp.get("SecretString") or "").strip()
        if secret_string.startswith("{"):
            parsed = json.loads(secret_string)
            _cached_api_key = str(parsed.get("CONNECT_API_KEY") or "").strip()
        else:
            _cached_api_key = secret_string
        return _cached_api_key
    _cached_api_key = os.environ.get("WHISPA_API_KEY", "").strip()
    return _cached_api_key


def lambda_handler(event, context):
    """Handle AWS Connect contact flow invocation."""
    details = event.get("Details", {})
    contact_data = details.get("ContactData", {})

    contact_id = contact_data.get("ContactId", "")
    instance_arn = contact_data.get("InstanceARN", "")

    customer_endpoint = contact_data.get("CustomerEndpoint", {})
    customer_number = customer_endpoint.get("Address", "")

    agent_data = contact_data.get("Agent", {})
    attributes = contact_data.get("Attributes", {})

    agent_arn = agent_data.get("ARN") or attributes.get("agent_arn") or None
    agent_username = (
        agent_data.get("Username")
        or attributes.get("agent_username")
        or contact_data.get("Name")
        or None
    )

    queue_data = contact_data.get("Queue", {})
    queue_name = queue_data.get("Name", "")

    initiation_method = contact_data.get("InitiationMethod", "")

    media_streams = contact_data.get("MediaStreams", {})
    customer_audio = media_streams.get("Customer", {}).get("Audio", {})
    stream_arn = customer_audio.get("StreamARN", "")

    if not stream_arn:
        print(
            f"ERROR: No StreamARN found for contact_id={contact_id or 'unknown'}. "
            "Ensure 'Start media streaming' block runs before this Lambda."
        )
        return {
            "statusCode": 400,
            "error": "Missing stream_arn - 'Start media streaming' block must run first",
        }

    if not contact_id:
        print("ERROR: No ContactId found in event.")
        return {"statusCode": 400, "error": "Missing contact_id in event"}

    payload = {
        "contact_id": contact_id,
        "stream_arn": stream_arn,
        "customer_number": customer_number or None,
        "agent_arn": agent_arn or None,
        "agent_username": agent_username or None,
        "instance_arn": instance_arn or None,
        "queue_name": queue_name or None,
        "initiation_method": initiation_method or None,
    }

    # Log only non-PII operational identifiers (never raw event, caller number, or attributes)
    print(f"Forwarding call-started event for contact_id={contact_id}")

    if WHISPA_API_URL:
        endpoint = f"{WHISPA_API_URL.rstrip('/')}/awsconnect/call-started"
        headers = {"Content-Type": "application/json"}

        try:
            api_key = _get_api_key()
            if api_key:
                headers["X-API-Key"] = api_key

            req = urllib.request.Request(
                endpoint,
                data=json.dumps(payload).encode("utf-8"),
                headers=headers,
                method="POST",
            )
            with urllib.request.urlopen(req, timeout=10) as resp:
                print(f"Whispa call-started response: contact_id={contact_id}, status={resp.status}")

        except urllib.error.HTTPError as e:
            print(f"Whispa HTTP error: contact_id={contact_id}, status={e.code}")

        except urllib.error.URLError as e:
            print(f"Whispa connection error: contact_id={contact_id}, reason={e.reason}")

        except Exception as e:
            print(f"Whispa unexpected error: contact_id={contact_id}, error={type(e).__name__}")
    else:
        print("WARNING: WHISPA_API_URL not configured, call will not be captured")

    return {
        "statusCode": 200,
        "contactId": contact_id,
        "streamArn": stream_arn,
    }
"""";
}
