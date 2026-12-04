# Model providers

Threadsmith.NET loads an optional user base from `~/.threadsmith/providers.json` and optional overrides from `<repository>/.threadsmith/providers.json`. If neither the new catalogs nor legacy profiles contain selectable models, the application retains the deterministic fake-model flow. Host policy selects a compatible projected profile and the provider-neutral dispatcher activates its compiled registration.

## Raw model logs

`--raw-model-log PATH` records model exchanges at the requested path. If that file exists at startup, Threadsmith renames it before logging begins. Each `/new` also rotates the current file at the existing session transition boundary; `/resume` and `/clone` do not rotate it.

For `raw.jsonl`, archives are `raw_0.jsonl`, `raw_1.jsonl`, and so on. The next suffix is one greater than the highest numeric suffix for that same root name and extension in the same directory; unrelated files and nonnumeric suffixes do not affect it. Gaps are not reused, existing archives are not overwritten, and no scan-count or suffix-count cap is imposed. Subsequent log entries create a fresh `raw.jsonl`. A missing current file needs no rotation.

Startup and session transitions call the same `JsonlModelExchangeLog.RotateAsync` method, synchronized with appends. The existing raw-log path validation also applies to archive paths. For logs inside a Git repository, ignore the directory or the entire rotated filename family (for example, `raw*.jsonl`), rather than only the active filename.

Failure entries include `Payload.ExceptionDetails`: up to sixteen outer-to-inner exception type names, numeric runtime codes, HTTP transport categories/statuses, and socket categories/native codes. `ChainTruncated` identifies omitted deeper causes. These details exclude inner messages, stack traces, exception data, and credentials; raw HTTP/I/O failure messages are replaced with host-generated categories. Existing malformed-invocation metadata remains alongside the cause details. `IsTransient` describes the inspected cause, not permission to replay output already delivered by that request.

The Codex adapter inspects wrapped HTTP/I/O failures for known transient HTTP or socket causes using the existing attempt budget and output-commit boundary. TLS, cancellation, explicit nontransient errors, HTTP status exceptions, and truncated cause chains do not gain transport retries. An unknown HTTP error without a recognized transient cause remains nonretryable.

## Repository selection and runtime switching

`/models` lists enabled bindings from the immutable effective catalog and changes the host-owned active selection used by the next request. It does not edit provider catalogs. The repository stores only `model.providerId`, `model.profileId`, and `model.reasoningLevel` in `.threadsmith/config.json` through an atomic same-directory replacement.

Headless `/models` returns a JSON array. When startup uses the scripted offline model because no selectable catalog is available, it returns `[]` successfully without dispatching an active-selection command. Configured provider status and refresh remain available for diagnosis and recovery.

Selection precedence is explicit session override, valid repository selection, user-catalog default, then deterministic no-default policy. Present-invalid repository intent is an error, not absence. A selected binding captures provider/profile/reasoning generation for each new request, so a switch cannot splice providers into an in-flight turn.

`/reasoning` persists successful changes with the complete repository selection. A model switch preserves an exactly supported host reasoning level. Otherwise it selects `none` when supported, or the profile's validated default when reasoning cannot be disabled. The latest context-occupancy projection is invalidated on a switch until a request is assembled under the new limit; cumulative session usage remains unchanged.

## Provider catalog configuration

Each provider contains shared connection/authentication settings and a typed `models` array. Provider IDs are bounded case-insensitive strings; model IDs are stable GUIDs. Keep credentials out of both files: `secretKeyReference` retains a logical `secrets:` name resolved only at provider activation through the host-owned environment → eligible repository → user resolver. Configured OpenAI-compatible models accept `RepositoryOwned` sources; consumers with stronger trust requirements skip that provider. The recommended durable value is the matching nested entry in the separate `~/.threadsmith/secrets/config.json` store, not either provider catalog. See [static secret discovery](secret-discovery.md).

```json
{
  "schemaVersion": 1,
  "defaultProviderId": "primary",
  "defaultModelId": "2cf1cbbe-ef74-454a-817b-79898ba6337f",
  "providers": [
    {
      "type": "openai-compatible",
      "id": "primary",
      "name": "Primary endpoint",
      "baseUri": "https://models.example/v1/",
      "chatCompletionsPath": "chat/completions",
      "promptCacheKeyEnabled": true,
      "headers": { "X-Client-Name": "Threadsmith.NET" },
      "secretKeyReference": "secrets:models:example",
      "models": [
        {
          "type": "openai-compatible",
          "id": "2cf1cbbe-ef74-454a-817b-79898ba6337f",
          "name": "planner",
          "modelId": "example-model",
          "contextWindow": 128000,
          "maximumOutputTokens": 8192,
          "requestOutputTokenReserve": 8192,
          "capabilities": {
            "streaming": true,
            "toolCalls": true,
            "structuredOutput": true
          },
          "cost": {
            "inputPerMillionTokens": 2.50,
            "outputPerMillionTokens": 10.00
          },
          "sensitiveDataPolicy": "prohibited",
          "intendedWorkloadClasses": [ "general", "planning", "review" ],
          "defaultReasoningLevel": "medium",
          "supportedReasoningLevels": [ "none", "low", "medium", "high" ],
          "temperature": 0.2,
          "timeoutSeconds": 120,
          "retryMaxAttempts": 3,
          "retryDelayMilliseconds": 250
        }
      ]
    }
  ]
}
```

For `openai-compatible` providers, `baseUri` is the HTTP(S) root beneath which the bounded relative `chatCompletionsPath` is resolved. Its path is preserved with or without a trailing slash. The relative path cannot be rooted, traverse with dot segments, contain query/fragment/control characters, or change authority. Optional `headers` are request-local and reject authorization, cookies, API-key-like/credential-like names, proxy and hop-by-hop fields, control characters, duplicates, and excessive names/values. A non-empty `secretKeyReference` must start with `secrets:`. Costs are decimal currency units per million tokens. An empty `intendedWorkloadClasses` list means the model is eligible for any workload.

