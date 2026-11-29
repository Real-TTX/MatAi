# MatAi – architecture

How MatAi is built and why. For running it see the [README](../README.md); for working on it [CLAUDE.md](../CLAUDE.md).

## What it is

One container in front of the AI providers. Apps call it like OpenAI; people chat in it; visitors of a website ask its public assistants. Everything that decides
where a request goes, what it may cost and who may make it is in MatAi, so the apps only know three variables: `MATAI_URL`, `MATAI_KEY`, `MATAI_MODEL`.

## A request through the gateway

```
POST /v1/chat/completions   Authorization: Bearer mai-…   {"model": "default", "messages": [...], "stream": true}
  │
  ├─ the client of the key (hash lookup)                         401 invalid_api_key; 30 wrong keys a minute from one address: 429
  ├─ the name it asks for (on the client's list)                  404 model_not_found (the same answer for "does not exist" and "not yours")
  ├─ the routing policies, the first that matches                 403 model_not_allowed (refuse), or another virtual model (X-MatAi-Policy)
  ├─ the virtual model it ends up at (enabled, with a route)      404 / 503 model_not_configured
  ├─ budgets: client, pair, model (the smallest first)            429 insufficient_quota
  ├─ rates:   pair, model, client (per minute, the smallest first) 429 rate_limit_exceeded + Retry-After
  ├─ messages = [global] + [model's] + [app's instructions] + [assistant prompt] + the caller's messages (its system message stays where it was)
  ├─ parameters of the model (defaults, or locked), the tightest cap of the output (model, pair) on max_tokens / max_completion_tokens
  ├─ route 1 → route 2 → …   (a provider that fails, times out, rate-limits: the next one; a 400 is the request's fault and marks no profile)
  │      OpenAiAdapter (OpenAI, Mistral, Azure, compatible) · AnthropicAdapter · GeminiAdapter  — translated to OpenAI's answer and chunks
  └─ usage row (tokens, time, real model, cost from the price table) through the one writer; prompt and answer only with prompt logging
```

A stream can fall back only **before its first chunk**: until then MatAi has sent nothing, afterwards no other provider can continue the answer, so an error
ends the stream with an error event and `[DONE]`.

The answer names the virtual model as `model` (the app asked for it); `X-MatAi-Route` names the profile and the real model.

## Virtual models

A virtual model is a name and a policy: its route (profile + real model, then fallbacks), its kind (chat or embeddings, may read images), base instructions,
parameters, limits, and who may pick it in the chat. Renaming one follows everywhere it is known (client lists, pair limits, assistants). A fresh MatAi has the
five standard names without a route: they answer `503 model_not_configured` until an administrator gives them one, so an app that uses `default` gets a clear error,
not a wrong provider.

## Routing policies

The fallbacks of a virtual model answer *where does a request go when a provider fails*. A **policy** answers *which virtual model does this request get at all*:
an ordered list (`RoutingPolicy`, the page *Routing*), each with up to three conditions and an action.

| Condition | Matches when | Empty |
|---|---|---|
| App | the client's id is this one | any caller, also the chat and the assistants |
| Tag | the request (`X-MatAi-Tags: a, b`) or the client (*Clients*, *Tags*) has the tag | any |
| Model | the request asks for this virtual model | any |

The action is **Route** (the request continues as a request for the target virtual model: its routes and fallbacks, its instructions, its limits) or **Deny**
(`403 model_not_allowed`, recorded as nothing: no provider is asked). `PolicyService.Decide` is pure: the enabled policies in their order, the first whose every
condition holds decides, none: the request keeps its model. It is evaluated after the client's list (an app may only *ask* for what it may use; where a policy then
sends it is the administrator's decision) and before the limits (they are the target's). A policy names models by name; renaming a virtual model renames them in the
policies too. One level of policies on purpose: a target is not run through the policies again, so there are no loops to think about.

Examples: *everything tagged `private` goes to `local`* (a virtual model on Ollama), *the support app asking for `smart` gets `fast`*, *nobody may use `vision`
from the tag `public`*.

## Instructions

Four sources, each a system message of its own, in this order and before the caller's messages (`GatewayService.BuildMessages`): the **global** instructions of the
settings (`SystemConfig.BaseInstructions`: the house rules of every request), the **virtual model's** (what the model is for), the **app's** (`Client.Instructions`:
what MatAi knows about the calling app), an **assistant's** prompt. The caller's own system message stays and comes after them, so an app can always narrow but never
remove what the administrator put in front. The chat gets the global and the model's; a public assistant the global, the model's and its prompt.

## Limits

Three levels apply to an app's request – the **client**, the **virtual model** (all callers together) and the **pair** of both – plus the **assistant** and its
**visitor** for a public assistant. Budgets are tokens (in + out) of the calendar month, counted from the usage rows. Rates are fixed windows in memory
(`RateCounter`): all limits of a request are checked first and counted only when every one has room, so a refused request uses nothing up. MatAi runs as one process;
a restart forgets the current minute, which is harmless.

## Providers

