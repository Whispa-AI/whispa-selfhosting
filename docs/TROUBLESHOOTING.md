# Troubleshooting Guide

Common issues and their solutions when deploying and running Whispa.

## Deployment Issues

### Certificate Validation Pending

**Symptom**: Deployment hangs at certificate creation, or certificate shows "Pending validation"

**Cause**: DNS validation records not created or not propagated

**Solution**:
1. Check Pulumi output for required CNAME records
2. Add records to your DNS provider
3. Wait up to 30 minutes for propagation
4. Verify records: `dig _acme-challenge.yourdomain.com CNAME`

If using Route 53 with `hostedZoneId`, this should be automatic.

### Deploy Fails: Rollout Did Not Complete

**Symptom**: `pulumi up` fails on a `*-backend-rollout` or `*-frontend-rollout`
resource with `rollout of <task-definition> did not complete` or `... failed`.

The new tasks never became healthy and ECS rolled the service back to the previous
version (deployment circuit breaker). Pulumi fails on purpose: the service update
itself succeeded, so without this check the rollback would go unnoticed. The
frontend is only updated after the backend rolls out, so a failed backend leaves
both on the previous release.

Migrations run before the health check, so the database may already be on the new
schema while the previous backend serves it. Fix the cause and redeploy promptly.

1. Find why the new tasks were stopped: the error lists recent service events;
   the stopped tasks' logs have the detail (see [ECS Tasks Failing to Start](#ecs-tasks-failing-to-start)).
   A common cause is the backend's LLM preflight: `/health` stays unhealthy while
   an analyzer has no working model (on v0.0.141–v0.0.145, while *any* configured
   model fails), e.g. a Bedrock model the account has not enabled
   (`LLM preflight failed for ...`, AWS Marketplace access denied). Enable the
   model in the Bedrock console (see
   [Bedrock model access](CONFIGURATION.md#bedrock-model-access-one-time-per-aws-account)),
   or point that workload at a model you have.
2. Redeploy with `pulumi up --refresh`. Without `--refresh`, Pulumi still believes
   the new task definition is live and the rollout check keeps failing.

Do **not** use ECS "Force new deployment" to retry: after a rollback the service
points at the previous task definition, so it redeploys the old version.

### ECS Tasks Failing to Start

**Symptom**: `pulumi up` fails on a rollout check, or tasks show 0/1 running

**Check task status**:
```bash
aws ecs describe-tasks \
  --cluster whispa-prod \
  --tasks $(aws ecs list-tasks --cluster whispa-prod --query 'taskArns[0]' --output text)
```

**Check logs**:
```bash
aws logs tail /ecs/whispa-prod-backend --follow
```

**Common causes**:

1. **Image pull failure**
   - Check if image exists and tag is correct
   - Verify ECS task role has ECR/GHCR access

2. **Missing environment variables**
   - Check Secrets Manager has all required secrets
   - Verify task definition references correct secrets

3. **Database connection failure**
   - Check security group allows ECS → RDS connection
   - Verify database credentials in Secrets Manager

4. **Health check failure**
   - Application might be slow to start
   - Increase health check grace period

### Database Connection Errors

**Symptom**: Backend logs show "connection refused" or timeout errors

**Solutions**:

1. **Check security groups**:
   ```bash
   # Verify RDS security group allows inbound from ECS security group
   aws ec2 describe-security-groups --group-ids sg-xxx
   ```

2. **Verify credentials**:
   ```bash
   # Check secret exists
   aws secretsmanager get-secret-value --secret-id whispa-prod-db-credentials
   ```

3. **Test connectivity** (from bastion or SSM):
   ```bash
   psql -h <rds-endpoint> -U whispa -d whispa
   ```

### Secrets Already Scheduled for Deletion

**Symptom**: `pulumi up` fails with "secret is already scheduled for deletion"

**Cause**: Previous deployment attempt created secrets that were deleted but are in the 30-day recovery window

**Solution**: Force delete the secrets immediately:

```bash
aws secretsmanager delete-secret \
  --secret-id whispa/prod/app-secrets \
  --force-delete-without-recovery \
  --region ap-southeast-2

aws secretsmanager delete-secret \
  --secret-id whispa/prod/api-keys \
  --force-delete-without-recovery \
  --region ap-southeast-2

aws secretsmanager delete-secret \
  --secret-id whispa/prod/database-password \
  --force-delete-without-recovery \
  --region ap-southeast-2
```

Then run `pulumi up` again.

### NAT Gateway Errors

**Symptom**: Tasks can't reach external APIs (OpenRouter, Deepgram)

**Cause**: NAT Gateway not created or misconfigured

**Solution**:
```bash
# Verify NAT Gateway exists
aws ec2 describe-nat-gateways --filter "Name=state,Values=available"

# Check route table has 0.0.0.0/0 → NAT Gateway
aws ec2 describe-route-tables --filters "Name=vpc-id,Values=vpc-xxx"
```

## Runtime Issues

### CSRF Token Errors

**Symptom**: "CSRF token invalid" or "CSRF token missing" errors when making API calls

**Common causes**:

1. **Multiple browser tabs open**
   - One tab gets a new CSRF token, other tabs have stale cached tokens
   - **Fix**: Refresh the affected tab, or run in browser console:
     ```javascript
     localStorage.removeItem('whispa.csrf_token');
     location.reload();
     ```

2. **Cookie not being set**
   - Check browser DevTools → Application → Cookies for `csrf_token`
   - Ensure your domain is using HTTPS (required for secure cookies)

3. **Cross-origin issues**
   - If frontend and API are on different domains, cookies may not be shared
   - Ensure CORS is configured correctly

### LLM API Errors

**Symptom**: Call analysis fails, logs show OpenRouter/LLM errors

**Check**:
1. API key is valid and has credits
2. Model name is correct
3. Rate limits not exceeded

```bash
# Test API key
curl https://openrouter.ai/api/v1/models \
  -H "Authorization: Bearer $OPENROUTER_API_KEY"
```

### AWS Connect Permission Errors

**Symptom**: "AccessDeniedException: User is not authorized to perform: connect:ListUsers" or missing KVS permissions

**Cause**: AWS Connect integration not enabled or ECS task not restarted after config change

**Solution**:

1. **Set Connect instance ID** (this auto-enables all Connect permissions):
   ```bash
   pulumi config set whispa:connectInstanceId "your-connect-instance-id"
   pulumi up
   ```

2. **Restart the backend** to pick up new IAM permissions:
   ```bash
   aws ecs update-service \
     --cluster whispa-prod \
     --service whispa-prod-backend \
     --force-new-deployment \
     --region ap-southeast-2
   ```

3. **Verify IAM policies** were created:
   ```bash
   aws iam list-role-policies --role-name whispa-prod-ecs-task
   ```

   You should see `iam-task-connect` and `iam-task-kvs` in the list.

### Speech-to-Text Issues

**Symptom**: Transcription not working or empty

**For Deepgram**:
```bash
# Check API key
curl -X POST 'https://api.deepgram.com/v1/listen' \
  -H "Authorization: Token $DEEPGRAM_API_KEY" \
  -H "Content-Type: audio/wav" \
  --data-binary @test.wav
```

**For ElevenLabs**:
- Verify API key in Secrets Manager
- Check usage limits

### Call Recording Won't Play (Download Works)

**Symptom**: The in-app audio player fails with
`NotSupportedError: The element has no supported sources`, but the Download
button still produces a valid WAV.

**Cause**: The audio bucket has no CORS configuration. The player's `<audio>`
element uses `crossorigin="anonymous"`, so the browser requires CORS headers
on the presigned-URL response and silently discards it without them. Download
still works because it falls back to a top-level navigation, which doesn't
need CORS.

**Check**:
```bash
aws s3api get-bucket-cors --bucket <your-audio-bucket>
# NoSuchCORSConfiguration → this is your problem
```

**Fix**: Add a CORS rule allowing `GET` from the app origin — see
[CONFIGURATION.md → Storage (S3) → Bring-your-own bucket](CONFIGURATION.md#bring-your-own-bucket).
Pulumi-managed stacks configure this automatically from `whispa:frontendUrl`;
if playback fails there, verify `frontendUrl` matches the origin the app is
actually served from.

### Slow Performance

**Symptoms**: High latency, timeouts

**Solutions**:

1. **Scale up compute**:
   ```bash
   pulumi config set whispa:backendCpu 1024
   pulumi config set whispa:backendMemory 2048
   pulumi up
   ```

2. **Add more tasks**:
   ```bash
   pulumi config set whispa:desiredCount 2
   pulumi up
   ```

3. **Check database**:
   - Review slow query logs
   - Consider larger RDS instance

### Out of Memory

**Symptom**: Tasks killed with OOMKilled

**Solution**: Increase memory allocation:
```bash
pulumi config set whispa:backendMemory 2048
pulumi up
```

## Logging & Debugging

### View Container Logs

```bash
# Recent logs
aws logs tail /ecs/whispa-prod-backend

# Follow logs
aws logs tail /ecs/whispa-prod-backend --follow

# Specific time range
aws logs filter-log-events \
  --log-group-name /ecs/whispa-prod-backend \
  --start-time $(date -d '1 hour ago' +%s000)
```

### Connect to Container

```bash
# Enable ECS Exec (if not already)
aws ecs update-service \
  --cluster whispa-prod \
  --service whispa-prod-backend \
  --enable-execute-command

# Connect
aws ecs execute-command \
  --cluster whispa-prod \
  --task <task-id> \
  --container backend \
  --interactive \
  --command "/bin/bash"
```

### Database Queries

```bash
# Connect to database
aws ecs execute-command \
  --cluster whispa-prod \
  --task <task-id> \
  --container backend \
  --interactive \
  --command "python -c \"from src.core.database import engine; print(engine.url)\""
```

## Common Error Messages

### "No container instances to place task"

**Cause**: Using EC2 launch type instead of Fargate, or no available capacity

**Solution**: Ensure task definition uses `FARGATE` launch type

### "ResourceInitializationError: unable to pull secrets"

**Cause**: ECS task role doesn't have permission to read secrets

**Solution**: Check IAM role attached to task has `secretsmanager:GetSecretValue` permission

### "CannotPullContainerError"

**Cause**: Can't pull image from registry

**Solutions**:

1. **Verify image exists**:
   ```bash
   docker pull ghcr.io/whispa-ai/whispa-backend:latest
   ```

2. **Check if images are public**: Go to https://github.com/orgs/Whispa-AI/packages and ensure packages have public visibility

3. **Build and push your own images** (if needed):
   ```bash
   # Login to GHCR
   echo $GITHUB_TOKEN | docker login ghcr.io -u USERNAME --password-stdin

   # Build for linux/amd64 (required for ECS Fargate)
   docker build --platform linux/amd64 -t ghcr.io/your-org/whispa-backend:latest ./backend
   docker build --platform linux/amd64 -t ghcr.io/your-org/whispa-frontend:latest ./frontend

   # Push
   docker push ghcr.io/your-org/whispa-backend:latest
   docker push ghcr.io/your-org/whispa-frontend:latest

   # Update Pulumi config
   pulumi config set whispa:backendImage "ghcr.io/your-org/whispa-backend:latest"
   pulumi config set whispa:frontendImage "ghcr.io/your-org/whispa-frontend:latest"
   pulumi up
   ```

4. **Ensure NAT gateway allows outbound traffic** to ghcr.io

### "Connection timed out" to external APIs

**Cause**: No outbound internet access

**Solutions**:
1. Verify NAT Gateway is running
2. Check route tables have 0.0.0.0/0 route to NAT
3. Verify security group allows outbound traffic

## Getting Help

If you can't resolve an issue:

> **Security & Privacy Warning:** Never attach raw `pulumi stack export` output or unredacted application logs to a public GitHub issue. Pulumi state and service logs may contain sensitive configuration, ARNs, hostnames, or customer/call data. Always strip secrets, account IDs, and PII before sharing diagnostics, or send redacted diagnostics privately to support.

1. **Collect diagnostic information** (for private support review — redact before sharing):
   ```bash
   # Get recent logs (review and redact any sensitive entries before sharing)
   aws logs tail /ecs/whispa-prod-backend --since 1h > backend-logs.txt

   # Get service status
   aws ecs describe-services --cluster whispa-prod --services whispa-prod-backend > service-status.json
   ```

2. **Open an issue** (without secrets or customer data): [GitHub Issues](https://github.com/Whispa-AI/whispa-selfhosting/issues)

3. **Contact support**: support@whispa.ai
