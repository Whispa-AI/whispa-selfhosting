"""AWS Connect Contact Flow Lambda for Whispa Integration.

This Lambda is invoked from an AWS Connect Contact Flow when a call starts.
It extracts call metadata and forwards it to the Whispa backend to start
audio capture and transcription.

Environment Variables:
    WHISPA_API_URL: Base URL for the Whispa backend (required)
    CONNECT_API_KEY_SECRET_ARN: Secrets Manager ARN holding the Connect API key (recommended)
    WHISPA_API_KEY: Legacy direct API key fallback (prefer CONNECT_API_KEY_SECRET_ARN)

Contact Flow Setup:
    1. Add "Start media streaming" block FIRST
    2. Add "Invoke AWS Lambda function" block (select this Lambda)
    3. Continue with queue/transfer
"""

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
                print(
                    f"Whispa call-started response: contact_id={contact_id}, status={resp.status}"
                )

        except urllib.error.HTTPError as e:
            print(f"Whispa HTTP error: contact_id={contact_id}, status={e.code}")

        except urllib.error.URLError as e:
            print(
                f"Whispa connection error: contact_id={contact_id}, reason={e.reason}"
            )

        except Exception as e:
            print(
                f"Whispa unexpected error: contact_id={contact_id}, error={type(e).__name__}"
            )
    else:
        print("WARNING: WHISPA_API_URL not configured, call will not be captured")

    return {
        "statusCode": 200,
        "contactId": contact_id,
        "streamArn": stream_arn,
    }
