using Pulumi;

namespace Whispa.Aws.Pulumi.Configuration;

/// <summary>
/// Strongly-typed configuration for Whispa AWS deployment.
/// Values are read from Pulumi config (Pulumi.{stack}.yaml) or CLI.
/// </summary>
public class WhispaConfig
{
    private readonly global::Pulumi.Config _config;
    private readonly global::Pulumi.Config _awsConfig;

    public WhispaConfig()
    {
        _config = new global::Pulumi.Config("whispa");
        _awsConfig = new global::Pulumi.Config("aws");
    }

    // ===================
    // AWS Configuration
    // ===================

    /// <summary>AWS region for deployment (e.g., "us-east-1", "ap-southeast-2")</summary>
    public string AwsRegion => _awsConfig.Require("region");

    /// <summary>AWS CLI profile Pulumi deploys with, if set (aws:profile)</summary>
    public string? AwsProfile => _awsConfig.Get("profile");

    // ===================
    // Network Configuration
    // ===================

    /// <summary>VPC CIDR block (default: 10.0.0.0/16)</summary>
    public string VpcCidr => _config.Get("vpcCidr") ?? "10.0.0.0/16";

    // ===================
    // Domain & SSL
    // ===================

    /// <summary>Frontend domain name (e.g., "whispa.example.com")</summary>
    public string DomainName => _config.Require("domainName");

    /// <summary>ACM certificate ARN for HTTPS (must be in same region)</summary>
    public string? CertificateArn => _config.Get("certificateArn");

    /// <summary>Automatically request/validate ACM cert in Route53 (requires hostedZoneId)</summary>
    public bool AutoCertificate => _config.GetBoolean("autoCertificate") ?? false;

    /// <summary>Optional API domain name (e.g., "api.whispa.example.com")</summary>
    public string? ApiDomainName => _config.Get("apiDomainName");

    /// <summary>Route53 hosted zone ID (optional - for automatic DNS)</summary>
    public string? HostedZoneId => _config.Get("hostedZoneId");

    // ===================
    // Database Configuration
    // ===================

    /// <summary>RDS instance class (default: db.t3.medium)</summary>
    public string DbInstanceClass => _config.Get("dbInstanceClass") ?? "db.t3.medium";

    /// <summary>RDS allocated storage in GB (default: 20)</summary>
    public int DbAllocatedStorage => _config.GetInt32("dbAllocatedStorage") ?? 20;

    /// <summary>Database name (default: whispa)</summary>
    public string DbName => _config.Get("dbName") ?? "whispa";

    /// <summary>Database username (default: whispa_admin)</summary>
    public string DbUsername => _config.Get("dbUsername") ?? "whispa_admin";

    /// <summary>Enable Multi-AZ for RDS (default: false - enable for production)</summary>
    public bool DbMultiAz => _config.GetBoolean("dbMultiAz") ?? false;

    /// <summary>Backup retention period in days (default: 7)</summary>
    public int DbBackupRetentionDays => _config.GetInt32("dbBackupRetentionDays") ?? 7;

    /// <summary>Additional externally-managed RDS instance identifiers to alarm on (optional)</summary>
    public string[] RdsInstanceIdentifiers => _config.GetObject<string[]>("rdsInstanceIdentifiers") ?? [];

    /// <summary>RDS cluster identifiers to alarm on (optional, e.g. Aurora)</summary>
    public string[] RdsClusterIdentifiers => _config.GetObject<string[]>("rdsClusterIdentifiers") ?? [];

    // ===================
    // Storage Configuration
    // ===================

    /// <summary>
    /// Region to replicate the audio bucket to, e.g. "ap-southeast-4" (optional).
    /// Unset means no replica. Must differ from aws:region.
    /// </summary>
    public string? AudioReplicaRegion => _config.Get("audioReplicaRegion");

    // ===================
    // ECS Configuration
    // ===================

    /// <summary>Container registry + org prefix for app images (default: ghcr.io/whispa-ai)</summary>
    public string ImageRegistry => _config.Get("imageRegistry") ?? "ghcr.io/whispa-ai";

    /// <summary>
    /// Backend container image. Precedence: explicit whispa:backendImage full ref >
    /// whispa:imageTag > the version baked into this infra release
    /// (<see cref="BuildInfo.DefaultImageTag"/>). Resolution lives in <see cref="ImageRef"/>.
    /// </summary>
    public string BackendImage => ImageRef.Resolve(
        _config.Get("backendImage"), _config.Get("imageTag"),
        ImageRegistry, "whispa-backend", BuildInfo.DefaultImageTag);