`IProviderAdapter` has four calls: chat, stream (opens and throws before the first chunk when the provider refuses), embeddings, list models (the connection test).
OpenAI's request shape is the lingua franca inside MatAi:

- **OpenAI-like** providers get the request nearly as it came: the real model, `max_completion_tokens` for OpenAI and Azure (newer models refuse `max_tokens`),
  `stream_options.include_usage` (not for Mistral). Azure: `/openai/deployments/{deployment}/…?api-version=` with `api-key`.
- **Anthropic**: system messages → `system`; images → `image` blocks (base64 or URL); tools → `tools` with `input_schema`; assistant tool calls → `tool_use`;
  tool messages → `tool_result` in a user turn (turns of the same role are joined); the stream's events become OpenAI chunks (text, tool calls with their
  arguments in pieces, the finish reason, the usage). Anthropic needs `max_tokens`: 4096 unless the caller or the model says otherwise.
- **Gemini**: `systemInstruction`, roles `user`/`model`, `inlineData` (data URLs only), `functionCall` / `functionResponse` (the name found by the id of the call),
  the parameter schema cleaned of what Gemini does not know; `streamGenerateContent?alt=sse`; `batchEmbedContents`. The key goes in `x-goog-api-key`.

The HTTP client has no timeout of its own; the gateway cancels each attempt after the setting *Wait per provider* (opening a stream counts, reading it does not).

## Data

```
/data/matai.db              SQLite (WAL)
/data/config/system.json    the settings
/data/dataprotection-keys/  Data Protection: cookies, provider keys, TOTP secrets
```

- Profiles keep their key **encrypted** with Data Protection; losing the keys folder means entering the provider keys again (MatAi says so instead of failing).
- Clients keep the **SHA-256** of their key (238 random bits: a slow hash adds nothing, a fast one finds the client in one lookup). A key is shown once.
- Usage rows never hold content. They are written by **one writer** (`UsageWriter`): Microsoft.Data.Sqlite waits for a busy database by putting a thread to sleep,
  so many requests writing at once could starve the thread pool; the writer batches whatever is waiting into one transaction.
- Content and counts are deleted for real (prompt logs after their days, transcripts after their assistant's days, usage after its months), hourly by
  `MaintenanceWorker`; configuration rows are soft-deleted like in every Mat app.

## The chat

The page is server-rendered; sending, streaming, stopping and regenerating are `fetch` calls to `/chat/api` with the anti-forgery token of the page, answered as
server-sent events (`start`, `delta`, `done`, `error`). Stop is the browser aborting the request: the gateway sees the cancellation, records what was produced, and
the chat saves the partial answer marked as stopped. Answers are rendered from Markdown into **elements with text** (`matai.js`): no model output is ever parsed as
HTML, and links are only `http`, `https` or `mailto`.

## Public assistants

The visitor's conversation lives in their browser tab (`sessionStorage`) and goes along with each question; the server checks it (only `user` and `assistant`
text, the last one a question within the length, at most the configured number of messages) and keeps nothing unless the assistant keeps transcripts. Limits
count the address and a random cookie each, per minute and per day. Only MatAi's own pages may post (`Origin`); the widget is an iframe of the assistant's page
(`?embed=1`), which may be framed only by the allowed origins (`frame-ancestors`; every other page sends `X-Frame-Options: SAMEORIGIN`). The optional question is a
small sum whose answer travels protected in a token; the pass it gives is valid for a day.

## Bindings: `ai.openai`

MatAi is to AI what MatSMTP is to mail: the provider of a capability of the Mat platform (MatDesign docs/PLATFORM.md, contract 2). A **binding is a client** of the
gateway, made by `AiBindings` (an `IMatBindingHandler` of MatPlatform 2.4.0) through `ClientService.BindClientAsync`, so a bound app is a row on *Clients* like any
other: its models, limits, tags, instructions and usage are set there.

```
PUT /api/bindings/ai.openai/matcms        X-Api-Key: <MAT_API_KEY>
{ "version": 1, "managedBy": "matos",
  "consumer": { "id": "matcms", "name": "MatCMS", "url": "https://cms.example.com", "internalUrl": "http://matos-matcms-web:9101" },
  "provider": { "url": "https://ai.example.com", "internalUrl": "http://matos-matai-matai:2310" },
  "params": { "model": "fast" }, "renew": false }

200 { "variables": { "MATAI_URL": "http://matos-matai-matai:2310/v1", "MATAI_KEY": "mai-…", "MATAI_MODEL": "fast" } }
```

- **Values**: `url` (`MATAI_URL`) is where the consumer's *server* reaches the OpenAI-compatible API: the provider's internal address on the shared network, else
  `MAT_INTERNAL_URL`, its public address, the public address of the settings, the address of the request; always with `/v1` (the base address of the OpenAI SDKs).
  `key` (`MATAI_KEY`, a secret) only when the client is made or `renew` is set, otherwise `{"isSet": true}`. `model` (`MATAI_MODEL`) is the consumer's parameter
  `model`, else `default`.
