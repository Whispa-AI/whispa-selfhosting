#!/usr/bin/env bash
#
# setup-github-oidc.sh — one-time IAM setup so the Deploy Whispa GitHub Action can
# assume an AWS role via OIDC (no long-lived AWS keys stored in GitHub).
#
# What it creates:
#   1. An IAM OIDC provider for token.actions.githubusercontent.com (idempotent —
#      skipped if it already exists).
#   2. An IAM role the workflow assumes, with its trust policy bound to explicit
#      GitHub Environments in *your* GitHub repo (never arbitrary branches/PRs).
#
# By default, the role is granted AdministratorAccess because Pulumi touches
# ECS, RDS, Lambda, Secrets Manager, ALB, VPC, Route53, ACM, IAM, CloudWatch,
# KMS, SES, EventBridge, and S3. Pass POLICY_ARN to attach a scoped
# least-privilege policy instead once your environments are stable.
#
# Usage (run with AWS credentials for the TARGET account, e.g. an admin/SSO session):
#   GH_REPO="your-org/your-private-deploy-repo" ./scripts/setup-github-oidc.sh
#
# Optional overrides:
#   GH_ENVIRONMENTS       (default: dev,test) — comma-separated GitHub Environment names
#   ROLE_NAME             (default: whispa-pulumi-deploy)
#   AWS_REGION            (default: ap-southeast-2) — only used in the printed hints
#   MAX_SESSION_DURATION  (default: 3600) — seconds (3600..43200)
#   POLICY_ARN            (default: arn:aws:iam::aws:policy/AdministratorAccess)
#
set -euo pipefail

GH_REPO="${GH_REPO:?set GH_REPO to your GitHub repo, e.g. your-org/whispa-deploy}"
GH_ENVIRONMENTS="${GH_ENVIRONMENTS:-dev,test}"
ROLE_NAME="${ROLE_NAME:-whispa-pulumi-deploy}"
AWS_REGION="${AWS_REGION:-ap-southeast-2}"
MAX_SESSION_DURATION="${MAX_SESSION_DURATION:-3600}"
POLICY_ARN="${POLICY_ARN:-arn:aws:iam::aws:policy/AdministratorAccess}"

if [[ ! "$GH_REPO" =~ ^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$ ]]; then
  echo "Error: GH_REPO must be in 'owner/repo' format (got: $GH_REPO)" >&2
  exit 1
fi

if ! [[ "$MAX_SESSION_DURATION" =~ ^[0-9]+$ ]] || (( MAX_SESSION_DURATION < 3600 || MAX_SESSION_DURATION > 43200 )); then
  echo "Error: MAX_SESSION_DURATION must be an integer between 3600 and 43200 (got: $MAX_SESSION_DURATION)" >&2
  exit 1
fi

if ! command -v jq >/dev/null 2>&1; then
  echo "Error: jq is required to construct the IAM trust policy safely." >&2
  exit 1
fi

# Build exact environment subject claims: repo:<owner>/<repo>:environment:<env>
IFS=',' read -r -a RAW_ENVS <<< "$GH_ENVIRONMENTS"
SUB_CLAIMS=()
for raw_env in "${RAW_ENVS[@]}"; do
  env_name="${raw_env//[[:space:]]/}"
  if [ -z "$env_name" ]; then
    continue
  fi
  if [[ ! "$env_name" =~ ^[A-Za-z0-9._-]+$ ]]; then
    echo "Error: invalid GitHub Environment name '$env_name' in GH_ENVIRONMENTS" >&2
    exit 1
  fi
  SUB_CLAIMS+=("repo:${GH_REPO}:environment:${env_name}")
done

if [ "${#SUB_CLAIMS[@]}" -eq 0 ]; then
  echo "Error: GH_ENVIRONMENTS must contain at least one environment name" >&2
  exit 1
fi

ACCOUNT_ID="$(aws sts get-caller-identity --query Account --output text)"
OIDC_HOST="token.actions.githubusercontent.com"
OIDC_PROVIDER_ARN="arn:aws:iam::${ACCOUNT_ID}:oidc-provider/${OIDC_HOST}"