    /// <summary>Frontend container image. Same precedence as <see cref="BackendImage"/>.</summary>
    public string FrontendImage => ImageRef.Resolve(
        _config.Get("frontendImage"), _config.Get("imageTag"),
        ImageRegistry, "whispa-frontend", BuildInfo.DefaultImageTag);

    /// <summary>Backend CPU units (default: 512 = 0.5 vCPU)</summary>
    public int BackendCpu => _config.GetInt32("backendCpu") ?? 512;

    /// <summary>Backend memory in MB (default: 1024)</summary>
    public int BackendMemory => _config.GetInt32("backendMemory") ?? 1024;

    /// <summary>Frontend CPU units (default: 256 = 0.25 vCPU)</summary>
    public int FrontendCpu => _config.GetInt32("frontendCpu") ?? 256;

    /// <summary>Frontend memory in MB (default: 512)</summary>
    public int FrontendMemory => _config.GetInt32("frontendMemory") ?? 512;

    /// <summary>Number of task replicas (default: 1 for dev, use 2+ for production)</summary>
    public int DesiredCount => _config.GetInt32("desiredCount") ?? 1;

    /// <summary>
    /// Roll the frontend out alongside the backend instead of after it
    /// (default: false). Roughly halves deploy time, but a backend rollout
    /// that fails then leaves the new frontend running against the previous
    /// backend. For test environments; keep off in production.
    /// </summary>
    public bool ParallelRollouts => _config.GetBoolean("parallelRollouts") ?? false;

    // ===================
    // Email Configuration (AWS SES)
    // ===================

    /// <summary>Verified SES sender email address</summary>
    public string MailFrom => _config.Require("mailFrom");

    /// <summary>Sender display name (default: Whispa)</summary>
    public string MailFromName => _config.Get("mailFromName") ?? "Whispa";

    /// <summary>Feedback/support email address</summary>
    public string FeedbackEmail => _config.Get("feedbackEmail") ?? MailFrom;

    /// <summary>
    /// AWS region for SES sends (defaults to the deployment region). SES identities and
    /// sandbox status are per region, so a stack can send through a region where
    /// <c>mailFrom</c> is already verified and out of the sandbox.
    /// </summary>
    public string SesRegion => _config.Get("sesRegion") ?? AwsRegion;

    /// <summary>Client/deployment name stamped into feedback email subjects (default: Whispa)</summary>
    public string ClientName => _config.Get("clientName") ?? "Whispa";

    // ===================
    // Bootstrap Admin
    // ===================

    /// <summary>Initial admin email (required)</summary>
    public string SuperuserEmail => _config.Require("superuserEmail");

    /// <summary>Initial admin password (required, secret)</summary>
    public Output<string> SuperuserPassword => _config.RequireSecret("superuserPassword");

    // ===================
    // Application URLs
    // ===================

    /// <summary>Frontend URL (e.g., "https://whispa.example.com")</summary>
    public string FrontendUrl => _config.Require("frontendUrl");

    /// <summary>CORS allowed origins as JSON array (e.g., '["https://whispa.example.com"]')</summary>
    public string CorsOrigins => _config.Get("corsOrigins") ?? $"[\"{FrontendUrl}\"]";

    // ===================
    // API Keys (Secrets)
    // ===================

    /// <summary>OpenRouter/LLM API key (optional when using Bedrock models)</summary>
    public Output<string>? LlmApiKey => _config.GetSecret("llmApiKey");

    /// <summary>Whether an LLM API key is configured</summary>
    public bool HasLlmApiKey => _config.Get("llmApiKey") != null;

    /// <summary>LLM base URL (optional, defaults to OpenRouter)</summary>
    public string? LlmBaseUrl => _config.Get("llmBaseUrl");

    /// <summary>Dedicated Azure OpenAI API key</summary>
    public Output<string>? AzureOpenAiApiKey => _config.GetSecret("azureOpenAiApiKey");

    /// <summary>Whether a dedicated Azure OpenAI API key is configured</summary>
    public bool HasAzureOpenAiApiKey => _config.Get("azureOpenAiApiKey") != null;

    /// <summary>Azure OpenAI resource endpoint</summary>
    public string? AzureOpenAiEndpoint => _config.Get("azureOpenAiEndpoint");

    /// <summary>Azure OpenAI API version used by LiteLLM</summary>
    public string AzureApiVersion => _config.Get("azureApiVersion") ?? "2025-04-01-preview";

    /// <summary>Deepgram API key (optional - for Deepgram STT)</summary>
    public Output<string>? DeepgramApiKey => _config.GetSecret("deepgramApiKey");

