# AEGIS sample applications

These are single-user, loopback-only demonstrations, not production hosts. Use demonstration data only. The ASP.NET Core host holds all provider credentials, creates a trusted local demo identity, applies model and agent grants and policy, and records in-memory audit and execution-graph decisions. The two clients share a single conversation in the API process. Its last 20 turns are retained in memory; its highest classification is not lowered by eviction. Restart the API to reset the conversation. These samples do not enable the production goal worker, SQL catalogue or Orleans persistence.

## Run offline

Install the .NET 11 SDK. From the repository root, start the API and then a client in separate terminals:

```powershell
dotnet run --project samples\Aegis.Samples.AspNet
dotnet run --project samples\Aegis.Samples.Blazor
dotnet run --project samples\Aegis.Samples.Wpf
```

| Project | Demonstrates |
|---|---|
| `Aegis.Samples.AspNet` | `POST /prompt` for a role and classification, `GET /history`, and `GET /models` for routes and classifications only. Listens at `http://127.0.0.1:5180`. The default echo transport runs in-process, with no cloud account or model required. |
| `Aegis.Samples.Blazor` | Open `http://127.0.0.1:5181`; choose a role and classification, send a prompt, or refresh shared history. The Blazor server calls the API and the browser holds no provider keys. |
| `Aegis.Samples.Wpf` | Windows desktop client for the same API. Both clients label responses and history with the provider and model. |

```powershell
Invoke-RestMethod http://127.0.0.1:5180/prompt -Method Post -ContentType application/json `
  -Body '{"role":"planner","prompt":"Illustrate a two-step plan.","classification":"Public"}'