`promptCacheKeyEnabled` controls the optional OpenAI `prompt_cache_key` request field. Omit it to enable the field automatically only for exact `api.openai.com` endpoints; set it to `true` only for another compatible server known to accept that extension, or `false` to suppress it. The value is a bounded host-owned affinity identifier shared by requests in one Threadsmith session, never prompt text, a repository path, or a credential. Generic compatible endpoints receive no undocumented cache field by default, and Threadsmith does not send Codex-specific session headers to them.

Repository provider/model arrays merge by stable ID. Matching entries recursively inherit omitted object properties; ordinary arrays replace; new entries append in repository order. `enabled: false` disables an inherited or local entry. Overrides cannot change an inherited `type`, or provider-specific connection/authentication settings (including `baseUri` and `secretKeyReference`) on an inherited provider that has a secret reference. Unknown types, case-insensitive duplicate properties/IDs, invalid defaults, inline credentials, and excessive input fail before activation.

The OpenAI-compatible adapter sends the request output limit as `max_completion_tokens`. It does not derive a character cutoff from that token limit or discard completed responses through a second estimate-based output check. Configured stream-byte limits remain independent. If the server omits usage, fallback token counts are marked as estimates: they support accounting and configured aggregate budgets, but are not used to reject a child response against the model's output-token maximum.

## Busy-provider retry window

All provider integrations retry rate limits and overloads for 15 seconds from the first busy failure. Configure `"retryBusyTimeoutSeconds": 15` on a model entry; Anthropic also accepts it under provider `defaults`. Values from 0 through 4,294,967 seconds are accepted; zero disables busy retries. Omitted settings use 15 seconds. Legacy `model.profiles` configuration uses `retry.busyTimeoutSeconds`.

The window covers backoff and in-flight retries until response data is committed. Expiry returns the retained provider error, including its HTTP status/code, rather than a generic request-timeout error. Backoff remains exponential, starting at at least 250 ms and capped at five seconds (or a longer configured base delay). `Retry-After` is respected but cannot extend the window. A shorter overall request deadline or caller cancellation still stops work first. `retryMaxAttempts` applies to other transient failures, not busy failures. To disable all retries, set `retryMaxAttempts` to 1 and `retryBusyTimeoutSeconds` to 0.

## Native OpenAI Codex

The Codex endpoint does not support `max_output_tokens`. Threadsmith uses the requested output budget for input-capacity planning and, for summaries, length guidance in the prompt. It does not discard a completed response merely for exceeding that request budget. Reported output usage is still checked against the configured model profile's separate `maximumOutputTokens`, and configured stream-byte and tool-call limits remain in effect. Usage is recorded even when the profile maximum rejects a response. This distinction applies to main conversations and subagents alike; providers that support a request output limit still receive it.

The separately compiled `openai-codex` provider uses native Responses and an independent Threadsmith OAuth grant. Authenticate with `threadsmith --codex-login` for headless device flow, `threadsmith --tui --codex-login` for browser PKCE, or `threadsmith [--tui] /auth openai-codex [login|status|logout]`. Status and logout also have `--codex-status` and `--codex-logout` forms.

Native Codex requests have a 600-second total deadline by default, including retries, response headers, and streaming. Set `model.openAiCodex.timeoutSeconds` in trusted machine or user `config.json` to change it; for example, `"model": { "openAiCodex": { "timeoutSeconds": 900 } }` in `~/.threadsmith/config.json`. Values from 0 through 4,294,967 are accepted; zero disables this provider deadline. The setting overrides the timeout stored in previously discovered model metadata at startup, so changing it requires a Threadsmith restart but no new login. Repository and session configuration cannot change it. The separate child-agent `agents.delegation.childBudget.wallTime` deadline still applies.

`model.openAiCodex.serviceTier` accepts `normal` (the default) or `priority` in trusted machine or user configuration. Restart Threadsmith after changing it. Normal requests omit `service_tier`. Priority requests send `"service_tier": "priority"` without changing reasoning effort. If the selected model does not advertise priority in the authenticated catalog, the request fails before submission rather than silently using the normal tier.

If your account's priority eligibility changes, run `threadsmith --codex-login` again for that account. Wait for successful model discovery, then restart Threadsmith. Login replaces the cached catalog; restarting alone can reuse a previously known capability.

Every native Codex request sends the same bounded host-owned affinity identifier as `prompt_cache_key`, `session-id`, and `x-client-request-id`. Ordinary session work uses the durable Threadsmith session identity so append-only turns and tool continuations route consistently; isolated model operations fall back to their run identity. The identifier contains no prompt, path, user label, credential, or provider continuation token. Prefix caching remains provider-controlled and best-effort, so admission and accounting never assume a hit.

The native Codex provider registration declares the deployed `prompts/Provider-OpenAiCodex-Instructions.md` asset and its stable section identity. The effective catalog carries that declaration onto every projected Codex profile, and the shared resolver loads it without recognizing provider names or prompt filenames. The host attaches the exact text to the provider-neutral request before context reduction and capacity admission, counts it as a dedicated provider-instruction contribution, and the Codex adapter maps the same value to the native Responses `instructions` field once. Enlarging it therefore reduces the remaining context budget; if instructions plus fixed framing, tools, and the output reserve cannot fit, the request fails before network I/O. Restart Threadsmith after editing the asset. Ordinary logs expose only bounded instruction character/token metadata, while explicitly enabled `--raw-model-log` output intentionally contains the complete provider-visible instruction. See [deployed prompt assets](prompts.md).

After login, Threadsmith resolves the latest stable Codex release version from OpenAI's GitHub repository, with a bounded timeout and compiled known-working fallback, then calls the protected Codex `/models?client_version=...` resource and projects every distinct returned model. This release lookup runs only during login-time discovery. The product has no fixed Codex model list and never reads Pi credentials, configuration, or catalogs. Profile GUIDs are deterministic from provider/model identity. A bounded credential-free metadata snapshot is stored in the user `.threadsmith` directory; the next process start composes it alongside unrelated configured providers only while a valid Threadsmith grant exists. Logout clears both the grant and snapshot.

Authorization/resource authorities, OAuth client identity, scopes, exact localhost redirect, and credential headers are compiled policy and cannot be changed by repository catalogs. The browser callback is fixed at `http://localhost:1455/auth/callback`; resolve a port collision before retrying. Malformed credential or model caches are ignored and recover through re-login. Token values, account routing IDs, callbacks, raw provider bodies, and reasoning never enter catalogs, repositories, durable events, logs, or diagnostics.

