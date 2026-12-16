#!/usr/bin/env bash
# Deploy the Whispa AWS Connect Lambda
#
# Prerequisites:
#   - AWS CLI configured with appropriate permissions
#   - jq and zip installed
#   - Lambda execution role created (or let this script create one)
#
# Usage (recommended: pass Secrets Manager ARN via env var, not plaintext CLI arg):
#   CONNECT_API_KEY_SECRET_ARN="arn:aws:secretsmanager:..." \
#     ./deploy.sh <WHISPA_API_URL> [AWS_REGION] [FUNCTION_NAME]
#
# Or if passing a direct key (discouraged — prefer Secrets Manager):
#   WHISPA_API_KEY="..." ./deploy.sh <WHISPA_API_URL> [AWS_REGION] [FUNCTION_NAME]
#
# After deployment, grant AWS Connect permission to invoke this Lambda:
#   aws lambda add-permission \
#     --function-name whispa-connect \
#     --statement-id AllowConnect \
#     --action lambda:InvokeFunction \
#     --principal connect.amazonaws.com \
#     --source-account YOUR_AWS_ACCOUNT_ID

set -euo pipefail

if ! command -v jq >/dev/null 2>&1; then
    echo "Error: jq is required." >&2
    exit 1
fi

WHISPA_API_URL="${1:?Usage: CONNECT_API_KEY_SECRET_ARN=<arn> ./deploy.sh <WHISPA_API_URL> [AWS_REGION] [FUNCTION_NAME]}"
AWS_REGION="${2:-ap-southeast-2}"
FUNCTION_NAME="${3:-whispa-connect}"
CONNECT_API_KEY_SECRET_ARN="${CONNECT_API_KEY_SECRET_ARN:-}"
WHISPA_API_KEY="${WHISPA_API_KEY:-}"
ROLE_NAME="${FUNCTION_NAME}-role"

if [[ ! "$WHISPA_API_URL" =~ ^https:// ]]; then
    echo "Error: WHISPA_API_URL must start with https://" >&2
    exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
TEMP_DIR="$(mktemp -d)"
trap 'rm -rf "${TEMP_DIR}"' EXIT
ZIP_FILE="${TEMP_DIR}/lambda.zip"

echo "=== Whispa AWS Connect Lambda Deployment ==="
echo "Region: ${AWS_REGION}"
echo "Function: ${FUNCTION_NAME}"
echo "Whispa URL: ${WHISPA_API_URL}"
echo ""

ACCOUNT_ID="$(aws sts get-caller-identity --query Account --output text)"

# Check if role exists, create if not
echo "Checking IAM role..."
if ! aws iam get-role --role-name "${ROLE_NAME}" --region "${AWS_REGION}" >/dev/null 2>&1; then
    echo "Creating IAM role ${ROLE_NAME}..."
    TRUST_POLICY="$(jq -nc --arg account "$ACCOUNT_ID" '{
      Version: "2012-10-17",
      Statement: [{
        Effect: "Allow",
        Principal: { Service: "lambda.amazonaws.com" },
        Action: "sts:AssumeRole",
        Condition: { StringEquals: { "aws:SourceAccount": $account } }
      }]
    }')"
    aws iam create-role \
        --role-name "${ROLE_NAME}" \
        --assume-role-policy-document "${TRUST_POLICY}" \
        --region "${AWS_REGION}" >/dev/null

    aws iam attach-role-policy \
        --role-name "${ROLE_NAME}" \
        --policy-arn "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole" \
        --region "${AWS_REGION}"

    echo "Waiting for role to propagate..."
    sleep 10
fi

if [ -n "${CONNECT_API_KEY_SECRET_ARN}" ]; then
    SECRET_POLICY="$(jq -nc --arg arn "${CONNECT_API_KEY_SECRET_ARN}" '{
      Version: "2012-10-17",
      Statement: [{
        Sid: "ReadConnectApiKey",
        Effect: "Allow",
        Action: ["secretsmanager:GetSecretValue"],
        Resource: $arn
      }]
    }')"
    aws iam put-role-policy \
        --role-name "${ROLE_NAME}" \
        --policy-name "ReadConnectApiKey" \
        --policy-document "${SECRET_POLICY}" \
        --region "${AWS_REGION}"
fi

ROLE_ARN="$(aws iam get-role --role-name "${ROLE_NAME}" --query 'Role.Arn' --output text)"
echo "Using role: ${ROLE_ARN}"

# Create deployment package
echo ""
echo "Creating deployment package..."
cp "${SCRIPT_DIR}/lambda_function.py" "${TEMP_DIR}/"
(cd "${TEMP_DIR}" && zip -j "${ZIP_FILE}" lambda_function.py)
echo "Package created: ${ZIP_FILE}"

# Build environment variables JSON safely via jq
ENV_PAYLOAD="$(jq -nc \
    --arg url "${WHISPA_API_URL}" \
    --arg secret_arn "${CONNECT_API_KEY_SECRET_ARN}" \
    --arg api_key "${WHISPA_API_KEY}" \
    '{
      Variables: (
        { WHISPA_API_URL: $url }
        + (if $secret_arn != "" then { CONNECT_API_KEY_SECRET_ARN: $secret_arn } else {} end)
        + (if $secret_arn == "" and $api_key != "" then { WHISPA_API_KEY: $api_key } else {} end)
      )
    }')"

echo ""
if aws lambda get-function --function-name "${FUNCTION_NAME}" --region "${AWS_REGION}" >/dev/null 2>&1; then
    echo "Updating existing Lambda function..."
    aws lambda update-function-code \
        --function-name "${FUNCTION_NAME}" \
        --zip-file "fileb://${ZIP_FILE}" \
        --region "${AWS_REGION}" >/dev/null

    aws lambda wait function-updated \
        --function-name "${FUNCTION_NAME}" \
        --region "${AWS_REGION}"

    aws lambda update-function-configuration \
        --function-name "${FUNCTION_NAME}" \
        --environment "${ENV_PAYLOAD}" \
        --region "${AWS_REGION}" >/dev/null
else
    echo "Creating new Lambda function..."
    aws lambda create-function \
        --function-name "${FUNCTION_NAME}" \
        --runtime python3.12 \
        --handler lambda_function.lambda_handler \
        --role "${ROLE_ARN}" \
        --zip-file "fileb://${ZIP_FILE}" \
        --timeout 30 \
        --memory-size 128 \
        --environment "${ENV_PAYLOAD}" \
        --region "${AWS_REGION}" >/dev/null
fi

FUNCTION_ARN="$(aws lambda get-function --function-name "${FUNCTION_NAME}" --region "${AWS_REGION}" --query 'Configuration.FunctionArn' --output text)"

echo ""
echo "=== Deployment Complete ==="
echo ""
echo "Lambda ARN: ${FUNCTION_ARN}"
echo ""
echo "Next steps:"
echo "1. Grant AWS Connect permission to invoke this Lambda:"
echo ""
echo "   aws lambda add-permission \\"
echo "     --function-name ${FUNCTION_NAME} \\"
echo "     --statement-id AllowConnect \\"
echo "     --action lambda:InvokeFunction \\"
echo "     --principal connect.amazonaws.com \\"
echo "     --source-account ${ACCOUNT_ID} \\"
echo "     --region ${AWS_REGION}"
echo ""
echo "2. In AWS Connect Contact Flow:"
echo "   - Add 'Start media streaming' block FIRST"
echo "   - Add 'Invoke AWS Lambda function' block and select ${FUNCTION_NAME}"
echo "   - Continue with queue/transfer"
echo ""