    /// <summary>Whether Deepgram API key is configured</summary>
    public bool HasDeepgramApiKey => _config.Get("deepgramApiKey") != null;

    /// <summary>ElevenLabs API key (optional - for ElevenLabs STT)</summary>
    public Output<string>? ElevenlabsApiKey => _config.GetSecret("elevenlabsApiKey");

    /// <summary>Whether ElevenLabs API key is configured</summary>
    public bool HasElevenlabsApiKey => _config.Get("elevenlabsApiKey") != null;

    /// <summary>AssemblyAI API key (optional - for AssemblyAI STT)</summary>
    public Output<string>? AssemblyaiApiKey => _config.GetSecret("assemblyaiApiKey");

    /// <summary>Whether AssemblyAI API key is configured</summary>
    public bool HasAssemblyaiApiKey => _config.Get("assemblyaiApiKey") != null;

    // ===================
    // Generic env var passthrough (experimental / fast-moving config)
    // ===================

    /// <summary>
    /// Plaintext env passthrough: a map of NAME =&gt; value injected verbatim into the backend
    /// container's environment. Use for non-secret, experimental, or fast-moving config without
    /// changing infra code — set it in the stack yaml as `whispa:extraEnv`. NOTE: values are
    /// visible in the task definition and logs; put API keys / secrets in ExtraSecrets instead.
    /// </summary>
    public Dictionary<string, string> ExtraEnv =>
        _config.GetObject<Dictionary<string, string>>("extraEnv") ?? new Dictionary<string, string>();

    /// <summary>
    /// Secret env passthrough: a map of ENV_VAR_NAME =&gt; secret value. Values are stored in the
    /// api-keys Secrets Manager secret and injected via the container's `secrets` block (never in
    /// plaintext). Set per key with the `whispa:` prefix — without it Pulumi files the key under
    /// the project's name (`whispa-aws:extraSecrets`), which is not read here:
    ///   pulumi config set --secret --path 'whispa:extraSecrets.CARTESIA_API_KEY' YOUR_KEY
    /// </summary>
    public Output<Dictionary<string, string>> ExtraSecrets =>
        _config.GetSecretObject<Dictionary<string, string>>("extraSecrets")
            ?? Output.Create(new Dictionary<string, string>());

    // ===================
    // LLM Model Configuration
    // ===================

    /// <summary>Default LLM model for all analyzers</summary>
    public string? LlmModelDefault => _config.Get("llmModelDefault");

    /// <summary>LLM model for action cards analyzer</summary>
    public string? LlmModelActionCards => _config.Get("llmModelActionCards");

    /// <summary>LLM model for identity verification</summary>
    public string? LlmModelIdentityVerification => _config.Get("llmModelIdentityVerification");

    /// <summary>LLM model for coaching feedback</summary>
    public string? LlmModelCoaching => _config.Get("llmModelCoaching");

    /// <summary>LLM model for summary generation</summary>
    public string? LlmModelSummary => _config.Get("llmModelSummary");

    /// <summary>Fallback LLM model for summary generation</summary>
    public string? LlmModelSummaryFallback => _config.Get("llmModelSummaryFallback");

    /// <summary>LLM model for scenario-linked call tagging</summary>
    public string? LlmModelTagging => _config.Get("llmModelTagging");

    /// <summary>LLM model for commitment outcome extraction</summary>
    public string? LlmModelOutcome => _config.Get("llmModelOutcome");

    /// <summary>Fallback LLM model for commitment outcome extraction</summary>
    public string? LlmModelOutcomeFallback => _config.Get("llmModelOutcomeFallback");

    /// <summary>LLM model for post-call client classification</summary>
    public string? LlmModelClient => _config.Get("llmModelClient");

    /// <summary>LLM model for call classification</summary>
    public string? LlmModelClassification => _config.Get("llmModelClassification");

    /// <summary>LLM model for in-call chat</summary>
    public string? LlmModelChat => _config.Get("llmModelChat");

    /// <summary>LLM model for QA scorecard generation</summary>
    public string? LlmModelScorecard => _config.Get("llmModelScorecard");

    /// <summary>LLM model for QA insights narratives</summary>
    public string? LlmModelNarrative => _config.Get("llmModelNarrative");

    /// <summary>LLM model for AI caller supervisor escalation</summary>
    public string? LlmModelSupervisor => _config.Get("llmModelSupervisor");

    // ===================
    // AWS Bedrock Configuration
    // ===================

