# Configuration Reference

This document describes all configuration options for your Whispa deployment.

## How Configuration Works

Pulumi configuration lives in a `Pulumi.<stack>.yaml` file. **You can edit this file directly** instead of running `pulumi config set` for each value. The only exception is **secrets** (API keys, passwords), which must be set via the CLI so Pulumi can encrypt them:

```bash
pulumi config set --secret whispa:superuserPassword "your-password"
```

To get started quickly, copy the example file:

```bash
cd infra/pulumi
cp Pulumi.dev.yaml.example Pulumi.<your-stack>.yaml
# Edit the file with your values, then set secrets:
pulumi config set --secret whispa:superuserPassword "your-password"
```

## Required Configuration

| Key | Description | Example |
|-----|-------------|---------|
| `aws:region` | AWS region for deployment | `us-east-1` |
| `whispa:domainName` | Your domain for Whispa | `whispa.company.com` |
| `whispa:frontendUrl` | Full frontend URL | `https://whispa.company.com` |
| `whispa:mailFrom` | Verified SES sender email | `noreply@company.com` |

You must also provide either `whispa:certificateArn` OR enable `whispa:autoCertificate` (with `whispa:hostedZoneId`).

## Resource Naming

Control how AWS resources are named:

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:resourcePrefix` | (none) | Custom prefix for all resources (e.g., `acme-prod`) |
| `whispa:projectName` | `whispa` | Project name (used if resourcePrefix not set) |
| `whispa:environment` | Stack name | Environment name (used if resourcePrefix not set) |

**Resource naming behavior:**
- If `resourcePrefix` is set: `{resourcePrefix}-{resourceType}` (e.g., `acme-prod-alb`)
- If not set: `{projectName}-{environment}-{resourceType}` (e.g., `whispa-prod-alb`)

**Production environments:** an environment whose name ends in `prod` (e.g., `prod`, `acme-prod`) is treated as production: the database and load balancer get deletion protection, and deleting the database takes a final snapshot first. This uses `whispa:environment` (the stack name by default), not `resourcePrefix`.

## Networking

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:vpcCidr` | `10.0.0.0/16` | VPC CIDR block (must be /20 or larger) |