```

AEGIS targets Windows. `Aegis.sln` includes all samples, including the WPF desktop client. Run `dotnet build Aegis.sln -m:1` to build them and `dotnet test Aegis.sln --no-restore -m:1` to run the suite, including the offline sample smoke tests.

## Configure a provider

The ASP.NET project contains `appsettings.<Profile>.json` files. Replace every `REPLACE_WITH_…` model ID in both `Providers[].Models[].Id` and `Roles[].Priority[]`, and replace placeholder resource hosts/ports. A model selection is an operator input, not a pre-validated claim about capabilities. Use the complete Chat Completions endpoint rather than the SDK base URL. Start only one profile at a time:

```powershell
$env:DOTNET_ENVIRONMENT = 'OpenAI'
$env:SampleSecrets__OpenAI = '<key from your development secret store>'
try { dotnet run --project samples\Aegis.Samples.AspNet }
finally {
    Remove-Item Env:SampleSecrets__OpenAI
    Remove-Item Env:DOTNET_ENVIRONMENT
}
```

Alternatively use `dotnet user-secrets set 'SampleSecrets:OpenAI' '<key>' --project samples\Aegis.Samples.AspNet` in a secure local terminal. User Secrets are for development, not an encrypted vault. `CredentialReference` names a configuration key, never a credential value. Do not copy secrets into profile files or configure them in either client. Connection profiles are not exercised against live providers by the tests.

| Profile | Support and operator inputs |
|---|---|
| `Foundry` | OpenAI-compatible Foundry v1 Chat Completions on `https://<resource>.services.ai.azure.com/openai/v1/`, using Microsoft Entra ID (`AuthMode: EntraId`, scope `https://ai.azure.com/.default`). Sign in with `az login` (or use a workload or managed identity) with a data-plane role on the resource; no key is stored. To use an API key instead, set `AuthMode: ApiKeyHeader` and `CredentialReference: SampleSecrets:Foundry`. Use a deployment that supports Chat Completions and its deployment name. |
| `AzureOpenAI` | OpenAI-compatible Azure OpenAI v1 Chat Completions on `https://<resource>.openai.azure.com/openai/v1/`, using Microsoft Entra ID as above. Set `ManagedIdentityClientId` to use a specific user-assigned managed identity instead of `DefaultAzureCredential`. For a classic `/openai/deployments/<deployment>/chat/completions` endpoint with `ApiVersion`, the scope becomes `https://cognitiveservices.azure.com/.default`. The API key alternative uses `ApiKeyHeader` with `SampleSecrets:AzureOpenAI`. Use the deployment name. |
| `Bedrock` | Native, non-streaming Converse using the AWS SDK's default credential chain. Select an authorised AWS profile or workload role, the region, a Converse-capable model ID or inference profile ID, and `MaxOutputTokens`. The role needs `bedrock:InvokeModel` on the selected resources, including relevant destinations for cross-region profiles. The profile does not store AWS keys. |
| `OpenAI` | OpenAI Chat Completions at `https://api.openai.com/v1/`, with a Bearer key via `SampleSecrets:OpenAI`. The Responses API is not demonstrated. |
| `Claude` | Native [Anthropic Messages API](https://platform.claude.com/docs/en/api/messages) (`Kind: Anthropic`, API 1.0.21): `POST https://api.anthropic.com/v1/messages` with the key from `SampleSecrets:Anthropic` in `x-api-key`, `anthropic-version` from `ApiVersion` (default `2023-06-01`; `2026-10-21` is also accepted where the deployment supports it) and the required `MaxOutputTokens` as `max_tokens`. Non-streaming text only; no tools, thinking, prompt caching or workspace header. A credential that can act on several workspaces is not supported. The [OpenAI compatibility layer](https://platform.claude.com/docs/en/cli-sdks-libraries/libraries/openai-sdk) remains an alternative: `Kind: OpenAiCompatible`, `AuthMode: Bearer`, `Endpoint: https://api.anthropic.com/v1/chat/completions`, no `MaxOutputTokens`. Claude is also available through Bedrock or a Foundry Chat Completions endpoint. |
| `DeepSeek` | OpenAI-compatible Chat Completions at `https://api.deepseek.com`, Bearer key via `SampleSecrets:DeepSeek`. |
| `Mistral` | Chat Completions via the compatible request format, Bearer key via `SampleSecrets:Mistral`. |
| `Gemini` | Gemini's OpenAI-compatible Chat Completions endpoint, Bearer key via `SampleSecrets:Gemini`. The native Gemini API is not used. |
| `Local` | OpenAI-compatible loopback HTTP. Ollama commonly uses `http://127.0.0.1:11434/v1/chat/completions`; for LM Studio, use the actual loopback address and port reported by its server. Supply the loaded model ID. |
| `FoundryLocal` | OpenAI-compatible loopback HTTP. Run `foundry server status` for the daemon address. Replace `http://localhost:1` with that address and keep `/v1/chat/completions`. The supplied Phi profiles illustrate exact CPU, GPU and NPU IDs; keep only the variants in your `foundry cache list -o json` output and remove matching entries from `Devices` when removing a variant. No credential is needed. |
| `WindowsMl` | Native, in-process Windows ML inference via ONNX Runtime GenAI, with no HTTP endpoint or credential. Both clients still call the API. See the local model setup below. |
| `MultiProvider` | The planner tries local first, then Foundry and Bedrock; the writer prefers Foundry. Local allows `Confidential`, while cloud routes admit only `Public` in this example. This profile keeps the Foundry API-key alternative, so set its credential and the AWS SDK identity before starting the API. |

In the multi-provider profile, a high-classification turn prevents lower-ceiling routes from receiving later turns in that conversation. A known undelivered HTTP attempt can allow fallback; an uncertain result never triggers another provider call. No profile implies vendor-native tools, streaming or fine-tuning support.

### Provider support matrix

| Roster kind | Wire protocol | Authentication | Not delivered (fallback/retry permitted) | Uncertain (no fallback) |
|---|---|---|---|---|
| `Local` | OpenAI-compatible Chat Completions, loopback HTTP | None, `Bearer` or `ApiKeyHeader` | Refused/unresolvable connection; 401/403 | Timeouts, resets, other HTTP errors |
| `Foundry` | OpenAI-compatible Chat Completions, Azure AI HTTPS hosts | `EntraId` (recommended), `ApiKeyHeader` or `Bearer` | As above, plus failure to obtain an Entra ID token | As above |
| `OpenAiCompatible` | OpenAI-compatible Chat Completions, HTTPS | `Bearer` or `ApiKeyHeader` | As above | As above |
| `Anthropic` | Native Anthropic Messages, HTTPS | `x-api-key` from `CredentialReference` | Refused/unresolvable connection; 401/403 | Timeouts, resets, 429, 529, 5xx and other HTTP errors; unknown stop reasons |
| `Bedrock` | Native Converse (AWS SDK) | AWS SDK credential chain | None | Every SDK failure |
| `WindowsMl` | In-process ONNX Runtime GenAI | None | None | Native runtime errors |

Every kind honours each model's `MaximumDataClassification` ceiling and the shared-history allowance. No kind enables streaming or tools.

Recovery lookup (API 1.0.22): only `OpenAiCompatible` or `Foundry` entries on an OpenAI v1 Chat Completions endpoint (path ending `/v1/chat/completions`, no `ApiVersion`) can opt in with `RecoveryLookup: StoredCompletions` and a non-secret `RecoveryNamespace`. This sends `store: true`, so the provider retains prompts and outputs for its own retention period; none of the sample profiles enable it. `Anthropic`, `Bedrock`, `Local`, `WindowsMl` and classic Azure `api-version` deployments have no scoped lookup and stay operator-resolved. See the [handover](../docs/AEGIS-HANDOVER.md#provider-recovery-lookups-api-1022).

To check a provider against its live endpoint before using a profile, run the opt-in [live validation harness](../tools/Aegis.LiveValidation/README.md) with credentials in environment variables or user secrets; it sends one small request per configured provider and reports only outcome, latency and model ID.

The sample profiles are for local runs. For deployment templates (Windows Server, Azure VM, AKS Windows, App Service, ACI), which keep secrets in Key Vault and the goal worker disabled, see [`deploy/`](../deploy/README.md).

### Remote MCP sample

[`mcp/microsoft-learn.appsettings.json`](mcp/microsoft-learn.appsettings.json) is an opt-in `Aegis:Mcp` section for the main API (not the samples host) that registers the public Microsoft Learn MCP server and grants its three read-only tools to `learn-research-agent` only. It is not loaded automatically, contains no credentials and refuses calls if the advertised schemas no longer match the pins. See the [refresh procedure](../README.md#recommended-server-microsoft-learn-api-1023).

### Windows ML on-device setup

On Windows build 18362 or later with an x64 or Arm64 process, provide a trusted, already-downloaded ONNX Runtime GenAI chat model compatible with your chosen execution provider. The directory on a fixed local drive must contain `genai_config.json`, its model and tokenizer assets, and the model's compatible Jinja chat template saved as `chat_template.jinja`. The template must accept `system`, `user` and `assistant` text messages and an assistant generation prompt. Keep model assets and any linked files local; do not use untrusted models or templates. Use a model with a context of at least 3,072 tokens to support the full configured limits. `local-onnx-chat` is a roster alias, not a model download ID.

```powershell
$env:Aegis__WindowsMl__winml__ModelDirectory = 'C:\Models\REPLACE_WITH_LOCAL_MODEL_DIRECTORY'
try { dotnet run --project samples\Aegis.Samples.AspNet -- --environment WindowsMl }
finally { Remove-Item Env:Aegis__WindowsMl__winml__ModelDirectory }
```

The adapter uses the [Windows ML build of ONNX Runtime GenAI](https://learn.microsoft.com/windows/ai/new-windows-ml/run-genai-onnx-models) (`Microsoft.ML.OnnxRuntimeGenAI.WinML`), a preview API. The profile prefers NPU, then GPU, then CPU; it does not download models or execution providers. Models are loaded lazily and reused per execution provider. One generation may run at a time per provider; the adapter rejects over-budget inputs rather than silently truncating them, limits the encoded prompt to 2,048 tokens and caps generation at the configured `MaxOutputTokens`. Cancellation and the deadline are checked between native calls, not inside them. Pre-generation load failures may fall back; uncertain generation is not retried. `Confidential` is a sample routing ceiling, not a guarantee of application or operating-system data protection.

Both clients show a CPU/GPU/NPU matrix from `GET /local-models`. **Available** means the runtime advertises a matching provider or model variant; **Usable** means it generated tokens during an explicit **Check local inference** run (`POST /local-models/check`). Select a preferred device to try it first within the selected model's configured devices. The reply shows the device that actually served it. Offline echo remains the default and does not claim a hardware device.