    /// <summary>
    /// Default LLM provider passed to the backend (bedrock | azure | openrouter | openai).
    /// "bedrock" (default) needs no API key and works with zero model config —
    /// the backend derives a region-appropriate Claude default. Set to a
    /// non-Bedrock provider only with its credentials and model overrides.
    /// </summary>
    public string LlmProvider => _config.Get("llmProvider") ?? "bedrock";

    /// <summary>Whether this deployment uses AWS Bedrock for LLM calls (drives IAM grants).</summary>
    public bool UseBedrock => string.Equals(LlmProvider, "bedrock", StringComparison.OrdinalIgnoreCase);

    /// <summary>AWS region for Bedrock API calls (defaults to the deployment region).</summary>
    public string BedrockRegion => _config.Get("bedrockRegion") ?? AwsRegion;

    // ===================
    // Transcription Settings
    // ===================

    /// <summary>Telephony transcription provider: elevenlabs, deepgram, assemblyai, or amazon (default: elevenlabs)</summary>
    public string TranscriptionProvider => _config.Get("transcriptionProvider") ?? "elevenlabs";

    /// <summary>
    /// AssemblyAI streaming base URL (scheme+host[:port], no path). Point at a self-hosted
    /// Universal-Streaming deployment for data residency; leave unset to use AssemblyAI's
    /// managed cloud. Both streaming paths (agent-assist WebSocket + AI-call plugin) append "/v3/ws".
    /// </summary>
    public string? AssemblyaiStreamingBaseUrl => _config.Get("assemblyaiStreamingBaseUrl");

    /// <summary>
    /// Master switch for per-call STT keyterm biasing (STT_DYNAMIC_KEYTERMS_ENABLED).
    /// On by default, matching the backend: recognition is biased toward each call's own
    /// names, address and scenario vocabulary. AssemblyAI bills keyterm prompting
    /// separately, so set this to false to opt a deployment out.
    /// </summary>
    public bool SttDynamicKeyterms => _config.GetBoolean("sttDynamicKeyterms") ?? true;

    /// <summary>
    /// Adds the built-in AU collections vocabulary to the keyterm set (STT_KEYTERM_DOMAIN_DEFAULTS).
    /// Only has effect when sttDynamicKeyterms is enabled.
    /// </summary>
    public bool SttKeytermDomainDefaults => _config.GetBoolean("sttKeytermDomainDefaults") ?? false;

    // ===================
    // AI Voice Calls (LiveKit)
    // ===================

    /// <summary>LiveKit project URL (wss://...). When unset, the in-process AI-call worker stays dormant.</summary>
    public string? LiveKitUrl => _config.Get("liveKitUrl");

    /// <summary>LiveKit API key (secret).</summary>
    public Output<string>? LiveKitApiKey => _config.GetSecret("liveKitApiKey");

    /// <summary>LiveKit API secret (secret).</summary>
    public Output<string>? LiveKitApiSecret => _config.GetSecret("liveKitApiSecret");

    /// <summary>Whether LiveKit credentials are configured (gates secret injection + the AI-call worker).</summary>
    public bool HasLiveKit => _config.Get("liveKitApiKey") != null && _config.Get("liveKitApiSecret") != null;

    /// <summary>LiveKit outbound SIP trunk ID (ST_...) for dialing out via Twilio. Optional.</summary>
    public string? LiveKitSipOutboundTrunkId => _config.Get("liveKitSipOutboundTrunkId");

    /// <summary>
    /// Worker name the AI-call worker registers under. MUST be unique per environment: workers
    /// sharing a name against one LiveKit project form a single pool and jobs round-robin across
    /// them. Defaults to "whispa-ai-collector-{environment}" so stacks never collide by accident.
    /// </summary>
    public string? LiveKitAiAgentName => _config.Get("liveKitAiAgentName");

    // ===================
    // Seeding
    // ===================

    /// <summary>
    /// Comma-separated scenario names to auto-seed on container startup (after migrations).
    /// Empty/null = no auto-seeding. "all" = seed every scenario. "a,b,c" = seed those filters.
    /// Maps to the SEED_SCENARIOS env var consumed by entrypoint.prod.sh.
    /// </summary>
    public string? SeedScenarios => _config.Get("seedScenarios");

    // ===================
    // Feature Flags
    // ===================

    /// <summary>Show signup CTA (default: false for self-hosted)</summary>
    public bool ShowSignupCta => _config.GetBoolean("showSignupCta") ?? false;

    // ===================
    // Observability (Optional)
    // ===================

    /// <summary>Sentry DSN for error tracking (optional)</summary>
    public string? SentryDsn => _config.Get("sentryDsn");

    /// <summary>Langfuse public key (optional)</summary>
    public string? LangfusePublicKey => _config.Get("langfusePublicKey");