The deployment always creates 2 AZs, a NAT Gateway, and public/private subnets.
VPC flow logs (all traffic) go to the CloudWatch log group `/vpc/{projectName}/{environment}/flow-logs`; see [Log retention](#log-retention).

### Web Application Firewall (WAF)

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:enableWaf` | `false` | Provision a managed regional AWS WAFv2 Web ACL and attach it to the ALB. Mutually exclusive with `whispa:wafWebAclArn` |
| `whispa:wafMode` | `count` | Managed WAF action mode: `count` (watch-only metrics, no blocking) or `block` (enforce managed rule groups) |
| `whispa:wafRuleCountOverrides` | `{}` | Optional JSON map of `{ managedRuleGroupName: [subRuleName, ...] }` whose sub-rules stay in `Count` mode even when `wafMode` is `block` |
| `whispa:wafWebAclArn` | (none) | Bring-your-own regional AWS WAFv2 Web ACL ARN to associate with the ALB. Mutually exclusive with `whispa:enableWaf` |

The managed Web ACL attaches `AWSManagedRulesAmazonIpReputationList`, `AWSManagedRulesKnownBadInputsRuleSet`, and `AWSManagedRulesCommonRuleSet` (925 WCU total) with CloudWatch metrics enabled and request sampling/logging disabled so customer request payloads are not stored in AWS WAF. `SizeRestrictions_BODY` in `AWSManagedRulesCommonRuleSet` stays in `Count` mode by default because Whispa accepts multipart audio, CSV, and screenshot uploads larger than AWS WAF's 8 KB body-size threshold (the backend enforces per-endpoint upload size limits).

Roll out in `count` mode first, inspect `AWS/WAFV2` `CountedRequests` metrics over real login, upload, integration, and WebSocket traffic, add any false-positive sub-rules to `whispa:wafRuleCountOverrides`, then switch `whispa:wafMode` to `block`. WAF covers HTTP(S) through the ALB, not separate UDP media ingress or frames inside an already-established WebSocket connection.

## Database (RDS)

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:dbInstanceClass` | `db.t3.medium` | RDS instance type |
| `whispa:dbAllocatedStorage` | `20` | Storage in GB |
| `whispa:dbName` | `whispa` | Database name |
| `whispa:dbUsername` | `whispa_admin` | Database username |
| `whispa:dbBackupRetentionDays` | `7` | Backup retention in days |
| `whispa:dbMultiAz` | `false` | Enable Multi-AZ (recommended for production) |

## Compute (ECS Fargate)

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:backendCpu` | `512` | Backend CPU units (256, 512, 1024, 2048, 4096) |
| `whispa:backendMemory` | `1024` | Backend memory in MB |
| `whispa:frontendCpu` | `256` | Frontend CPU units |
| `whispa:frontendMemory` | `512` | Frontend memory in MB |
| `whispa:desiredCount` | `1` | Number of task replicas (applies to both backend and frontend) |
| `whispa:parallelRollouts` | `false` | Roll the frontend out alongside the backend instead of after it. Roughly halves deploy time; if the backend rollout fails, the new frontend is left running against the previous backend. For test environments only |

## App Version (Container Images)

The infra you deploy already defaults to the app version it was released with, so
in the common case you set **nothing** here — checking out infra at tag `v0.0.71`
deploys app images `0.0.71`. Use the keys below only to override.

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:imageTag` | the version this infra release was built for | App version to deploy (e.g. `0.0.71`). The simple way to pin a specific version. |
| `whispa:imageRegistry` | `ghcr.io/whispa-ai` | Registry + org prefix for the app images |
| `whispa:backendImage` | derived from `imageRegistry` + `imageTag` | Full backend image ref (advanced — wins over `imageTag`) |
| `whispa:frontendImage` | derived from `imageRegistry` + `imageTag` | Full frontend image ref (advanced — wins over `imageTag`) |

To upgrade, move to a newer infra release (recommended — keeps infra and app in
lockstep) or pin a specific app version:

```yaml
whispa:imageTag: "0.0.72"
```

Precedence (highest first): `backendImage`/`frontendImage` → `imageTag` → the
version baked into the infra release.

## DNS & SSL

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:hostedZoneId` | (none) | Route 53 hosted zone ID for automatic DNS and certificate provisioning |
| `whispa:autoCertificate` | `false` | Automatically request and validate ACM certificate via Route 53 (requires `hostedZoneId`) |
| `whispa:certificateArn` | (none) | ACM certificate ARN (alternative to auto-provisioning) |
| `whispa:apiDomainName` | (none) | API domain name (e.g., `api.whispa.company.com`) for host-based routing |

## Storage (S3)

S3 bucket is always created with:
- Versioning enabled
- Server-side encryption (AES-256)
- Public access blocked
- HTTPS only: a bucket policy denies any request made over plain HTTP
- CORS allowing `GET`/`PUT`/`POST` from the frontend origin (`whispa:frontendUrl`)
- Lifecycle rules: move to IA after 30 days, Glacier after 90 days, delete noncurrent versions after 30 days

These settings are not currently configurable via Pulumi config.

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:audioReplicaRegion` | (none) | Replicate the audio bucket to a bucket in this region (e.g. `ap-southeast-4`). Must differ from `aws:region`. The replica gets the same settings as above, and objects land in Infrequent Access. Deletes replicate too, so the replica keeps recordings no longer than the source does. Only objects written after you turn this on are copied |

### Bring-your-own bucket

Deployments that don't use the Pulumi stack (e.g. a Coolify/EC2 install with a
hand-created bucket in `S3_AUDIO_BUCKET`) must configure the bucket's CORS
themselves. **In-app audio playback hard-requires it**: the player's `<audio>`
element uses `crossorigin="anonymous"`, so without a CORS rule the browser
rejects the presigned-URL response ("The element has no supported sources")
even though the file itself is fine. Allow at least `GET` from the app origin:

```bash
aws s3api put-bucket-cors --bucket <your-audio-bucket> --cors-configuration '{
  "CORSRules": [
    {
      "AllowedOrigins": ["https://your-whispa-domain.example.com"],
      "AllowedMethods": ["GET", "HEAD"],
      "AllowedHeaders": ["*"],
      "ExposeHeaders": ["Content-Range", "Accept-Ranges", "Content-Length"],
      "MaxAgeSeconds": 3600
    }
  ]
}'
```

Local MinIO (the whispa repo's docker-compose) is not affected — it allows all
origins by default.

## Speech-to-Text Configuration

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:transcriptionProvider` | `elevenlabs` | Provider: `amazon`, `deepgram`, `assemblyai`, or `elevenlabs` |

**Provider details:**
- `amazon` (recommended for AWS): Uses AWS Transcribe via IAM role — no API key needed
- `deepgram`: Requires `whispa:deepgramApiKey`
- `assemblyai`: Requires `whispa:assemblyaiApiKey`
- `elevenlabs`: Requires `whispa:elevenlabsApiKey`

## LLM Configuration

**The common case needs no model config at all.** With the default provider
(`bedrock`), the deployment grants Bedrock IAM permissions automatically and the
backend runs **Whispa's recommended per-analyzer model set** (no API key needed).
New analyzers ship with a recommended model in each release, so you never have to
add config for them. The one thing to do yourself is enable model access once per
AWS account (below).

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:llmProvider` | `bedrock` | LLM provider: `bedrock` (recommended, IAM-only), `azure`, `openrouter`, or `openai`. Determines the default-model behavior and whether Bedrock IAM permissions are granted. |
| `whispa:bedrockRegion` | deploy region (`aws:region`) | Region for Bedrock API calls. Only override if Bedrock model availability requires a different region than your deployment. |
| `whispa:azureOpenAiEndpoint` | — | Azure OpenAI resource endpoint, for example `https://resource.openai.azure.com`. |
| `whispa:azureOpenAiApiKey` | — | Dedicated Azure OpenAI API key. Set with `pulumi config set --secret`. |
| `whispa:azureApiVersion` | `2025-04-01-preview` | Azure OpenAI API version passed to LiteLLM. |

The recommended models are defined in the backend image (so they move with each
release). In AU regions (`ap-southeast-2`/`-4`) that's a cost-optimized open-weight
mix with Claude for the scorecard; other Bedrock regions, where those open-weight
models aren't available, fall back to a region-appropriate Claude Haiku 4.5
inference profile (`apac.`/`eu.`/`us.`).

### Bedrock model access (one-time, per AWS account)

Third-party models sold through AWS Marketplace, including Anthropic's Claude, are
subscribed to on an account's **first** invocation, and that call needs
`aws-marketplace:Subscribe` and `aws-marketplace:ViewSubscriptions`. The ECS task
role deliberately doesn't have them, so until someone subscribes, calls to that
model fail with *Model access is denied ... AWS Marketplace actions*.

Enable every model the recommended set uses, primaries and fallbacks, before you
deploy. In AU regions that is:

| Provider | Models |
|---|---|
| Anthropic | Claude Sonnet 4.6, Claude Haiku 4.5 (through the `au.` inference profiles) |
| Z.AI | GLM-5 |
| MiniMax | MiniMax M2.5 |
| Moonshot AI | Kimi K2.5 |
| DeepSeek | DeepSeek V3.2 |
| Qwen | Qwen3-Next 80B, Qwen3 235B |

Other Bedrock regions use a region-appropriate Claude Haiku 4.5 profile only. A
release can add models, so check the release notes when upgrading.

To enable a model, an AWS admin sends one message to it in the Bedrock console
playground, in `bedrockRegion` (for Claude, through the same inference profile the
backend uses, e.g. `au.`), then waits a few minutes. Anthropic may also ask for a
one-time use-case form on first access.

**How a model you haven't enabled shows up.** The backend calls every configured
model at startup and logs each failure as `LLM preflight failed for <model>: ...`.
From v0.0.146, most analyzers have a fallback model: if one of the pair answers,
the service starts **degraded** (it serves traffic on the model that works,
`/health` reports the LLM check as degraded, and it keeps re-checking the failed
model every few minutes). Coaching is optional, so its model failing also only
degrades. The service stays unready, and the deploy fails, only when a required
analyzer has no working model at all. Earlier releases (v0.0.141–v0.0.145) stay
unready while *any* configured model fails, so an unsubscribed model rolls the
upgrade back.

### Overriding models (advanced)

Pin a specific model (provider prefix required), globally or per analyzer:

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:llmModelDefault` | derived from `llmProvider` + region | Default model for all analyzers |
| `whispa:llmModelActionCards` / `…IdentityVerification` / `…Coaching` / `…Summary` / `…Tagging` / `…Outcome` / `…Client` / `…Classification` / `…Chat` / `…Scorecard` / `…Narrative` / `…Supervisor` | (uses default) | Per-workload overrides |
| `whispa:llmModelSummaryFallback` / `…OutcomeFallback` | provider recommendation or none | Explicit recovery deployments for summary and outcome processing |

**Provider prefixes:**
- `bedrock/` — AWS Bedrock (IAM role, no API key). Example: `bedrock/au.anthropic.claude-haiku-4-5-20251001-v1:0`
- `azure/` — Azure OpenAI (requires endpoint and API key). The suffix is your Azure deployment name, not necessarily the underlying model name. Example: `azure/whispa-gpt-56-luna`
- `openrouter/` — OpenRouter (requires `llmApiKey`). Example: `openrouter/google/gemini-2.5-flash`

Azure deployment names are customer-defined, so `whispa:llmModelDefault` is
required when `whispa:llmProvider` is `azure`. Configure it with:

```bash
pulumi config set whispa:llmProvider azure
pulumi config set whispa:azureOpenAiEndpoint https://YOUR-RESOURCE.openai.azure.com
pulumi config set --secret whispa:azureOpenAiApiKey YOUR_KEY
pulumi config set whispa:llmModelDefault azure/YOUR-DEPLOYMENT
```

**Note:** When `llmProvider` is `bedrock` (the default), the deployment grants
`bedrock:InvokeModel` and `bedrock:InvokeModelWithResponseStream` to the ECS task
role automatically — no API key needed.

## Email Configuration

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:mailFrom` | (required) | Verified SES sender email address |
| `whispa:mailFromName` | `Whispa` | Sender display name |
| `whispa:feedbackEmail` | Same as `mailFrom` | Feedback/support email address |
| `whispa:sesRegion` | deploy region (`aws:region`) | Region for SES sends. SES identities and sandbox status are per region; override only to send through a region where `mailFrom` is already verified and in production. |

## Application URLs

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:frontendUrl` | (required) | Frontend URL with https:// (e.g., `https://whispa.company.com`) |
| `whispa:corsOrigins` | Derived from `frontendUrl` | CORS allowed origins as JSON array |
| `whispa:llmBaseUrl` | (none) | Custom LLM API base URL (defaults to OpenRouter) |

## API Keys & Integrations

| Key | Description | Required |
|-----|-------------|----------|
| `whispa:llmApiKey` | OpenRouter/LLM API key | Only if using OpenRouter (not needed for Bedrock) |
| `whispa:deepgramApiKey` | Deepgram STT API key | If using Deepgram (secret) |
| `whispa:assemblyaiApiKey` | AssemblyAI STT API key | If using AssemblyAI (secret) |
| `whispa:elevenlabsApiKey` | ElevenLabs STT API key | If using ElevenLabs (secret) |
| `whispa:sentryDsn` | Sentry error tracking DSN | No |

## Observability

### Log retention

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:logRetentionDays` | `30` | Days to keep backend and frontend logs. Application logs can contain call and debtor details, so keep them no longer than you need |
| `whispa:flowLogRetentionDays` | `365` | Days to keep VPC flow logs. They record connection metadata only (addresses, ports, bytes), no application data |

Both must be a period CloudWatch Logs accepts: 1, 3, 5, 7, 14, 30, 60, 90, 120, 150, 180, 365, 400, 545, 731, 1096, 1827, 2192, 2557, 2922, 3288 or 3653.

### Langfuse (LLM Observability)

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:langfusePublicKey` | (none) | Langfuse public key |
| `whispa:langfuseSecretKey` | (none) | Langfuse secret key (secret) |
| `whispa:langfuseHost` | (none) | Langfuse host URL (for self-hosted Langfuse, defaults to cloud) |

## Bootstrap Admin User

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:superuserEmail` | (none) | Initial admin email (created during first migration) |
| `whispa:superuserPassword` | (none) | Initial admin password (secret) |

Set these before first deployment to auto-create an admin user.

## Feature Flags

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:showSignupCta` | `false` | Show signup CTA on landing page |

### AWS Connect Integration

Enable Amazon Connect integration for real-time call transcription from your contact center.

**Quick setup — just set your Connect instance ID:**

```bash
pulumi config set whispa:connectInstanceId "your-connect-instance-id"
pulumi up
```

This automatically:
- Adds KVS permissions (kinesisvideo:GetMedia, GetDataEndpoint, ListStreams)
- Adds Connect API permissions (connect:ListUsers, DescribeUser, etc.)
- Adds Transcribe permissions for real-time STT
- Generates an API key for Lambda-to-backend authentication

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:connectInstanceId` | (none) | AWS Connect instance ID — **setting this enables all Connect permissions** |
| `whispa:kvsStreamPrefix` | `whispa-connect` | KVS stream name prefix (must match your Connect instance) |
| `whispa:enableAwsConnect` | Auto | Explicitly enable/disable (auto-enabled when connectInstanceId is set) |
| `whispa:deployConnectLambda` | Same as enableAwsConnect | Deploy the Contact Flow Lambda via Pulumi |
| `whispa:deployEventBridgeConsumer` | Same as enableAwsConnect | Deploy the EventBridge consumer Lambda + rule via Pulumi |

**Note:** The Connect API key for Lambda-to-backend authentication is auto-generated and stored in AWS Secrets Manager. No manual configuration needed.

#### EventBridge Integration (Hybrid Model)

Whispa uses a hybrid architecture for Connect integration:

1. **Contact Flow Lambda** — invoked synchronously from a Contact Flow to start KVS audio capture (`/awsconnect/call-started`)
2. **EventBridge Consumer Lambda** — receives asynchronous contact events via EventBridge for participant state tracking (`/awsconnect/eventbridge`)

When `deployEventBridgeConsumer` is enabled (default when `connectInstanceId` is set), Pulumi creates:
- A Node.js Lambda that forwards Connect events to the Whispa backend
- An EventBridge rule filtered to `Amazon Connect Contact Event` from your specific Connect instance
- IAM permissions and retry policy (2 retries, 5-minute max age)

To disable the EventBridge consumer (e.g., if you manage EventBridge rules externally):

```bash
pulumi config set whispa:deployEventBridgeConsumer false
```

**Finding your Connect Instance ID:**

1. Go to AWS Console > Amazon Connect > Your instance
2. Copy the Instance ID from the ARN: `arn:aws:connect:region:account:instance/<INSTANCE-ID>`

**After updating config**, restart the backend to pick up new IAM permissions:

```bash
aws ecs update-service --cluster whispa-prod --service whispa-prod-backend --force-new-deployment
```

See `infrastructure/aws-connect-lambda/README.md` for Contact Flow setup instructions.

### Inbound UDP Media (Real-Time Call Audio)

Some telephony providers deliver live call audio as an RTP media stream rather
than over HTTP. That traffic cannot arrive through the Application Load
Balancer — an ALB is HTTP-only and cannot forward UDP — so enabling this adds a
Network Load Balancer with UDP listeners in front of the same backend service.

Disabled by default. Enable only if your provider requires it:

```bash
pulumi config set whispa:mediaIngressEnabled true
pulumi config set --path whispa:mediaIngressAllowedCidrs[0] "203.0.113.0/24"
pulumi up
```

| Key | Default | Description |
|-----|---------|-------------|
| `whispa:mediaIngressEnabled` | `false` | Deploy the inbound UDP media path (NLB + listeners + target groups) |
| `whispa:mediaIngressPorts` | `[42010, 42011]` | UDP ports forwarded to the backend task, at most four. One listener and target group per port (ECS permits five per service, and the ALB uses one) |
| `whispa:mediaIngressAllowedCidrs` | (none) | **Required.** Source ranges allowed to send media — your provider's media ranges, or `0.0.0.0/0` to deliberately accept media from anywhere |

After `pulumi up`, the `mediaAdvertiseAddress` stack output holds the static
address the provider must send media to:

```bash
pulumi stack output mediaAdvertiseAddress
```

That address is an Elastic IP, so it survives deploys and can be allowlisted by
the provider. The backend receives it automatically — it is passed to the
container as `TCN_MEDIA_ADVERTISE_ADDRESS`, along with `TCN_MEDIA_RTP_PORTS`.

**Notes**

- The address is deliberately an IP rather than the load balancer's DNS name:
  it is published inside SDP, which carries an IP literal, and providers
  commonly allowlist it.
- A few ports serve any number of concurrent calls. The application shares them
  and distinguishes calls by source address, so this does not need to scale with
  agent count.
- Health checks run over HTTP against `/health` on port 8000, because a UDP
  target group cannot health-check over UDP. They arrive from the load balancer
  rather than from a client, so the task's security group admits them by
  referencing the load balancer's security group; the media ports themselves are
  admitted by CIDR, since UDP target groups always preserve the client address.
- The load balancer is placed in **every** public subnet, each with its own
  Elastic IP, but only the first address is published. The other nodes exist so
  their availability zones are enabled — cross-zone load balancing only reaches
  targets in enabled zones, so a task placed in an unmapped zone would receive
  nothing at all.
- Enabling this without `mediaIngressAllowedCidrs` is rejected at preview time
  rather than silently opening the ports to the internet.
- Replacing a task (any deploy) interrupts media for calls in flight.

## Environment Variables

These environment variables are automatically set from Pulumi configuration in the ECS task definitions. You should not need to set these manually.

### Backend Environment Variables

| Variable | Source | Description |
|----------|--------|-------------|
| `DB_HOST` | RDS endpoint | Database host |
| `DB_PORT` | RDS port | Database port |
| `DB_NAME` | `whispa:dbName` | Database name |
| `DB_USER` | `whispa:dbUsername` | Database username |
| `DB_PASSWORD` | Secrets Manager | Database password (auto-generated) |
| `FRONTEND_URL` | `whispa:frontendUrl` | Frontend URL for CORS |
| `CORS_ORIGINS` | `whispa:corsOrigins` | Allowed CORS origins (JSON array) |
| `LLM_API_KEY` | Secrets Manager | OpenRouter/OpenAI API key (if configured) |
| `LLM_BASE_URL` | `whispa:llmBaseUrl` | Custom LLM API base URL |
| `AZURE_OPENAI_API_KEY` | Secrets Manager | Dedicated Azure OpenAI API key (if configured) |
| `AZURE_OPENAI_ENDPOINT` | `whispa:azureOpenAiEndpoint` | Azure OpenAI resource endpoint |
| `AZURE_API_VERSION` | `whispa:azureApiVersion` | Azure API version passed to LiteLLM |
| `LLM_MODEL_DEFAULT` | `whispa:llmModelDefault` | Default LLM model identifier |
| `LLM_MODEL_ACTION_CARDS` | `whispa:llmModelActionCards` | Model for action cards analyzer |
| `LLM_MODEL_IDENTITY_VERIFICATION` | `whispa:llmModelIdentityVerification` | Model for identity verification |
| `LLM_MODEL_COACHING` | `whispa:llmModelCoaching` | Model for coaching feedback |
| `LLM_MODEL_SUMMARY` | `whispa:llmModelSummary` | Model for summary generation |
| `LLM_MODEL_SUMMARY_FALLBACK` | `whispa:llmModelSummaryFallback` | Summary recovery model |
| `LLM_MODEL_TAGGING` | `whispa:llmModelTagging` | Model for scenario-linked call tagging |
| `LLM_MODEL_OUTCOME` | `whispa:llmModelOutcome` | Model for commitment outcome extraction |
| `LLM_MODEL_OUTCOME_FALLBACK` | `whispa:llmModelOutcomeFallback` | Outcome recovery model |
| `LLM_MODEL_CLIENT` | `whispa:llmModelClient` | Model for client classification |
| `LLM_MODEL_CLASSIFICATION` | `whispa:llmModelClassification` | Model for call classification |
| `LLM_MODEL_CHAT` | `whispa:llmModelChat` | Model for in-call chat |
| `LLM_MODEL_SCORECARD` | `whispa:llmModelScorecard` | Model for QA scorecards |
| `LLM_MODEL_NARRATIVE` | `whispa:llmModelNarrative` | Model for QA insights narratives |
| `LLM_MODEL_SUPERVISOR` | `whispa:llmModelSupervisor` | Model for AI caller supervisor escalation |
| `AWS_BEDROCK_REGION` | `whispa:bedrockRegion` | AWS region for Bedrock API calls |
| `AWS_TRANSCRIBE_REGION` | `aws:region` | AWS Transcribe region |
| `AWS_CONNECT_REGION` | `aws:region` | AWS Connect region |
| `DEEPGRAM_API_KEY` | Secrets Manager | Deepgram API key (if configured) |
| `ASSEMBLYAI_API_KEY` | Secrets Manager | AssemblyAI API key (if configured) |
| `ELEVENLABS_API_KEY` | Secrets Manager | ElevenLabs API key (if configured) |
| `S3_AUDIO_BUCKET` | S3 bucket name | Audio file storage bucket |
| `S3_AUDIO_REGION` | `aws:region` | S3 bucket region |
| `AWS_SES_REGION` | `whispa:sesRegion` | SES email region |
| `MAIL_FROM` | `whispa:mailFrom` | Sender email address |
| `MAIL_FROM_NAME` | `whispa:mailFromName` | Sender display name |
| `FEEDBACK_EMAIL` | `whispa:feedbackEmail` | Feedback email address |
| `TELEPHONY_TRANSCRIPTION_PROVIDER` | `whispa:transcriptionProvider` | STT provider |
| `SHOW_SIGNUP_CTA` | `whispa:showSignupCta` | Show signup CTA flag |
| `SENTRY_DSN` | `whispa:sentryDsn` | Sentry DSN for error tracking |
| `SENTRY_ENVIRONMENT` | `whispa:environment` | Sentry environment name |
| `LANGFUSE_PUBLIC_KEY` | `whispa:langfusePublicKey` | Langfuse public key |
| `LANGFUSE_SECRET_KEY` | Secrets Manager | Langfuse secret key (if configured) |
| `LANGFUSE_HOST` | `whispa:langfuseHost` | Langfuse host URL |
| `CONNECT_API_KEY` | Secrets Manager | Lambda-to-backend auth key (auto-generated) |
| `SUPERUSER_EMAIL` | `whispa:superuserEmail` | Bootstrap admin email |
| `SUPERUSER_PASSWORD` | Secrets Manager | Bootstrap admin password (if configured) |
| `ACCESS_SECRET_KEY` | Secrets Manager | JWT access token signing key (auto-generated) |
| `RESET_PASSWORD_SECRET_KEY` | Secrets Manager | Password reset token key (auto-generated) |
| `VERIFICATION_SECRET_KEY` | Secrets Manager | Email verification token key (auto-generated) |
| `REFRESH_SECRET_KEY` | Secrets Manager | JWT refresh token key (auto-generated) |

### Frontend Environment Variables

| Variable | Source | Description |
|----------|--------|-------------|
| `NEXT_PUBLIC_API_BASE_URL` | Derived from `whispa:apiDomainName` or `whispa:domainName` | Backend API URL |

## Example Configurations

### Minimal Production (Bedrock)

```yaml
config:
  aws:region: ap-southeast-2
  whispa:domainName: whispa.company.com
  whispa:frontendUrl: https://whispa.company.com
  whispa:mailFrom: noreply@company.com
  whispa:hostedZoneId: Z1234567890ABC
  whispa:autoCertificate: true
  whispa:transcriptionProvider: amazon
  whispa:bedrockRegion: ap-southeast-2
  whispa:llmModelDefault: bedrock/anthropic.claude-3-5-sonnet-20241022-v2:0
  whispa:superuserEmail: admin@company.com
  whispa:superuserPassword:
    secure: v1:xxx...
```

### High Availability Production

```yaml
config:
  aws:region: us-east-1
  whispa:environment: prod
  whispa:domainName: whispa.company.com
  whispa:frontendUrl: https://whispa.company.com
  whispa:mailFrom: noreply@company.com
  whispa:hostedZoneId: Z1234567890ABC
  whispa:transcriptionProvider: amazon
  whispa:bedrockRegion: us-east-1
  whispa:llmModelDefault: bedrock/anthropic.claude-3-5-sonnet-20241022-v2:0

  # Multi-AZ database
  whispa:dbInstanceClass: db.t3.medium
  whispa:dbMultiAz: "true"
  whispa:dbBackupRetentionDays: "30"

  # Scaled compute
  whispa:backendCpu: "1024"
  whispa:backendMemory: "2048"
  whispa:desiredCount: "2"

  # Observability
  whispa:sentryDsn: https://xxx@sentry.io/xxx
```

### With AWS Connect

```yaml
config:
  aws:region: ap-southeast-2
  whispa:resourcePrefix: acme-prod
  whispa:domainName: whispa.acme.com
  whispa:frontendUrl: https://whispa.acme.com
  whispa:mailFrom: noreply@acme.com
  whispa:bedrockRegion: ap-southeast-2
  whispa:llmModelDefault: bedrock/anthropic.claude-3-5-sonnet-20241022-v2:0

  # AWS Connect integration
  whispa:connectInstanceId: "a1b2c3d4-5678-90ab-cdef-EXAMPLE11111"
  whispa:kvsStreamPrefix: "acme-connect"
```

## Setting Secrets

Use Pulumi's secret management for sensitive values:

```bash
# Set a secret
pulumi config set --secret whispa:llmApiKey "sk-or-xxx..."

# View config (secrets are encrypted)
pulumi config

# Get a specific value
pulumi config get whispa:domainName
```

## Updating Configuration

To update configuration after deployment:

```bash
# Change a value
pulumi config set whispa:desiredCount 2

# Apply the change
pulumi up
```

Some changes require resource replacement (e.g., changing VPC CIDR). Pulumi will warn you about these.