- **A new client** may use every virtual model and has no limit: the administrator narrows it here. A rebind keeps all of that (only the name follows the consumer).
- **Ownership**: a client made on *Clients* (no `managedBy`) or by another broker is never taken over (`409`); `matos` and `mattiverse` (MatOS's earlier name and
  the mark of the engine API) are one owner. Unbinding removes only a client of the caller.
- **Without MatOS**: *Connections* (MatPlatform's shared page) lists the bound apps, renews a key, removes one, and *Connect an app by hand* makes a binding and shows
  its values once. The engine API `/api/v1/clients` stays for MatOS versions before the bindings; both write the same table.

## What MatOS needs

MatOS's broker (`BindingBroker`) is generic, so no MatAi code is needed there; what the MatOS repository needs is data and words:

1. **The catalog entry `matai.yml`**: web port **2310** (`ui.port`, `hostPort`; 2301 is MatNote's), the variables as now (`MATAI_API_KEY`, `MATAI_ADMIN_PASSWORD`,
   `MAT_API_KEY`, the `MATIDENTITY_*` of `identity.oidc`), `state` from `preview` to `beta` once the image `ghcr.io/real-ttx/matai` is published. MatAi's own
   `/api` says `provides: ai.openai`, so the broker finds it without a word in the entry.
2. **Consumers**: an app that wants AI names `consumes: - capability: ai.openai` (optional: true, `params: { model: fast }` when it wants another virtual model)
   in its catalog entry or its `/api`; it reads `MATAI_URL`, `MATAI_KEY`, `MATAI_MODEL` and works without them.
3. **`Capabilities.AiOpenAi = "ai.openai"`** next to the others in `CatalogModels.cs` (only for code and tests that name it). The old branch `feature/matai` (MatAi
   as a sixth engine with `ai: {}`, `AiLink` and `MatAiClient`) is superseded by the bindings. Points 1 and 3 are on MatOS's branch `feature/matai-ai-openai`
   (with a test that no two catalog entries publish the same host port).
4. **The first start installs MatAi** (the owner's decision, 2026-11-29), like MatSMTP but as an app (MatOS `SetupPlan.StartApps`, the line `app:matai`; not
   `core`, so an administrator may remove it). It asks no question there: no domain, no account; a provider key is entered in MatAi afterwards. The connection of
   the engines gives it its sign-in and its address; from then on the broker binds every app that consumes `ai.openai` to it. On MatOS's branch `feature/matai-ai-openai`.
5. **Adoption**: apps that an earlier Mattiverse connected through the engine API keep their client (`managedBy: mattiverse` is taken as MatOS's own).

## Agents and automations (later)

Not built yet; the gateway is shaped so that they need no second way to the providers:

- **An agent is a caller like an app**: it gets a **client** (its key, its allowed models, its budget and rate, its tags, its instructions), so every limit, policy,
  fallback and the usage per client apply to it unchanged. A bot framework such as **Hermes** or an **OpenClaw**-style assistant is pointed at `MATAI_URL` with its own
  key: it already speaks OpenAI, tools included (tool calls pass through every adapter today).
- **Agents inside MatAi** (planned entities `Agent`, `AgentRun`, `AgentStep`): a name, a virtual model, its instructions, a set of **tools**, a **trigger** (by hand, a
  schedule, a webhook, a message from another app) and a budget per run. A run is a loop *model → tool calls → results → model* through `GatewayService` with the
  agent's client, so its tokens land in the usage like any other; each step is kept (what was asked, which tool, what it returned) for the page of the run.
- **Tools** come from the other Mat apps, never from code that knows an app: a capability `ai.tools` (a key capability of the contract) through which an app offers
  tools as **MCP** (MatOS already has an MCP endpoint, `/mcp`, with personal access tokens), so an agent of MatAi can read a calendar of one app and file a ticket in
  another. A tool that changes something needs a **confirm** step (the same rule as MatOS's MCP tools) unless the administrator allows it for that agent.
- **Policies for agents**: the tag `agent` (and `agent:<name>`) is set on every request of a run, so the routing policies can give agents their own models without
  touching the apps.
- **Automations** are agents with a schedule and no person: a run that fails or hits its budget stops and is listed; nothing retries for ever. The **chat** is the
  agent's manual mode: a person in a conversation, the same tools offered when the virtual model may use them.

## The platform contract and the engine API

`AiPlatform` describes MatAi for MatOS on MatPlatform 2.4.0 (tiles, nine settings, a button; `provides: ai.openai`, `consumes: identity.oidc`, optional) and supplies the values from the services; the settings go through
`SystemConfigService` like the Settings page. The engine API (`/api/v1`) is MatOS's dialect for engines: status, clients (upsert with `managedBy`, a key only when
made now), settings (`setupCompleted`). `MATAI_ADMIN_PASSWORD` seeds `admin` for a headless install.

## Security

- Cookie sessions live in SQLite and are checked on every request (a disabled person, a new password, MatIdentity's back-channel logout end them at once).
- Five wrong passwords or codes lock an account for five minutes; sign-in POSTs are limited per address.
- `X-Forwarded-*` count only from known proxies (they decide the address the limits count).
- A content security policy without inline script or style for every page; the pages have none (`WebUiTests`).