    /// <summary>Langfuse secret key (optional)</summary>
    public Output<string>? LangfuseSecretKey => _config.GetSecret("langfuseSecretKey");

    /// <summary>Whether Langfuse secret key is configured</summary>
    public bool HasLangfuseSecretKey => _config.Get("langfuseSecretKey") != null;

    /// <summary>Langfuse host URL (optional, for self-hosted Langfuse)</summary>
    public string? LangfuseHost => _config.Get("langfuseHost");

    /// <summary>
    /// Days to keep backend and frontend logs (default: 30). Application logs
    /// can contain call and debtor details, so keep them no longer than needed.
    /// </summary>
    public int LogRetentionDays => RetentionDays("logRetentionDays", 30);

    /// <summary>
    /// Days to keep VPC flow logs (default: 365). They record connection
    /// metadata only (addresses, ports, bytes), no application data.
    /// </summary>
    public int FlowLogRetentionDays => RetentionDays("flowLogRetentionDays", 365);

    /// <summary>Retention periods CloudWatch Logs accepts (0 = never expire is deliberately excluded)</summary>
    public static readonly int[] CloudWatchRetentionDays =
        [1, 3, 5, 7, 14, 30, 60, 90, 120, 150, 180, 365, 400, 545, 731, 1096, 1827, 2192, 2557, 2922, 3288, 3653];

    private int RetentionDays(string key, int defaultDays)
    {
        var days = _config.GetInt32(key) ?? defaultDays;
        if (!CloudWatchRetentionDays.Contains(days))
        {
            throw new InvalidOperationException(
                $"{key} must be one of the retention periods CloudWatch Logs accepts: "
                + $"{string.Join(", ", CloudWatchRetentionDays)}; got {days}.");
        }

        return days;
    }

    /// <summary>Whether to create RDS I/O alarms (default: enabled when SNS/email config is provided)</summary>
    public bool EnableRdsIoAlarms =>
        _config.GetBoolean("enableRdsIoAlarms")
        ?? (!string.IsNullOrWhiteSpace(AlarmSnsTopicArn)
            || !string.IsNullOrWhiteSpace(AlarmEmailAddress));

    /// <summary>Whether to alert when an ECS deployment fails (default: enabled when SNS/email config is provided)</summary>
    public bool EnableDeploymentAlerts =>
        _config.GetBoolean("enableDeploymentAlerts")
        ?? (!string.IsNullOrWhiteSpace(AlarmSnsTopicArn)
            || !string.IsNullOrWhiteSpace(AlarmEmailAddress));

    /// <summary>Whether to alarm on load balancer latency, 5XX errors and unhealthy targets (default: enabled when SNS/email config is provided)</summary>
    public bool EnableLoadBalancerAlarms =>
        _config.GetBoolean("enableLoadBalancerAlarms")
        ?? (!string.IsNullOrWhiteSpace(AlarmSnsTopicArn)
            || !string.IsNullOrWhiteSpace(AlarmEmailAddress));

    /// <summary>Existing SNS topic ARN for CloudWatch alarm notifications (optional)</summary>
    public string? AlarmSnsTopicArn => _config.Get("alarmSnsTopicArn");

    /// <summary>Email address to subscribe to the alert SNS topic (optional)</summary>
    public string? AlarmEmailAddress => _config.Get("alarmEmailAddress");

    /// <summary>DiskQueueDepth alarm threshold (default: 10)</summary>
    public double RdsDiskQueueDepthAlarmThreshold => _config.GetDouble("rdsDiskQueueDepthAlarmThreshold") ?? 10;

    /// <summary>ReadIOPS alarm threshold for RDS instances (default: 1000)</summary>
    public double RdsReadIopsAlarmThreshold => _config.GetDouble("rdsReadIopsAlarmThreshold") ?? 1000;

    /// <summary>WriteIOPS alarm threshold for RDS instances (default: 1000)</summary>
    public double RdsWriteIopsAlarmThreshold => _config.GetDouble("rdsWriteIopsAlarmThreshold") ?? 1000;

    /// <summary>VolumeReadIOPs alarm threshold for Aurora clusters (default: 1000)</summary>
    public double RdsVolumeReadIopsAlarmThreshold => _config.GetDouble("rdsVolumeReadIopsAlarmThreshold") ?? 1000;

    /// <summary>VolumeWriteIOPS alarm threshold for Aurora clusters (default: 1000)</summary>
    public double RdsVolumeWriteIopsAlarmThreshold => _config.GetDouble("rdsVolumeWriteIopsAlarmThreshold") ?? 1000;