## Native Anthropic

The compiled `anthropic` provider uses the native Messages and Models APIs through the pinned Anthropic .NET SDK. It connects directly to `https://api.anthropic.com`; custom endpoints, OAuth/login, repository credentials, arbitrary headers, and ambient SDK authentication are not supported. The host resolves the configured logical API-key reference from a user-owned or higher source before authenticating.

Add this provider entry to the `providers` array in `~/.threadsmith/providers.json`, retaining any existing providers and defaults. The disabled Anthropic entry in `.threadsmith/providers.example.json` is also intended for this user catalog; remove it when using that example as a repository-only catalog, since repository configuration cannot introduce Anthropic connections even when disabled:

```json
{
  "type": "anthropic",
  "id": "anthropic",
  "name": "Anthropic",
  "enabled": true,
  "secretKeyReference": "secrets:models:anthropic",
  "models": [],
  "defaults": {
    "requestOutputTokenReserve": 32768,
    "defaultReasoningLevel": "high",
    "timeoutSeconds": 120,
    "retryMaxAttempts": 3,
    "retryDelayMilliseconds": 250
  }
}
```

Put the key in the separate `~/.threadsmith/secrets/config.json` store under `secrets` → `models` → `anthropic`. The operating system controls file access; Threadsmith does not impose additional ownership or permission rules on this store. Merge that property into the existing store; do not replace unrelated secrets. Alternatively use the exact `THREADSMITH_secrets__models__anthropic` environment variable. Do not place the value in a provider catalog, repository file, command argument, or chat message. See [static secret discovery](secret-discovery.md).

At startup, enabled trusted descriptors are hydrated from bounded Models API discovery. Exact model IDs produce stable profile GUIDs; API capability metadata takes precedence over the dated reviewed compatibility table. Models without sufficient verified limits or compatibility remain visible in discovery status with an exclusion reason. Discovery does not choose a new application default. Select an eligible profile with `/models`, or use its reported GUID in the existing default/role configuration.

`/models status anthropic` reports discovery freshness and individual model eligibility. `/models refresh anthropic` refreshes metadata; restart to compose the new immutable catalog. These commands also work headlessly. A credential-free cache lasts 24 hours and can support stale fallback after transient discovery failures. Missing keys and authentication rejection never enable models from stale metadata. Repository configuration cannot introduce an Anthropic connection or change its credential authority; permitted model policy overrides do not change trusted delegated-role routes.

Thinking effort and display are independent. `/reasoning` selects only the discovered profile's supported levels; a profile may support selectable effort without supporting `none`. `/thinking on|off` controls summarized thinking display on the next request, including the next tool continuation. Headless calls use `--thinking on|off`. Display defaults to off and changing it does not reissue an in-flight request or change the reasoning effort. Signed thinking and redacted blocks needed for tool continuation remain private, bounded process memory even when display is off. They are disposed at the end of the active loop and are excluded from raw-model logs, ordinary diagnostics, events, checkpoints, and restored sessions.

The host preserves native tool-call IDs and ordered assistant blocks through every tool round. Tools execute only after a complete response. Active signed tool continuations are not compacted or reconstructed from durable history; if the required continuation cannot fit, the request fails with capacity guidance. Ordinary completed conversation history remains available after restart.

If a message-level update arrives while a content block is still open, the failure reports the block type, zero-based index, and recognized stop reason. Reported terminal usage is retained in the existing usage diagnostics before the response is rejected; missing terminal counts remain estimates. Unknown stop reasons are labeled unrecognized. Block contents, thinking, signatures, and tool arguments are excluded from the error, and no tool calls from the incomplete response are released.

Before admission and dispatch, the adapter prepares the same native body, including strict tool schemas, system blocks, replay, and explicit five-minute cache breakpoints. Context admission and display use the shared token estimate for messages, tools and image dimensions, plus native framing and projected output-contract token allowances; signed output retains provider-reported output-token usage. Serialized UTF-8 bytes determine request identity, not token capacity. These local estimates can differ from actual provider-reported usage. Cache writes are priced conservatively for admission; actual usage distinguishes uncached input, cache writes, cache reads, and output. A missing cache hit is reported as such. The host owns the single deadline and bounded retry policy, and never retries after a model chunk has been delivered to the host. Native protocol metadata alone does not prevent retrying a transient transport failure.

Anthropic caching uses those explicit `cache_control` breakpoints; the Messages API has no equivalent Threadsmith session-routing header or `prompt_cache_key` field. Threadsmith therefore does not add Codex/OpenAI cache-affinity metadata to Anthropic requests.

