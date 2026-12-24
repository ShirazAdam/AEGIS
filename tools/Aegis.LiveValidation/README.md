# Aegis live validation (opt-in)

`tools/Aegis.LiveValidation` is a console application, not a test project. `dotnet test Aegis.sln` never runs it. It sends **one minimal request** ("Reply with OK.") to each provider you configure, plus an optional OIDC discovery and token check, and prints only:

- the outcome classification (`Completed`, `Rejected`, `Failed`, `Uncertain` or `Error`) and fixed error code;
- latency in milliseconds;
- the model or deployment ID.

Prompts, responses, tokens and keys are never printed, logged or persisted. Each provider runs through the same `Aegis:ModelRoster` validation and registration as the API, with an in-memory roster built from your settings, so a check also proves the roster entry is valid. Unconfigured checks are skipped with the variables they need.

## Configuration

Settings come only from environment variables or .NET user secrets (`UserSecretsId` `Aegis-LiveValidation`); nothing is read from committed files. Use the same names in either source.

| Check | Required | Optional |
| --- | --- | --- |
| All | | `AEGIS_LIVE_MAX_OUTPUT_TOKENS` (1-64, default 16) |
| OpenAI | `AEGIS_LIVE_OPENAI_API_KEY`, `AEGIS_LIVE_OPENAI_MODEL` | `AEGIS_LIVE_OPENAI_ENDPOINT` (default `https://api.openai.com/v1/chat/completions`), `AEGIS_LIVE_OPENAI_MAX_TOKENS_PARAMETER` (default `max_completion_tokens`) |
| DeepSeek | `AEGIS_LIVE_DEEPSEEK_API_KEY`, `AEGIS_LIVE_DEEPSEEK_MODEL` | `AEGIS_LIVE_DEEPSEEK_ENDPOINT` (default `https://api.deepseek.com/chat/completions`), `AEGIS_LIVE_DEEPSEEK_MAX_TOKENS_PARAMETER` (default `max_tokens`) |
| Azure OpenAI | `AEGIS_LIVE_AZUREOPENAI_ENDPOINT` (for example `https://<resource>.openai.azure.com/openai/v1/chat/completions`), `AEGIS_LIVE_AZUREOPENAI_DEPLOYMENT` | `AEGIS_LIVE_AZUREOPENAI_API_KEY` (omit to use Microsoft Entra ID through `DefaultAzureCredential`), `AEGIS_LIVE_AZUREOPENAI_MANAGED_IDENTITY_CLIENT_ID`, `AEGIS_LIVE_AZUREOPENAI_API_VERSION` (classic deployment endpoints only), `AEGIS_LIVE_AZUREOPENAI_MAX_TOKENS_PARAMETER` |
| Microsoft Foundry | `AEGIS_LIVE_FOUNDRY_ENDPOINT` (for example `https://<resource>.services.ai.azure.com/openai/v1/chat/completions`), `AEGIS_LIVE_FOUNDRY_DEPLOYMENT` | `AEGIS_LIVE_FOUNDRY_API_KEY` (omit for Entra ID), `AEGIS_LIVE_FOUNDRY_MANAGED_IDENTITY_CLIENT_ID`, `AEGIS_LIVE_FOUNDRY_API_VERSION`, `AEGIS_LIVE_FOUNDRY_MAX_TOKENS_PARAMETER` |
| AWS Bedrock (Converse) | `AEGIS_LIVE_BEDROCK_REGION`, `AEGIS_LIVE_BEDROCK_MODEL` (model or inference profile ID) | AWS credentials from the SDK's default chain (`AWS_PROFILE`, SSO, workload role); no AWS key variables are read by Aegis |
| Anthropic (native) | `AEGIS_LIVE_ANTHROPIC_API_KEY`, `AEGIS_LIVE_ANTHROPIC_MODEL` | `AEGIS_LIVE_ANTHROPIC_BASE_URL` (default `https://api.anthropic.com`), `AEGIS_LIVE_ANTHROPIC_API_VERSION` (default `2023-06-01`) |
| Windows ML | `AEGIS_LIVE_WINML_MODEL_DIRECTORY` (an already-downloaded ONNX Runtime GenAI model; see the [samples guide](../../samples/README.md#windows-ml-on-device-setup)) | |
| Foundry Local | `AEGIS_LIVE_FOUNDRYLOCAL_ENDPOINT` (the loopback URL reported by `foundry server status`, or `foundry service status` on earlier CLI versions, ending `/v1/chat/completions`), `AEGIS_LIVE_FOUNDRYLOCAL_MODEL` | `AEGIS_LIVE_FOUNDRYLOCAL_MAX_TOKENS_PARAMETER` (default `max_tokens`) |
| OIDC | `AEGIS_LIVE_OIDC_ISSUER` (HTTPS), `AEGIS_LIVE_OIDC_AUDIENCE` | `AEGIS_LIVE_OIDC_TOKEN`: an access token to validate (issuer, audience, signature, lifetime) against the discovered signing keys |

The OIDC check fetches `{issuer}/.well-known/openid-configuration` over HTTPS, requires the document's `issuer` to match and at least one signing key, and, when a token is supplied, reports only whether it validated and the exception type if not. No claims are printed.

For Microsoft Entra discovery, use `https://login.microsoftonline.com/<tenant-id>/v2.0`; the `/common` discovery document advertises an issuer template rather than an exact issuer. Set `AEGIS_LIVE_OIDC_AUDIENCE` to a placeholder for discovery-only checks and omit `AEGIS_LIVE_OIDC_TOKEN` from both the environment and user secrets. For token validation, use the intended application's actual audience.

## Running

From the repository root:

```powershell
# Prefer user secrets so keys stay out of shell history
dotnet user-secrets --project tools\Aegis.LiveValidation set AEGIS_LIVE_OPENAI_API_KEY "<key>"
dotnet user-secrets --project tools\Aegis.LiveValidation set AEGIS_LIVE_OPENAI_MODEL "<model>"
dotnet run --project tools\Aegis.LiveValidation
```

Environment variables work too and override user secrets:

```powershell
$env:AEGIS_LIVE_FOUNDRY_ENDPOINT = "https://<resource>.services.ai.azure.com/openai/v1/chat/completions"
$env:AEGIS_LIVE_FOUNDRY_DEPLOYMENT = "<deployment>"
az login   # Entra ID via DefaultAzureCredential when no API key is set
dotnet run --project tools\Aegis.LiveValidation
```

Exit codes: `0` when every configured check completed (or nothing was configured), `1` when any configured check did not complete, `2` for invalid harness configuration. Each check makes exactly one request, with no retry and no fallback; a 120-second client timeout applies on top of the roster's 60-second provider timeout. Use least-privilege, low-quota credentials and remove them (`dotnet user-secrets clear --project tools\Aegis.LiveValidation`) afterwards.
## Local device checks

Run `dotnet run --project tools\Aegis.LiveValidation -- --devices` to enumerate the registered Windows ML execution providers and check local models only. This mode never runs the cloud or OIDC checks. Set `AEGIS_LIVE_WINML_MODEL_DIRECTORY` for a trusted, already-downloaded ONNX GenAI model. For Foundry Local 0.14, set `AEGIS_LIVE_FOUNDRYLOCAL_ENDPOINT` to the loopback `/v1/chat/completions` URL and `AEGIS_LIVE_FOUNDRYLOCAL_DEVICE_MODELS` to a comma-separated list of exact **cached** variant IDs, obtainable from `foundry cache list -o json`. Catalogue visibility alone does not prove that a model is cached or usable.

The probe attempts each configured device independently with an eight-token cap. It reports status, execution provider, elapsed time and a bounded failure code, never generated text. No execution-provider registration is attempted by default. With `--devices`, an operator may explicitly add `--register-installed-eps` to register already-installed certified Windows ML providers, or `--download-eps` to allow Windows ML to install and register certified providers. Neither option changes the separate Foundry Local daemon.