    /// <summary>Free storage space threshold in bytes for standard RDS instances (default: 5 GiB)</summary>
    public double RdsFreeStorageSpaceAlarmThreshold => _config.GetDouble("rdsFreeStorageSpaceAlarmThreshold")
        ?? 5d * 1024 * 1024 * 1024;

    /// <summary>Freeable memory threshold in bytes for RDS instances (default: 256 MiB)</summary>
    public double RdsFreeableMemoryAlarmThreshold => _config.GetDouble("rdsFreeableMemoryAlarmThreshold")
        ?? 256d * 1024 * 1024;

    /// <summary>CPU utilization percentage threshold for RDS instances (default: 80)</summary>
    public double RdsCpuUtilizationAlarmThreshold => _config.GetDouble("rdsCpuUtilizationAlarmThreshold") ?? 80;

    /// <summary>Free local storage threshold in bytes for Aurora clusters (default: 2 GiB)</summary>
    public double RdsFreeLocalStorageAlarmThreshold => _config.GetDouble("rdsFreeLocalStorageAlarmThreshold")
        ?? 2d * 1024 * 1024 * 1024;

    /// <summary>Aurora volume bytes left threshold in bytes for Aurora MySQL clusters (default: 10 GiB)</summary>
    public double AuroraVolumeBytesLeftTotalAlarmThreshold => _config.GetDouble("auroraVolumeBytesLeftTotalAlarmThreshold")
        ?? 10d * 1024 * 1024 * 1024;

    /// <summary>Aurora MySQL cluster identifiers for AuroraVolumeBytesLeftTotal alarms (optional)</summary>
    public string[] AuroraMySqlClusterIdentifiers => _config.GetObject<string[]>("auroraMySqlClusterIdentifiers") ?? [];

    // ===================
    // AWS Connect Integration (Optional)
    // ===================

    /// <summary>Enable AWS Connect integration (auto-enabled if connectInstanceId is set)</summary>
    public bool EnableAwsConnect => _config.GetBoolean("enableAwsConnect") ?? !string.IsNullOrWhiteSpace(ConnectInstanceId);

    /// <summary>AWS Connect instance ID (required if enableAwsConnect is true)</summary>
    public string? ConnectInstanceId => _config.Get("connectInstanceId");

    /// <summary>KVS stream name prefix (default: whispa-connect)</summary>
    public string KvsStreamPrefix => _config.Get("kvsStreamPrefix") ?? "whispa-connect";

    // Note: Connect API key is now auto-generated in SecretsStack
    // and passed directly to the Lambda and backend container.

    /// <summary>Deploy AWS Connect Lambda function via Pulumi (default: true when enableAwsConnect is true)</summary>
    public bool DeployConnectLambda => _config.GetBoolean("deployConnectLambda") ?? EnableAwsConnect;

    /// <summary>Deploy EventBridge consumer Lambda for Connect contact events (default: true when enableAwsConnect is true)</summary>
    public bool DeployEventBridgeConsumer => _config.GetBoolean("deployEventBridgeConsumer") ?? EnableAwsConnect;

    // ===================
    // Inbound UDP media (real-time call audio)
    // ===================

    /// <summary>
    /// Deploy the inbound UDP media path (default: false).
    /// Adds a Network Load Balancer with UDP listeners in front of the backend
    /// service, for providers that stream live call audio as RTP. Off unless a
    /// deployment explicitly needs it — an ALB cannot carry UDP at all.
    /// </summary>
    public bool MediaIngressEnabled => _config.GetBoolean("mediaIngressEnabled") ?? false;

    /// <summary>
    /// UDP ports forwarded to the backend task (default: 42010, 42011).
    /// Only pre-registered ports are forwarded, so the application shares this
    /// fixed set across all concurrent calls; two ports carry any number of
    /// calls. Each port costs a listener and a target group.
    /// </summary>
    public int[] MediaIngressPorts =>
        _config.GetObject<int[]>("mediaIngressPorts") ?? [42010, 42011];

    /// <summary>
    /// Source CIDRs allowed to send media, e.g. ["203.0.113.0/24"].
    /// Empty means the port is open to the internet, so set this to the
    /// provider's media ranges wherever they are known.
    /// </summary>
    public string[] MediaIngressAllowedCidrs =>
        _config.GetObject<string[]>("mediaIngressAllowedCidrs") ?? [];

    /// <summary>
    /// Maximum media ports. ECS permits at most five target groups per service
    /// and one is already used by the ALB, so more than four would fail at
    /// deploy time rather than at configuration time.
    /// </summary>
    public const int MaxMediaIngressPorts = 4;

