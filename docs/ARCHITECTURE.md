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
  ├─ the virtual model (enabled, on the client's list)            404 model_not_found (the same answer for "does not exist" and "not yours")
  ├─ budgets: client, pair, model (the smallest first)            429 insufficient_quota
  ├─ rates:   pair, model, client (per minute, the smallest first) 429 rate_limit_exceeded + Retry-After
  ├─ messages = [base instructions] + [assistant prompt] + the caller's messages (its system message stays where it was)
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

## The platform contract and the engine API

`AiPlatform` describes MatAi for Mattiverse on MatPlatform (tiles, nine settings, a button) and supplies the values from the services; the settings go through
`SystemConfigService` like the Settings page. The engine API (`/api/v1`) is Mattiverse's dialect for engines: status, clients (upsert with `managedBy`, a key only when
made now), settings (`setupCompleted`). `MATAI_ADMIN_PASSWORD` seeds `admin` for a headless install.

## Security

- Cookie sessions live in SQLite and are checked on every request (a disabled person, a new password, MatIdentity's back-channel logout end them at once).
- Five wrong passwords or codes lock an account for five minutes; sign-in POSTs are limited per address.
- `X-Forwarded-*` count only from known proxies (they decide the address the limits count).
- A content security policy without inline script or style for every page; the pages have none (`WebUiTests`).