Protocol references: [Messages streaming](https://platform.claude.com/docs/en/build-with-claude/streaming), [thinking with tools](https://platform.claude.com/docs/en/build-with-claude/thinking-tool-workflows), and [prompt caching](https://platform.claude.com/docs/en/build-with-claude/prompt-caching).

## Legacy migration

When neither provider catalog exists, legacy `model:profiles[]` entries are adapted in memory to compiled OpenAI-compatible providers. Stable profile GUIDs, exact full endpoints, secret references, policies, reasoning, sampling, timeout, and retry behavior are preserved; no file is written. Threadsmith emits one startup deprecation warning. The removal milestone remains unselected and requires a later announced decision.

If either provider catalog exists alongside a legacy profile, startup fails rather than combining schemas. To migrate, create a provider with the endpoint's base URI and secret reference, retain the old profile GUID as a nested model ID, and copy the remaining model-specific fields. Keep credentials in an eligible static-secret provider.

## HTTP transport configuration

One application-lifetime `HttpClient` and connection pool serves compiled model providers. Normal configuration layering applies to:

| Key | Default | Allowed range |
|---|---:|---:|
| `model:http:pooledConnectionLifetimeSeconds` | 900 | 60–86400 |
| `model:http:pooledConnectionIdleTimeoutSeconds` | 120 | 10–3600 |
| `model:http:connectTimeoutSeconds` | 30 | 1–300 |
| `model:http:maxConnectionsPerServer` | 16 | 1–1024 |

Invalid values fail startup rather than being clamped. The pooled lifetime allows DNS changes to take effect without sacrificing connection reuse. Cookies remain disabled to prevent state sharing across providers. `HttpClient.Timeout` remains infinite because each selected model's `timeoutSeconds` supplies the complete request deadline through linked cancellation.

## Selection and capability checks

Selection considers only configured profiles. It rejects profiles that lack requested streaming, tool-call, or structured-output capabilities; have too small a context window; exceed a cost ceiling; prohibit required sensitive content; or do not support the requested workload. A compatible user/session default wins, then a compatible advisory hint, then the lowest-cost compatible profile. The result includes a rationale for accepted and rejected choices.

Interactive turns require tool-call capability so the model can inspect repository evidence and invoke permitted tools, including `edit_source` where mutation trust and policy allow it. Capability advertisement and invocation policy remain host-owned.

OpenAI-compatible responses that combine native tool calls with a standalone orphaned XML parameter tail are treated as malformed invocations. Threadsmith holds that ambiguous leading fragment until the response can be classified, prevents the entire affected tool batch from executing, and requests correction through the existing conversation or subagent correction flow. Reported token usage is retained. Ordinary prose streams immediately; valid XML, fenced examples, and unconfirmed fragments remain unchanged. This handling is shared by MAIN and subagents and does not reconstruct missing arguments from displayed text.

## Models for delegated roles

Set `agents:roleModels` in trusted user configuration at `~/.threadsmith/config.json` or machine configuration at `%ProgramData%/Threadsmith/config.json`. Each entry selects an existing enabled profile from the provider catalog built without repository configuration. The exact role keys are `explorer`, `implementer`, `securityReviewer`, `testReviewer`, `performanceReviewer`, `architectureReviewer`, and `bugReviewer`.

For the `primary` provider and profile shown above in the user provider catalog, this is a complete user configuration example:

```json
{
  "agents": {
    "roleModels": {
      "explorer": {
        "providerId": "primary",
        "profileId": "2cf1cbbe-ef74-454a-817b-79898ba6337f"
      },
      "securityReviewer": {
        "providerId": "primary",
        "profileId": "2cf1cbbe-ef74-454a-817b-79898ba6337f",
        "reasoningLevel": "high"
      },
      "testReviewer": {
        "providerId": "primary",
        "profileId": "2cf1cbbe-ef74-454a-817b-79898ba6337f",
        "reasoningLevel": "medium"
      }
    }
  }
}
```

Use your configured provider ID and profile GUID. One profile may serve several roles when it supports their workloads. Explorers use `general`, implementers use `codeEdit`, and the five reviewers use `review`. To use the same model for all reviewers, configure all five role keys, including `bugReviewer`; an omitted role inherits or falls back rather than copying another reviewer's mapping. The example provider above permits `general` and `review`; an implementer needs a compatible `codeEdit` profile.

| Field | Requirement |
|---|---|
| `providerId` | Required; must match the provider that owns the selected profile, ignoring case. |
| `profileId` | Required; a non-empty GUID in hyphenated form for an enabled trusted profile. |
| `reasoningLevel` | Optional; a supported named level, ignoring case. Omission uses the profile default. |

Role keys and field names are case-sensitive and must use the exact spelling shown here. Reasoning names come from the selected model's `supportedReasoningLevels`, with case-insensitive matching. There is no shared allowlist: values such as `xhigh` or `adaptive` are accepted when configured for that model. Custom names retain their spelling in provider requests and saved selections. Null or empty values are invalid; omit the field to use the profile default.

Unknown roles or fields, malformed entries, missing or disabled profiles, mismatched provider/profile pairs, and unsupported reasoning stop startup with a sanitized error. Invalid configuration does not fall back as though the mapping were absent. Legacy `agents:roleProfiles` is rejected in trusted configuration; replace it with `agents:roleModels` and actual provider/profile identities. Omitted roles retain inherited or compatible default selection. Restart Threadsmith after changes. `/models` and `/reasoning` do not edit role mappings, and there is no TUI editor for them.

Repository `.threadsmith/config.*` cannot add or replace role mappings. Configured role routes use the trusted catalog and its matching provider dispatcher. A repository provider entry with the same ID cannot substitute an endpoint, model binding, or credential source for that route. The repository `config.example` therefore documents role routing in comments only. Credentials for trusted role routes require user-owned or higher secret authority.

This trusted routing applies to selection source `RoleConfiguration`. `ApplicationPin`, `Inherited`, and `Default` use the ordinary effective model catalog and dispatcher, including normal repository configuration and eligible repository secret sources. Inheriting a parent model does not make that route trusted, and omitting a role mapping restores ordinary selection. `toolAccess: inherit` controls eligible child tools; it does not choose the model's catalog or credential authority.

The host chooses a child's model preference in this order:

1. An explicit application-created assignment pin.
2. The trusted mapping for that role.
3. The inherited parent or session preference, when inheritance is permitted.
4. A compatible configured default.

The actual assembled request is checked before every child model call for workload, streaming, tools, structured output, context and output capacity, sensitivity, cost, deadline, and provider support. The assigned profile is binding: an unavailable or incompatible model fails before provider I/O. Automatic failover to another profile or provider is disabled. Context pressure is handled by compaction on the assigned route, including inherited evidence before the first child request. Model output cannot change the route.

Assignments, checkpoints, and outcomes retain configured and effective provider/profile/reasoning, selection source (`ApplicationPin`, `RoleConfiguration`, `Inherited`, or `Default`), and any fallback reason. Historical fallback records remain inspectable; new requests do not fail over. `/agents <delegation-id>` shows the role and effective selection with source and fallback. Persisted assignments also retain the configured preference, output schema, and runner version. Reading an old checkpoint preserves those recorded values; it does not resume an interrupted child stream or reroute it using new configuration. Further delegation requires a new generation and current compatibility checks. Role behavior and tool access are described in [parallel-agent operations](parallel-agents.md).

## Shared compaction model

Trusted `context:activeTurnCompaction:profileId` and optional `reasoningLevel` select one model for active-turn compaction in the main loop and every subagent role. These settings are independent of the task model selected through `/models` or `agents:roleModels`; compaction does not change that task model. An explicit reasoning level must be supported by the compaction profile; omission uses its default. Without a global compaction profile, each loop summarizes with its own active model and reasoning. Configured summaries use the trusted catalog and provider, excluding repository overrides. See [compaction configuration](conversation-context.md#configuration) for the user JSON, budgets, fallback, and restart behavior.

## Usage and cancellation

The adapter requests streamed usage from the endpoint. When usage is absent, it estimates tokens from bounded input/output text and marks `ModelUsage.IsEstimate`. Cost uses the greater of reported and local token estimates so under-reporting cannot bypass `budget:cost`; exceeding the ceiling produces a controlled pause/failure. Ordinary conversation is not charged to an execution-token budget; cancellation, tool-call accounting, per-tool timeouts, output accounting, and user-controlled budgets remain authoritative safeguards. Cumulative execution tokens have no default ceiling because repeated requests replay active context and therefore are not comparable to a model's per-request context window; set `budget:tokens` explicitly when a cumulative token quota is required. Cumulative token, call, wall-clock, and cost quotas are all opt-in: omitted values and zero disable the corresponding quota. Positive configured quotas remain independent. Usage accounting continues without a quota. Completed turns contribute to session usage telemetry but never consume a conversation quota.

Caller cancellation interrupts the HTTP request, retry delay, or active response read and remains a cancellation outcome. Expiration of the profile's `timeoutSeconds` limit is reported as a provider timeout failure instead, so it cannot be mistaken for a user cancellation. This is the total model-request deadline, including retries, waiting for response headers, and streaming; slow inference does not have a separate first-token or inactivity deadline. The HTTP handler's `model:http:connectTimeoutSeconds` bounds connection establishment only. An independent transport cancellation before response headers uses the existing retry budget under the same model deadline and reports that transport phase if exhausted. Across Codex, OpenAI-compatible, OpenRouter, and Anthropic providers, a transient connection or response-body failure before response data is delivered can retry under the same attempt budget and total deadline. Receiving headers or protocol metadata alone does not disable retries. Reasoning-only output does not commit an attempt; a display-only interruption marker separates its reasoning from the retry. Once answer text, successful-stream usage, a tool call, completion, or replay state reaches the host, the request is not automatically replayed. Anthropic reports cumulative usage from interrupted attempts before retrying, including reported input/cache tokens, estimated output, and cost; these accounting snapshots do not commit response output. Subsequent reports retain those charges even if retries fail, while child response capacity is checked against the largest individual attempt rather than the cumulative total. Mixed reasoning/response chunks also prevent replay. Completed tool work and earlier conversation rounds are not repeated. Exhausted transport failures include a safe error category, such as `HTTP ResponseEnded`, without exposing server or exception messages. The interactive terminal renders a failed run's diagnostic once. HTTP 429, 503, and 529 responses and explicitly transient DNS, connection, protocol, or prematurely-ended HTTP transport failures are retried only within the profile's bounded retry and request-timeout policy. TLS, authentication, and configuration failures are not transient. Response content and credentials are never logged.

OpenAI-compatible endpoints can also send an `error` envelope after HTTP 200 has started an event stream. Threadsmith reports this as a provider failure with a bounded numeric error code when available; it does not report an empty answer or issue corrective model requests. Provider error text can echo request content, so inspect server logs for the detailed message. Tool schemas advertised to generation grammars must avoid lookaround-dependent regexes: the `web_search` query pattern uses character classes and bounded repetition, with query validation also enforced locally before credentials or HTTP.

## Reasoning-token usage

When a provider supplies an output-token breakdown, the adapter exposes its reasoning subset through `ModelUsage.ReasoningTokens`:

| Provider | Reported usage field |
|---|---|
| OpenAI Codex and OpenRouter / Responses | `usage.output_tokens_details.reasoning_tokens` |
| OpenAI-compatible, including vLLM when exposed | `usage.completion_tokens_details.reasoning_tokens` |
| Anthropic | `usage.output_tokens_details.thinking_tokens` in final streamed usage |

Missing, null, malformed, negative, or out-of-range optional counts stay unavailable; zero remains a reported value. Threadsmith does not estimate the count from reasoning text. TUIKit adds `(reasoning n)` after output only when available, with `(Rn)` in compact layouts. The latest-request details can show a known count even when an incomplete cumulative breakdown is hidden. Reasoning is included in output totals and cost, not added a second time. `/thinking` controls visible text independently. See [per-agent counters](agent-workspace.md#retention-privacy-and-counters).

## Reasoning models

Reasoning models stream thinking separately from visible answer content. The compatibility modes and `reasoningCompatibility` configuration below apply to `openai-compatible` catalogs; native providers use their own protocol controls. For OpenRouter, see [manual setup and reasoning controls](#openrouter-manual-catalog). OpenAI-compatible extraction accepts only the configured compiled response mode (`reasoningContent`, `reasoning`, `reasoningText`, `knownFields`, or `none`) and normalizes accepted text to `ModelChunk.Reasoning`. `knownFields` mirrors Pi-compatible OpenAI-completions extraction by accepting the first non-empty `reasoning_content`, `reasoning`, or `reasoning_text` delta. Display reasoning is sanitized, bounded, transient process state. It is excluded from conversation, memory, evidence, hooks, telemetry, diagnostics, and SQLite; migration 7 removes historical `modelReasoningObserved` rows. The terminal shows only transient `THINKING` activity by default, removes it before completed output, and streams future reasoning chunks with the `Reasoning` semantic style only when `/thinking on` or the equivalent toggle enables streaming for the live session.

Catalogs without `reasoningCompatibility` retain the legacy request behavior exactly: reasoning-capable profiles emit `reasoning_effort` using the model-defined name (conventional names retain their lowercase wire spelling), unsupported requested levels clamp to `none`, and `[none]`-only profiles omit the property. Explicit compatibility opts into strict validation and rejects unsupported levels before network I/O.

For compatible endpoints that require reasoning to accompany assistant tool calls, explicitly set `reasoningCompatibility.supportsReasoningReplay` to `true` on that model. It defaults to `false`. The compatible adapter then retains the returned reasoning and sends it as `reasoning_content` with the original assistant tool calls during the active turn, in both the main conversation and child agents. This vendor field is not enabled for native OpenAI profiles. The configured response mode still determines which returned reasoning field is read. Set `reasoningCompatibility.replayField` to `reasoning` for endpoints such as Ollama that expect that assistant field; its default is `reasoning_content`. Extraction and replay fields are independent. Changing the replay field during an active retained tool turn is rejected; start a fresh turn.

The Codex adapter and replay-enabled OpenRouter adapter retain completed reasoning output items, including `encrypted_content` when returned, and replay the original items in output order alongside function calls and their results. Requesting encrypted reasoning does not guarantee that an endpoint returns it; responses without reasoning continue normally. Visible summaries are never substituted for opaque state. Anthropic retains its existing thinking, signature, and redacted-thinking replay.

Replay uses the bounded, in-memory active-turn response envelopes. Model/provider/credential changes and unauthorized history rewrites cannot reuse incompatible state. Accepted compaction releases responses belonging to removed exchanges and gives retained complete exchanges an exact host-authorized history binding; their opaque payloads and wire call identities remain unchanged. Failed candidates leave replay untouched, and turn completion releases all retained responses. Opaque payloads are excluded from ordinary logs and user-visible output. Deterministic protocol fixtures exercise these behaviors; they do not establish that a particular live backend or model returns replayable reasoning.

### Model configuration

Declare the model's own names in `supportedReasoningLevels` and choose a `defaultReasoningLevel` from that list. Threadsmith does not reject names because they are absent from a built-in enumeration; for example, `["none", "low", "medium", "xhigh"]` is valid. For selectable models, include `none` only when the model supports disabling reasoning. Add the version-1 `reasoningCompatibility` object to select a closed mode: `standardEffort`, `mappedEffort`, `chatTemplate`, `fixed`, `alwaysOn`, or `unsupported`. Response modes are `reasoningContent`, `reasoning`, `reasoningText`, `knownFields`, and `none`. Mapped effort requires a `levelMap` entry for every supported level; provider values are nonempty model-specific strings and may repeat across levels. Chat-template mode requires `chatTemplateKind` (`enableThinkingWithPreservation`, `thinkingWithEffort`, or `enableThinkingWithPreservationAndEffort`). Fixed mode requires `fixedRequestKind` (`thinkingEnvironmentBudget4096`); the typed `disableThinkingWithPreservation` shape is also available for an unsupported no-think profile. Arbitrary JSON additions and property names are not accepted.

Always-on and fixed models advertise only host level `none` because effort is not selectable; their effective capability reports `always on`. Unsupported models likewise advertise only `none` and use response mode `none`. Repository overrides cannot change an inherited compatibility mode/version under the same model identity.

```json
{
  "type": "openai-compatible",
  "id": "2cf1cbbe-ef74-454a-817b-79898ba6337f",
  "name": "qwen3",
  "modelId": "Qwen/Qwen3-32B",
  "contextWindow": 131072,
  "maximumOutputTokens": 8192,
  "capabilities": { "streaming": true, "toolCalls": false, "structuredOutput": true },
  "defaultReasoningLevel": "medium",
  "supportedReasoningLevels": [ "none", "low", "medium", "high" ],
  "reasoningCompatibility": {
    "schemaVersion": 1,
    "mode": "standardEffort",
    "responseMode": "reasoningContent"
  }
}
```

### Qwen3.8 thinking and effort

For Qwen3.8 deployments that accept `enable_thinking`, `preserve_thinking`, and `reasoning_effort` in `chat_template_kwargs`, select `enableThinkingWithPreservationAndEffort` on that model. This is an explicit per-model option; Threadsmith does not infer it from a model name or change other profiles. The existing `enableThinkingWithPreservation` shape sends only its two booleans, and `thinkingWithEffort` continues to send `thinking` plus mapped effort.

Set the model's `supportedReasoningLevels` to `["none", "low", "medium", "xhigh"]` and choose a default from that list. For a Qwen3.8 profile using response mode `reasoning`, its compatibility block is:

```json
"reasoningCompatibility": {
  "schemaVersion": 1,
  "mode": "chatTemplate",
  "responseMode": "reasoning",
  "chatTemplateKind": "enableThinkingWithPreservationAndEffort",
  "levelMap": {
    "none": "none",
    "low": "low",
    "medium": "medium",
    "xhigh": "xhigh"
  }
}
```

Keep the response mode appropriate to your endpoint. Both effort-bearing template shapes require a mapping for every supported level; mapped values are sent verbatim. This example includes `none` because the model can disable reasoning. Here, `low` sends `{"enable_thinking":true,"preserve_thinking":true,"reasoning_effort":"low"}` inside `chat_template_kwargs`. Selecting `none` disables thinking and sends the mapped `"none"` effort. No top-level `reasoning_effort` is added. Install or build a version supporting this selector before updating the configuration, then restart Threadsmith. The server's existing template must support these fields; this option does not replace its template.

### Interactive `/reasoning` command

In the interactive terminal, `/reasoning` reports the resolved model and whether control is selectable, always on, or unsupported. `/reasoning <level>` is accepted only for selectable models and only for a level advertised by that model's configuration. Always-on and unsupported models return an actionable non-selectable message. Switching profiles revalidates the shared preference and resets it to `none` when supported, or to the model's default level otherwise; switching back does not restore the former value.

Provider-catalog validation bounds are configurable with trusted `model:catalogLimits` settings. Anthropic provider entries also accept `resourceLimits` for stream, replay, discovery, and metadata limits. See [Resource limits](resource-limits.md) for the complete defaults and example; external protocol and model capabilities remain authoritative.

## Image input and output capabilities

Every model has independent `supportedInputContentTypes` and `supportedOutputContentTypes`. Omission means `"Text"`; `"Text, Image"` enables both named input kinds. Numeric flags, unknown names, empty sets and sets without Text are rejected. Do not infer image capability from a model name. OpenAI-compatible entries declare these fields in their existing `models` array; Anthropic exact `modelOverrides` can set `supportedInputContentTypes` to restrict explicitly discovered capabilities. Codex discovery consumes `input_modalities`; an older cached catalog is refreshed once within the existing bounded startup deadline, retaining its text-only models if refresh fails. Trusted `model.openAiCodex.models.<exact-model-id>.supportedInputContentTypes` can explicitly configure a Codex model. Repository configuration cannot change that trusted override.

```json
{
  "supportedInputContentTypes": "Text, Image",
  "supportedOutputContentTypes": "Text"
}
```

All compiled endpoints currently require output `Text`: no verified native image-generation response is implemented. Requesting Image output fails configuration validation. The host's generated-image artifact/export contract is tested with a deterministic provider; it does not imply live generation support.

Images use native high-detail Chat Completions image URLs containing transient data, Codex and OpenRouter Responses `input_image` content, and Anthropic base64 image blocks, including nested `tool_result` blocks. Codex supports image-bearing correlated function outputs. OpenRouter sends correlated textual `function_call_output` items followed by user-role image evidence after the tool-result batch. Chat endpoints that lack image-bearing tool results also receive correlated textual tool results followed by an adjacent user-role evidence message. The host labels this as tool evidence. PNG/JPEG bytes are resolved only at provider submission; persisted messages, identities and logs contain descriptors. Image contents cannot be redacted as text, so the selected profile must permit sensitive input. Capability checks repeat on every prepared request, including continuations and model changes; unsupported images cause an actionable failure.

Admission uses a deliberately conservative allowance: the greater of `2833 + 5667 × ceil(width/512) × ceil(height/512)` and `2048 + 3 × ceil(width/32) × ceil(height/32)`. This covers the documented 4o-mini high-detail tile schedule without assuming provider downscaling and patch-based accounting; it can reject large images earlier than an endpoint would. Base64 is transport data, never natural-language token input. The host separately caps encoded bytes/count; metadata/digests, dimensions, media type and ordering participate in request identity. Actual provider usage remains authoritative for reporting. Official protocol evidence and local validation limits are recorded in plan 120.

## OpenRouter (manual catalog)

The compiled `openrouter` provider uses `https://openrouter.ai/api/v1/responses` with the application-owned HTTP client and shared retry and transient-replay components. Its protocol adapter owns HTTP submission, status/error translation and request-deadline cancellation. It uses native Responses input/output items and SSE events without a provider SDK. OpenRouter models use the `upstreams` array below. Replace the former `upstream` and model-level `expectedProviderName` fields; keep model IDs, secrets, defaults and capability declarations. No API-mode setting is required. The endpoint is compiled; `baseUri` and `chatCompletionsPath` belong to the generic `openai-compatible` provider, whose protocol is unchanged even for an OpenRouter hostname. It requires a `secrets:` reference. It never discovers models, selects a default automatically, or executes upstream tools. Add a provider to the user catalog and select it with `/models`; delegated role assignments use the existing trusted catalog.

This is a configuration template, not a verified remote model recommendation. Replace the slug, upstream routing slug, returned provider name, limits, capabilities and prices with values verified for the intended endpoint. Do not enable features based only on a vendor prefix.

```json
{
  "type": "openrouter",
  "id": "router",
  "name": "OpenRouter",
  "secretKeyReference": "secrets:models:openrouter",
  "models": [{
    "type": "openrouter",
    "id": "c09555b1-7a77-47be-90f3-020587705959",
    "name": "Reviewed upstream model",
    "modelId": "vendor/exact-model",
    "contextWindow": 128000,
    "maximumOutputTokens": 8192,
    "requestOutputTokenReserve": 4096,
    "capabilities": { "streaming": true, "toolCalls": true, "structuredOutput": false },
    "supportedInputContentTypes": "text",
    "supportedOutputContentTypes": "text",
    "cost": { "inputPerMillionTokens": 3, "outputPerMillionTokens": 15 },
    "sensitiveDataPolicy": "prohibited",
    "intendedWorkloadClasses": [ "general", "planning", "review" ],
    "reasoningControl": "selectable",
    "supportedReasoningLevels": [ "none", "low", "high" ],
    "defaultReasoningLevel": "low",
    "effortMap": { "low": "low", "high": "high" },
    "supportsReasoningReplay": true,
    "upstreams": [
      { "provider": "azure", "expectedProviderName": "Azure" },
      { "provider": "openai", "expectedProviderName": "OpenAI" }
    ],
    "automaticPrefixCaching": false,
    "strictToolArguments": false,
    "jsonSchemaResponses": false,
    "parallelToolCalls": false,
    "seedSupported": false,
    "timeoutSeconds": 120,
    "maximumStreamedBytes": 16777216,
    "maximumToolCalls": 32,
    "retryMaxAttempts": 3,
    "retryDelayMilliseconds": 250
  }]
}
```

Store the token separately under `models.openrouter` in the existing user secret store. Never put the token in the provider catalog, command history, or model logs.

`reasoningControl` is `unsupported`, `alwaysOn`, or `selectable`. Unsupported and always-on profiles advertise only the host placeholder `none`; this placeholder does not disable intrinsic reasoning. Selectable profiles must map every enabled level using either `effortMap` or `reasoningBudgets`. A budget must be smaller than the actual output ceiling. Include `none` only when the upstream supports disabling reasoning. Display suppression remains independent: hidden display preserves private continuation data.

`upstreams` is an ordered, nonempty array of routing slugs and expected response display names. Slugs must be distinct without case; regional slugs can share a display name. The former scalar fields are rejected. Restart after catalog changes. Routing sends the same list in `order` and `only`, sets `require_parameters: true`, and enables `allow_fallbacks` only for multiple entries. One entry disables fallback. Omit the array only for unrestricted routing with private replay disabled. The exact model identity and any reported provider name must match the configuration; an absent provider field remains accepted without inventing an attribution. Repository overrides cannot change the allowed list on an inherited model.

OpenRouter owns fallback inside the list. The host does not lock a tool continuation to the first upstream. It preserves original reasoning items, signatures, encrypted content, order, and call IDs. Replay authority includes the entire configured list. Cross-upstream replay compatibility is an accepted assumption; it has not been verified by a live provider switch. Fallback cannot repair every failure after streamed output starts. Each upstream must support the declared parameters and capabilities. Dynamic routers and model variants remain excluded.

Tool-call batches use the shared host admission and execution pipeline for every OpenRouter upstream. `parallelToolCalls` declares support for the optional `parallel_tool_calls` request parameter; it does not control whether returned batches are accepted. Leave it `false` when an endpoint supports batches but does not advertise that parameter, so `require_parameters` does not exclude the route. Set it `true` only when the endpoint accepts the parameter. An explicit host request disallowing multiple calls still rejects a batch before any of its tools execute. The existing tool scheduler decides which admitted calls can execute concurrently.

Set `minimumCacheableTokens` only when the selected endpoint supports explicit prompt caching. The adapter advertises one explicit tail breakpoint, uses the host's stable-prefix admission, and moves that marker with the conversation. Responses input uses `prompt_cache_breakpoint: { "mode": "explicit" }` on an `input_text` block, never per-block `cache_control`. An image tail receives an empty text block to carry the boundary after the image. Automatic caching is separately declared and is not disabled by the explicit marker. Cache misses preserve the full request. OpenRouter context admission and display use the shared token estimate for messages, tools, image dimensions and retained output, plus a bounded framing allowance and any response-schema tokens. Serialized UTF-8 transport bytes are used for request identity, not as a token count. These remain estimates and can differ from provider-reported usage. The existing host cache affinity is sent as OpenRouter `session_id`. No Codex headers or `prompt_cache_key` are sent. Cache read/write counters remain unavailable when omitted. Configured prices provide conservative admission and estimates; `usage.cost` supplies a separate reported charge and provenance. Budgets use the greater of the estimate and reported charge.

Responses requests are stateless (`store: false`); the full authoritative history is sent each time, never a `previous_response_id`. Native `function_call`/`function_call_output` items preserve original call identities through the existing ordinal replay binding. Text-and-image input uses ordered `input_text` and `input_image` content; output remains text-only.

Structured reasoning preserves ordered Responses output items and detached unknown properties, including signatures and encrypted data, only in the active loop's bounded private replay state. Reasoning content and summary events are reconciled separately; only their text can be displayed. Native tools keep non-strict schemas unless the existing strict opt-in is enabled. Structured responses use `text.format`, and output ceilings use `max_output_tokens`. Tool calls are held until terminal status, final output items, stream completion, usage and invocation validation succeed. Switching, history rewriting, cancellation and completion follow existing replay invalidation. Interrupted signed exchanges cannot be recovered by repeating tool effects.

Remote compatibility is not established by fake HTTP fixtures. Before relying on a profile, run bounded plain chat, effort/off, hidden-display, two-tool-round, follow-up, image (if declared), cancellation, and warm/cold cache checks. Record exact model, routing slug, returned provider name, usage and charge observations without credentials or private reasoning. See the [reasoning](https://openrouter.ai/docs/guides/best-practices/reasoning-tokens), [streaming](https://openrouter.ai/docs/api_reference/streaming), [routing](https://openrouter.ai/docs/guides/routing/provider-selection), [caching](https://openrouter.ai/docs/guides/best-practices/prompt-caching), and [usage](https://openrouter.ai/docs/cookbook/administration/usage-accounting) contracts.

Text-only OpenRouter Responses that end with `incomplete_details.reason: "max_output_tokens"` retain available text, reconcile streamed prefixes with final text, and finish with `Length`. Incomplete tool argument envelopes are rejected as a whole. Orphaned XML tool parameters accompanying native calls also reject the batch, using the existing bounded invocation-correction path rather than aborting immediately. For OpenAI-compatible providers, an invalid JSON invocation accompanied by a length finish reason or reported usage reaching the requested output allowance is diagnosed as output exhaustion. The ordinary bounded correction tells the model to split work into smaller calls or smaller file edits; it does not rerun earlier successful edits. Complete valid tool arguments remain acceptable at the allowance. Upstream model failures retain their own terminal diagnostic; cumulative edit finalization does not relabel them as compiler failures.


## Provider failure details

OpenRouter, OpenAI-compatible, Anthropic, and Codex failures show the provider's sanitized message, followed by a readable metadata line when available (for example, `HTTP 403 · Code: invalid_request · Request ID: req-1`). The allowlist covers bounded scalar error codes/types, parameters, reported providers, and request/generation IDs; objects and unrelated fields are not displayed. Safe `x-request-id` or `request-id` headers remain available when the body cannot be read. No raw JSON is displayed. TUI diagnostics retain their classification label, such as `[TransientProvider]`, and the default warning (yellow) role. When no usable message is available, a short host explanation identifies the failure. The existing parent, child, headless, and raw exchange failure paths receive the safe exception message. Active credentials are removed, and configured dispatch applies the existing output sanitizer before logging. Private response output, reasoning items, other headers, cookies, and complete SDK exceptions are not copied.

HTTP error reads are bounded to 4096 bytes and a single 100 ms opportunistic waiting budget within the existing request deadline. The budget starts at the first asynchronous open or read and is shared by opening and all reads; partial progress does not restart it. Immediate bodies do not wait on a timer. Operations that ignore cancellation are abandoned, their late results are discarded, and late-opened streams are disposed. Bodies use an allowlist of explanatory text and safe identifiers (at most 128 characters each). Stream messages are limited to 4096 characters, including a `[message truncated]` marker. Unreadable or truncated bodies are marked in the diagnostic; a status-based fallback remains available. Chunked error bodies are read under the same bounds. A body that cannot arrive within the diagnostic budget shows `Error body: unavailable`; malformed or failed reads show `Error body: unreadable`, and oversized bodies show `Error body: truncated (omitted)`; its HTTP status and retry metadata remain authoritative. Caller cancellation remains cancellation.

OpenRouter Responses `provider_unavailable` and `provider_overloaded` errors use the existing bounded transient retry policy. Across all providers, recognized structured rate-limit, overload, and service-unavailable errors use the same busy notice and bounded exponential backoff. This includes Codex `server_is_overloaded` / `service_unavailable_error`, Anthropic `overloaded_error`, and HTTP 503/529. The notice is emitted once when a retry is scheduled; exhausted budgets and already-delivered response data still prevent replay. Available interrupted usage and charges survive retries. Visible answer or tool output prevents automatic replay; after exhaustion, the final safe provider rejection is shown. Earlier upstream failures are shown only if the provider reports them.