echo "==> AWS account:  ${ACCOUNT_ID}"
echo "==> GitHub repo:  ${GH_REPO}"
echo "==> Environments: ${GH_ENVIRONMENTS}"
echo "==> Role name:    ${ROLE_NAME}"
echo "==> Max session:  ${MAX_SESSION_DURATION}s"
echo

# 1. Ensure the GitHub OIDC provider exists (one per account).
if aws iam get-open-id-connect-provider --open-id-connect-provider-arn "$OIDC_PROVIDER_ARN" >/dev/null 2>&1; then
  echo "OIDC provider already exists, skipping."
else
  echo "Creating OIDC provider for ${OIDC_HOST}..."
  # Thumbprint is not validated by AWS for this provider, but the API requires one.
  aws iam create-open-id-connect-provider \
    --url "https://${OIDC_HOST}" \
    --client-id-list "sts.amazonaws.com" \
    --thumbprint-list "ffffffffffffffffffffffffffffffffffffffff" \
    >/dev/null
  echo "Created OIDC provider."
fi

# 2. Trust policy: only jobs targeting the named GitHub Environments in THIS repo
#    may assume the role (prevents unreviewed branches/PRs from assuming AWS access).
TRUST_POLICY_DOC="$(
  printf '%s\n' "${SUB_CLAIMS[@]}" | jq -Rs \
    --arg provider "$OIDC_PROVIDER_ARN" \
    --arg host "$OIDC_HOST" \
    'split("\n") | map(select(length > 0)) | {
      Version: "2012-10-17",
      Statement: [{
        Effect: "Allow",
        Principal: { Federated: $provider },
        Action: "sts:AssumeRoleWithWebIdentity",
        Condition: {
          StringEquals: {
            ($host + ":aud"): "sts.amazonaws.com",
            ($host + ":sub"): .
          }
        }
      }]
    }'
)"

if aws iam get-role --role-name "$ROLE_NAME" >/dev/null 2>&1; then
  echo "Role ${ROLE_NAME} already exists — updating its trust policy and session duration."
  aws iam update-assume-role-policy \
    --role-name "$ROLE_NAME" \
    --policy-document "$TRUST_POLICY_DOC"
  aws iam update-role \
    --role-name "$ROLE_NAME" \
    --max-session-duration "$MAX_SESSION_DURATION" \
    >/dev/null
else
  echo "Creating role ${ROLE_NAME}..."
  aws iam create-role \
    --role-name "$ROLE_NAME" \
    --description "Pulumi deploy role for ${GH_REPO} (GitHub Actions OIDC)" \
    --assume-role-policy-document "$TRUST_POLICY_DOC" \
    --max-session-duration "$MAX_SESSION_DURATION" \
    --tags Key=purpose,Value=pulumi-deploy Key=repo,Value="${GH_REPO}" \
    >/dev/null
  aws iam attach-role-policy \
    --role-name "$ROLE_NAME" \
    --policy-arn "$POLICY_ARN"
  echo "Created role and attached ${POLICY_ARN}."
  if [ "$POLICY_ARN" = "arn:aws:iam::aws:policy/AdministratorAccess" ]; then
    echo "Note: consider replacing AdministratorAccess with a scoped least-privilege policy once deploys are stable."
  fi
fi

ROLE_ARN="arn:aws:iam::${ACCOUNT_ID}:role/${ROLE_NAME}"

echo
echo "================================================================"
echo "Done. Next steps in ${GH_REPO}:"
echo
echo "1. Create GitHub Environments (${GH_ENVIRONMENTS}) under"
echo "   Settings -> Environments (add required reviewers for production)."
echo
echo "2. Set these GitHub repository variables under"
echo "   Settings -> Secrets and variables -> Actions -> Variables:"
echo
echo "  PULUMI_DEPLOY_ROLE_ARN = ${ROLE_ARN}"
echo "  AWS_REGION             = ${AWS_REGION}"
echo "  PULUMI_BACKEND_URL     = s3://<your-pulumi-state-bucket>"
echo
echo "If you store Pulumi secrets with a passphrase instead of AWS KMS, also add a"
echo "repository SECRET named PULUMI_CONFIG_PASSPHRASE (KMS needs no extra secret)."
echo "================================================================"
