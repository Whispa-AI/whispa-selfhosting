import {
  GetSecretValueCommand,
  SecretsManagerClient,
} from "@aws-sdk/client-secrets-manager";

const WEBHOOK_URL = process.env.WEBHOOK_URL;
const CONNECT_API_KEY_SECRET_ARN = process.env.CONNECT_API_KEY_SECRET_ARN || "";
const secretsClient = CONNECT_API_KEY_SECRET_ARN
  ? new SecretsManagerClient({})
  : null;
let cachedApiKey: string | null = null;

async function getApiKey(): Promise<string> {
  if (cachedApiKey !== null) {
    return cachedApiKey;
  }
  if (secretsClient && CONNECT_API_KEY_SECRET_ARN) {
    const resp = await secretsClient.send(
      new GetSecretValueCommand({ SecretId: CONNECT_API_KEY_SECRET_ARN }),
    );
    const raw = (resp.SecretString || "").trim();
    if (raw.startsWith("{")) {
      const parsed = JSON.parse(raw) as { CONNECT_API_KEY?: string };
      cachedApiKey = String(parsed.CONNECT_API_KEY || "").trim();
    } else {
      cachedApiKey = raw;
    }
    return cachedApiKey;
  }
  cachedApiKey = (process.env.CONNECT_API_KEY || "").trim();
  return cachedApiKey;
}

export const handler = async (event: { detail?: { contactId?: string } }) => {
  const contactId = event?.detail?.contactId || "unknown";
  try {
    const apiKey = await getApiKey();
    const res = await fetch(WEBHOOK_URL!, {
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