    /// <summary>
    /// Reject a media configuration that would deploy but not work, or that
    /// would silently expose the ports to the internet.
    /// </summary>
    public void ValidateMediaIngress()
    {
        if (!MediaIngressEnabled)
        {
            return;
        }

        var ports = MediaIngressPorts;
        if (ports.Length == 0)
        {
            throw new InvalidOperationException(
                "mediaIngressEnabled requires mediaIngressPorts; an empty list would "
                + "create a paid load balancer that forwards nothing.");
        }

        if (ports.Length > MaxMediaIngressPorts)
        {
            throw new InvalidOperationException(
                $"mediaIngressPorts allows at most {MaxMediaIngressPorts} ports "
                + "(ECS permits five target groups per service and the load balancer "
                + $"already uses one); got {ports.Length}.");
        }

        if (ports.Distinct().Count() != ports.Length)
        {
            throw new InvalidOperationException(
                "mediaIngressPorts must be distinct; duplicates would collide as "
                + "resource names and listeners.");
        }

        foreach (var port in ports)
        {
            if (port is < 1 or > 65535)
            {
                throw new InvalidOperationException(
                    $"mediaIngressPorts contains an invalid port: {port}.");
            }
        }

        // Fail closed. An empty list previously meant 0.0.0.0/0, which exposed an
        // unauthenticated UDP parser to the internet from a single boolean — too
        // easy to do by accident for a product other people self-host. Operators
        // who genuinely want that must now say so explicitly.
        var cidrs = MediaIngressAllowedCidrs;
        if (cidrs.Length == 0)
        {
            throw new InvalidOperationException(
                "mediaIngressEnabled requires mediaIngressAllowedCidrs. Set your "
                + "provider's media ranges, or \"0.0.0.0/0\" to deliberately accept "
                + "media from anywhere.");
        }

        foreach (var cidr in cidrs)
        {
            var parts = cidr.Split('/');
            if (parts.Length != 2
                || !System.Net.IPAddress.TryParse(parts[0], out _)
                || !int.TryParse(parts[1], out var prefix)
                || prefix is < 0 or > 32)
            {
                throw new InvalidOperationException(
                    $"mediaIngressAllowedCidrs contains an invalid CIDR: {cidr}");
            }
        }
    }

    // ===================
    // Resource Naming
    // ===================

    /// <summary>
    /// Custom resource prefix (e.g., "whispa-dev", "acme-prod").
    /// If set, this is used directly instead of {projectName}-{environment}.
    /// </summary>
    public string? ResourcePrefix => _config.Get("resourcePrefix");

    /// <summary>Environment name used for resource naming (default: derived from stack name)</summary>
    public string Environment => _config.Get("environment") ?? Deployment.Instance.StackName;

    /// <summary>Whether this is a production environment (see <see cref="IsProductionEnvironment"/>)</summary>
    public bool IsProduction => IsProductionEnvironment(Environment);

    /// <summary>
    /// Enable ECS Exec on the backend service for interactive break-glass debugging
    /// (default: false in production, true in non-production). Frontend tasks never
    /// enable ECS Exec. When enabled, sessions are audit-logged to CloudWatch Logs.
    /// </summary>
    public bool EnableEcsExec => _config.GetBoolean("enableEcsExec") ?? !IsProduction;

    /// <summary>
    /// Enable deletion protection on RDS and ALB (default: true in production).
    /// Set explicitly via whispa:deletionProtection to override environment inference.
    /// </summary>
    public bool DeletionProtection => _config.GetBoolean("deletionProtection") ?? IsProduction;

    /// <summary>
    /// Expose FastAPI interactive docs (/docs, /redoc, /openapi.json) through the ALB
    /// (default: false in production, true in non-production).
    /// </summary>
    public bool ExposeApiDocs => _config.GetBoolean("exposeApiDocs") ?? !IsProduction;

    /// <summary>
    /// Provision a managed regional AWS WAFv2 Web ACL and attach it to the ALB
    /// (default: false). Mutually exclusive with whispa:wafWebAclArn.
    /// </summary>
    public bool EnableWaf => _config.GetBoolean("enableWaf") ?? false;

    /// <summary>
    /// Managed WAF evaluation mode when enableWaf is true: "count" (monitoring only,
    /// default) or "block" (enforce managed rule groups).
    /// </summary>
    public string WafMode => (_config.Get("wafMode") ?? "count").Trim().ToLowerInvariant();

    /// <summary>
    /// Optional map of AWS managed rule group name -> sub-rule names to keep in Count
    /// mode even when wafMode is "block" (e.g. {"AWSManagedRulesCommonRuleSet": ["NoUserAgent_HEADER"]}).
    /// </summary>
    public Dictionary<string, string[]> WafRuleCountOverrides =>
        _config.GetObject<Dictionary<string, string[]>>("wafRuleCountOverrides") ?? new();

    /// <summary>
    /// Optional AWS WAFv2 Web ACL ARN to associate with the Application Load Balancer.
    /// Mutually exclusive with whispa:enableWaf.
    /// </summary>
    public string? WafWebAclArn => _config.Get("wafWebAclArn");

    /// <summary>
    /// Reject conflicting or invalid WAF configuration before Pulumi talks to AWS.
    /// </summary>
    public void ValidateWaf() =>
        ValidateWafConfig(EnableWaf, WafWebAclArn, WafMode, WafRuleCountOverrides);

    public static void ValidateWafConfig(
        bool enableWaf,
        string? wafWebAclArn,
        string? wafMode,
        IReadOnlyDictionary<string, string[]>? ruleCountOverrides = null)
    {
        if (enableWaf && !string.IsNullOrWhiteSpace(wafWebAclArn))
        {
            throw new InvalidOperationException(
                "enableWaf and wafWebAclArn cannot both be set: an ALB supports only one "
                + "AWS WAFv2 Web ACL association. Use enableWaf for the managed Web ACL, or "
                + "wafWebAclArn to attach an externally managed Web ACL.");
        }

        var normalizedMode = Components.WafStack.NormalizeMode(wafMode);
        if (normalizedMode != Components.WafStack.ModeCount && normalizedMode != Components.WafStack.ModeBlock)
        {
            throw new InvalidOperationException(
                $"wafMode must be \"{Components.WafStack.ModeCount}\" or \"{Components.WafStack.ModeBlock}\"; "
                + $"got \"{wafMode}\".");
        }

        if (ruleCountOverrides is null)
        {
            return;
        }

        var knownGroups = new HashSet<string>(Components.WafStack.ManagedRuleGroups, StringComparer.Ordinal);
        foreach (var (group, rules) in ruleCountOverrides)
        {
            if (!knownGroups.Contains(group))
            {
                throw new InvalidOperationException(
                    $"wafRuleCountOverrides contains unknown managed rule group \"{group}\". "
                    + $"Supported groups: {string.Join(", ", Components.WafStack.ManagedRuleGroups)}.");
            }

            if (rules is null)
            {
                continue;
            }

            foreach (var rule in rules)
            {
                var trimmed = rule?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(trimmed)
                    || !System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"^[0-9A-Za-z_-]{1,128}$"))
                {
                    throw new InvalidOperationException(
                        $"wafRuleCountOverrides[\"{group}\"] contains an invalid rule name: \"{rule}\".");
                }
            }
        }
    }

    /// <summary>
    /// Store ALB HTTP access logs in an encrypted, lifecycle-managed S3 bucket
    /// (default: false; recommended true for production forensic readiness).
    /// </summary>
    public bool EnableAlbAccessLogs => _config.GetBoolean("enableAlbAccessLogs") ?? false;

    /// <summary>Retention period in days for ALB access logs when enabled (default: 90)</summary>
    public int AlbAccessLogsRetentionDays => _config.GetInt32("albAccessLogsRetentionDays") ?? 90;

    /// <summary>
    /// An environment is production when its name is "prod" or "production", or
    /// ends with "-prod", "_prod", "-production", or "_production" (case-insensitive).
    /// The single definition every production-only setting uses.
    /// </summary>
    public static bool IsProductionEnvironment(string environment)
    {
        if (string.IsNullOrWhiteSpace(environment))
        {
            return false;
        }

        var normalized = environment.Trim();
        return normalized.Equals("prod", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("production", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("-prod", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("_prod", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("-production", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("_production", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Project name prefix for resources (default: whispa)</summary>
    public string ProjectName => _config.Get("projectName") ?? "whispa";

    /// <summary>
    /// Generate a resource name with appropriate prefix.
    /// Uses resourcePrefix if set, otherwise {projectName}-{environment}-{name}.
    /// </summary>
    public string ResourceName(string name) =>
        !string.IsNullOrWhiteSpace(ResourcePrefix)
            ? $"{ResourcePrefix}-{name}"
            : $"{ProjectName}-{Environment}-{name}";

    /// <summary>
    /// Get the effective prefix used for resources (for display/documentation).
    /// </summary>
    public string EffectivePrefix =>
        !string.IsNullOrWhiteSpace(ResourcePrefix)
            ? ResourcePrefix
            : $"{ProjectName}-{Environment}";
}
