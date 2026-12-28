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
parameters, limits, and who may pick it in the chat. Renaming one follows everywhere it is known (client lists, pair limits, assistants, agents, policies, the
conversations and the model of new conversations); one that an agent, an assistant, a policy or the settings still name cannot be deleted (the page says which).
A fresh MatAi has the five standard names without a route: they answer `503 model_not_configured` until an administrator gives them one, so an app that uses
`default` gets a clear error, not a wrong provider.

**Choosing a model.** The route form never drops a row silently: only the untouched row (no profile, no model; a new row chooses no profile) is left out, a
profile without a model is an error, and a model saved without a route says so (also on its page). The model of a route is a list of the chosen profile's
models: the page asks `/Models/Edit?handler=ProfileModels&profile=&kind=` (`ProfileService.ModelsAsync`: the provider's list, with a timeout of at most
10 s, kept ten minutes, a failure one minute, never marking the profile; suited to the kind by `ProfileService.ForKind`), refills it when the profile or the
kind changes (`js/matai.js`), and *Another name …* opens the field for a name the provider does not list. For a chat model the list leaves out what cannot chat
(embeddings, speech, pictures, moderation, OpenAI's completion-only babbage / davinci / *-instruct, realtime, computer-use; Gemini lists only what answers
`generateContent` or `embedContent`). The form **chooses a model by itself only when the server names one** (`preferred`): a ChatGPT account's own list, whose
first entry is what the plan offers; a key's provider lists alphabetically (babbage-002 first for OpenAI), so the list says *Choose a model …*. Azure OpenAI
gets no list (its `/models` names base models, a route names a deployment): the field with a note. A ChatGPT account that lists no models (not connected yet,
or the undocumented `/models` changed) gets `ChatGptAccount.SuggestedModels`, the slugs of the Codex CLI, plain models first, marked as suggestions and never
chosen by the form. A route that names a model the list does not have keeps it in the field with a warning under it; the page of a model also warns about a
route through a connected ChatGPT account to a model the account does not offer (an old `gpt-4o-mini`: the backend refuses it). The profile select names each
profile's kind and why it would not answer (*off*, *not connected*); an embedding model cannot route to a ChatGPT account (it has no embeddings). A profile's
page, once the profile can answer, routes every enabled chat model without a route to it with one of its models (`VirtualModelService.RouteUnroutedAsync`; on
a fresh MatAi: default, fast, smart, vision) and links to a new model with it (`/Models/Edit?profile=&model=`).

*Test* of a ChatGPT account asks the backend's `/models`: a 401/403 is a refused sign-in (marked), not reached is a failure (marked), another 4xx means the
sign-in works and only the undocumented list changed (passed, an earlier mark cleared, the routes use the suggestions), 429 and 5xx fail the test without a
mark (the calls may still work).

A model cannot be deleted while an agent, an assistant, the model of new conversations or a policy that **routes to it** names it; a policy that only matches
the name keeps working without it (the gateway applies the policies before it looks the model up). An assistant keeps the model as the model spells it, so a
rename follows.

A model **answers** (`VirtualModelService.IsUsable`) when it is on and one route goes through a profile that is on and, for an account, connected. The chat offers
only those; every other select of virtual models (agents, assistants, the model of new conversations, policies, clients) lists them all with what a model lacks
(`ModelChoice`, `_ModelOptions`), a new agent or assistant starts on `default` only when it answers, and the model of new conversations must be a chat model
(the page and `PUT /api/configure`, whose field stays text: MatPlatform's definition depends only on the language, so a select of the actual models needs
options from the values in MatDesign's MatPlatform first). Routes whose profiles are all off answer 503
`model_not_configured` with that reason.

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

**A PDF** in a message is OpenAI's `file` part (`{"type":"file","file":{"filename","file_data":"data:application/pdf;base64,…"}}`, read once in `ContentParts`). OpenAI
and Azure get it as it is, Anthropic a base64 `document` block, Gemini `inlineData`, a ChatGPT account `input_file`; Mistral, Ollama and compatible servers get a
sentence in its place (the request itself stays whole, so the next route may still read it). Any other type is a 400 in words; a `file_id` works only at OpenAI and
Azure. Whether the Codex backend and older Azure api-versions take the part is not documented: a refusal there is the provider's 400. The prompt log keeps of a
picture or a PDF only its type and size (`ContentParts.WithoutData`).

The HTTP client has no timeout of its own; the gateway cancels each attempt after the setting *Wait per provider* (opening a stream counts, reading it does not).

## A ChatGPT account

A profile of the kind **ChatGPT account** uses a person's ChatGPT plan (Plus, Pro, Business …) instead of an API key. It has neither an address nor a key: it is
connected by signing in, the way OpenAI's Codex CLI does. Taken over from MatCMS Cloud (`MatCMS.Shared/Ai/ChatGptAccount.cs` in the MatCMS monorepo): the device
flow, the public client id of the Codex CLI, the traps of the tokens, the headers of the backend. MatAi's own: the tokens live on the profile, the calls speak
OpenAI's chat completions with tools and streams (MatCMS only sends text), a worker renews the sign-in, and everything is in English.

- **The sign-in** (`Providers/ChatGpt/ChatGptAccount`): *Connect* on the profile's page asks `auth.openai.com/api/accounts/deviceauth/usercode` for a code; the
  page shows it with a button to `auth.openai.com/codex/device`, a copy button and a countdown (15 minutes). The page then asks MatAi for the state
  (`?handler=Account`); MatAi asks OpenAI (`…/deviceauth/token`) **at most once per interval** (OpenAI's, at least 3 s) however often the page asks. 403/404 is
  "not yet", 429 waits longer, anything else ends the sign-in with a sentence. Once confirmed, the authorization code and its verifier are exchanged at
  `/oauth/token` for the id, access and refresh tokens; the expiry, the account id and the plan come from the claims, the email from the id token (shown, never
  checked: the tokens came straight from OpenAI over TLS). A reload in the middle shows the code that is still valid; *Cancel* drops it.
- **Where the tokens are**: one JSON document, encrypted with Data Protection, in `Profile.AccountProtected` (migration `ChatGptAccount`). Only
  `ChatGptAccounts` reads and writes it, in a scope of its own (a renewal never saves a request's changes, and is never cancelled half-way: a used refresh token
  is gone). No page, JSON answer, activity line or log line carries a token (tests hold it); the log names the profile id only.
- **Renewal**: the access token is renewed when it expires within two minutes, by the request that needs it; `ChatGptRefreshWorker` renews every ten minutes
  a token that expires within a quarter of an hour, and one that was not renewed for a week (a refresh token that is used now and then stays alive). Refresh
  tokens **rotate and may be used once**: one lock per profile (`ChatGptLoginState`), the document is read again inside it, a caller that waited takes the
  token the first one got. A refusal (401, 403, `invalid_grant`, `refresh_token_reused`, …) makes the sign-in **dead**: the refresh token is wiped, never sent
  again, the profile is marked failing with the message (*connect it again under Profiles → name*; for a reused token: *another client used the sign-in*, e.g.
  the Codex CLI with the same tokens). A passing failure (network, 5xx, 429) keeps the sign-in; a token still valid for a while carries the call.
- **The calls** (`ChatGptAdapter`): the Responses API of `chatgpt.com/backend-api/codex/responses` with `Authorization`, `ChatGPT-Account-ID`,
  `originator: matai`, MatAi's own `User-Agent` (OpenAI's edge answers 530 to a library's default) and `OpenAI-Beta: responses=experimental`. The backend
  insists on `stream: true` and `store: false` and takes no sampling or length parameters (they are dropped). System and developer messages become
  `instructions` (a neutral one when there are none; only instructions become the task), the rest `input` items: `input_text`, `input_image` and `input_file`,
  `output_text`, `function_call` and `function_call_output`; tools become function tools, `tool_choice`, `response_format` → `text.format`,
  `reasoning_effort` → `reasoning.effort`. JSON mode (`json_object`) is refused unless a message of the `input` says "json", and apps say it in the system
  message, which is not in the `input` here: when no message of the person says it, a short developer message in front does. The event stream comes back as OpenAI's chunks (text, tool calls with their arguments in pieces or whole, the finish
  reason, the usage); a non-streamed request is the stream collected. The first chunk goes out only with the first content, so a failure before it still lets
  the gateway try the next route; an answer counts only once `response.completed` arrived. A 401 gets one forced renewal and one more try.
- **Limits and errors**: the plan's usage limit (429 `usage_limit_reached`, also inside the stream) says when it resets (*It resets in 1 h 30 min*) and is not
  the request's fault: the profile is marked failing and the **next route** of the virtual model answers. A model the account does not offer is the request's
  fault (400). There are **no embeddings** (400: route the embedding model to a profile with a key). The usage is recorded with **cost 0**: the plan pays, the
  API's price list does not apply.
- **Models**: `GET /models` of the backend (only those it lists as `list`), kept ten minutes, a failure one minute; shown on the profile's card and by *Test*,
  and offered by the route form. The call is not documented: when it fails while the sign-in works, *Test* still passes (the calls do not depend on it) and the
  profile is not marked; a list failure counts as the account's fault (401) only when the backend answered 401/403. Without a list the route form suggests the
  slugs of the Codex CLI (`ChatGptAccount.SuggestedModels`: `gpt-5.2-codex`, `gpt-5.2`, `gpt-5.1-codex-max`, …, `gpt-5`); the plan may not offer every one.
  The model of a route is the slug (`gpt-5` …), like any provider's real model, so the account takes part in the routes, fallbacks, policies, instructions,
  limits, the chat, the agents, the automations and every app bound through `ai.openai`.
- **Disconnect** forgets the sign-in (OpenAI offers no revocation for this client). Changing the profile to another kind or deleting it wipes the sign-in too.
- The addresses are OpenAI's; `MatAi__ChatGpt__Issuer`, `__BackendBase` and `__MinPollSeconds` exist only so the tests and the browser check point MatAi at a
  stand-in. OpenAI does not document this way in: if it changes the client id or the backend, the sign-in stops and a profile with an API key is the way out.

## Data

```
/data/matai.db              SQLite (WAL)
/data/config/system.json    the settings
/data/files/<xx>/<key>      the files of the chat (random names), beside each its text (.text) and a picture's two variants (.model, .thumb)
/data/dataprotection-keys/  Data Protection: cookies, provider keys, TOTP secrets
```

- Profiles keep their key **encrypted** with Data Protection; losing the keys folder means entering the provider keys again (MatAi says so instead of failing).
  The sign-in of a ChatGPT account is encrypted the same way (`AccountProtected`); without the keys it counts as not connected and is connected again.
- Clients keep the **SHA-256** of their key (238 random bits: a slow hash adds nothing, a fast one finds the client in one lookup). A key is shown once.
- Usage rows never hold content. They are written by **one writer** (`UsageWriter`): Microsoft.Data.Sqlite waits for a busy database by putting a thread to sleep,
  so many requests writing at once could starve the thread pool; the writer batches whatever is waiting into one transaction.
- Content and counts are deleted for real (prompt logs after their days, transcripts after their assistant's days, usage after its months), hourly by
  `MaintenanceWorker`; configuration rows are soft-deleted like in every Mat app.

## The chat: AI Chat

The chat is **AI Chat**, **MatAi's start page** as in ChatGPT or Claude (since 2026-12-05): `/` (also `/Chat` and `/chat`, old links keep working; the overview of
the gateway is the administrators' `/Overview`, MatAi's own icon on MatOS's home screen opens it, and while the chat is off an administrator's `/` goes there).
Since 2026-12-06 it is **in MatAi's shell** (MatUi, MatAi's accent and look; the owner: "Design sollte schon alles MatUI sein"), with the content of ChatGPT or
Claude. Its icon on MatOS's home screen (`img/chat.svg`, see "The platform contract") stays.

- **The menus are a switcher** (MatDesign SHELL-15, at the foot of the menu above the person, `Navigation.Sets`): **Chat** for everyone, **Agents** (agents,
  automations, connectors, the tool log) and **Administration** (the overview, the gateway, the public assistants, people, activity, connections, settings) for an
  administrator; the address decides which one is shown (`Navigation.SetOf`: the chat and the account are the chat's), a menu with a warning (failing profiles,
  runs that wait) puts a dot on the switcher. A person who is no administrator has only the chat's menu and no switcher.
- **The past chats are the chat's menu** (`Pages/Shared/_ChatNav`, on every page): *New chat* as its main action (SHELL-19), a search, then the chats, pinned first
  (in the order they were pinned, `Conversation.PinnedUtc`), then the newest; the script groups them by the browser's day (Pinned, Today, Yesterday, Previous 7
  days, Previous 30 days, then by month: the server sends the time in UTC, `data-when`), filters them by their name, and renames, pins and deletes through
  `/chat/api/rename|pin|delete` (JSON, the person's own chats only; delete asks first; the menu `chat-item-menu` is drawn by `_Layout`). Each group is a heading
  over a list of its own. On a phone the menu is MatUi's drawer behind the burger. The title of the chat is the breadcrumb (`#chat-title`), *New chat* and an
  agent's name are at the right of the top bar.
- **The conversation** fills the height and scrolls on its own; it opens at the newest message and follows a streaming answer while the person is at its end. Only the
  person going up stops that (a growing answer never does), and "Jump to latest" then appears. A view that gets smaller (a growing composer, the keyboard of a
  phone) keeps the end in view. A live region says how an answer ended: complete, stopped or the error; for an agent also that a step waits for approval.
- **The composer** is always at the bottom: it grows with the text, Enter sends and Shift+Enter is a new line (on a touch screen Enter is a new line and the button
  sends), Stop while it answers, the model and (for a new chat) the assistant (a plain chat or one of the person's agents) as compact pickers, files
  (attach, paste or drop; "Files" below), and starters in an empty chat.
- **Messages**: copy on each, Answer again on the last answer, Edit on the last question (`/chat/api/edit`: the question and everything after it are replaced, its files
  stay; not with an agent, whose tools may have changed things; the screen changes only once the server took the change, a refusal leaves the field open with
  the reason), code blocks with their language and a copy button, an agent's tool calls as cards that fold.

While the chat is switched off in the settings, send, regenerate and edit refuse. Sending, streaming, stopping, regenerating and editing are `fetch` calls to `/chat/api` with the anti-forgery token of the page, answered as server-sent events
(`start`, `delta`, `done`, `error`). Stop is the browser aborting the request: the gateway sees the cancellation, records what was produced, and the chat saves the
partial answer marked as stopped. Answers are rendered from Markdown into **elements with text** (`matai.js`): no model output is ever parsed as HTML, and links are
only `http`, `https` or `mailto`. In the window of MatOS's home screen the page is framed by MatOS's origin (`MAT_FRAME_ANCESTORS`, MatPlatform).

## Files

A person attaches files to a question, a tool brings some in, an agent makes some. `ChatFileService` keeps them: a row (`ChatFile`: person, conversation, message, name,
type, size, hash, source) and the bytes in `<data>/files` under a random key.

- **Upload before the question**: `POST /chat/api/files` (multipart, read as it comes) keeps each file or refuses it with a sentence; the question names the ids
  (`send {files:[…]}`), an upload nobody sends goes after a day, `/chat/api/files/delete` takes one back. The caps: 25 MB a file, 10 files a question, 1 GB a person, counted as it lies on the disk
  (`ChatFile.Stored`: the file, its text, its pictures). The files of a person's **automation runs** have 1 GB of their own: when it is full, the oldest files of ended runs go.
- **The type comes from the bytes** (`FileTypes`), never from the name or the sender. Pictures (PNG, JPEG, WebP, GIF, BMP) are decoded once (at most 60 megapixels, one
  at a time) into a picture for the model (at most 2048 px, upright, encoded again: no EXIF, no place) and a thumbnail. HEIC, AVIF and TIFF are refused with a sentence.
- **The text** (`FileText`): PDF, docx, xlsx, pptx, odt, ods, odp, eml, HTML and text, at most 2 million characters, with caps on what a zip may unpack to, its entries, the
  pages and the time. Whatever needs a parser (all but plain text) is read in a **process of its own** (`FileReader`: `MatAi.Web.dll --read-file …`, a heap of at most 400 MB,
  30 s, without MatAi's environment, two at a time): a small file that unpacks or nests without end costs that process, never the site. A broken or protected file is kept without
  text and says why (`TextNote`); a PDF without any text counts as a **scan**, one with some pages that are only pictures names them (`PicturePages`).
- **The request** (`ConversationContext`): a picture as an `image_url` part (the newest 10, only for a model that reads images), a text between `<file id name>` marks (60 000
  characters a file, 120 000 together: the newest question first, its files share the room), a scan as OpenAI's `file` part (20 MB together), a PDF with some scanned pages as both; what
  is left out leaves a note, also the files of messages that are not sent any more, and the page says when a question's files were cut. The last 40 messages are sent; an agent's
  turn that is longer keeps its question in front of its last steps. A `tool` message is text only,
  so the pictures of a step's tools follow after its last result in a message of their own. A question with a picture for a model that sees none is refused by name.
- **An agent** with *Files* on has `file_list`, `file_read` (in pieces), `file_view` (when its model reads images) and `file_create` (text formats, at most 1 MB, always a new
  file). They reach the files of the conversation only and run without asking (`ToolRules.File`), except with *Ask before every tool*. A connector gets the same files as
  `ToolContext.Files` (`IToolFiles`), names what it brought in `ToolOutcome.Files`, and its approval may show the files a call names (`IConnector.Plan` with the files).
  `IAutomationAttachments` brings the attachments of the message that starts an automation into its first question.
- **The page** uploads one file after the other as soon as it is attached (the paperclip, a drop anywhere, paste), so their order stays; Send waits for them. What fails stays as
  a chip with the reason. A picture the server cannot open (HEIC, AVIF) becomes a JPEG in a browser that can open it. Before sending, the page names the models that see
  when the chosen one does not (a picture, a scan); a question the server refuses or that does not reach it goes back into the composer with its files.
- **Reading them** (`/chat/files/{id}`, `/view`, `/thumb`): the person's own; an administrator also those of an automation's run. Only raster pictures are shown in the browser,
  anything else is a download (HTML, SVG and scripts as plain bytes), every answer with `nosniff` and the policy `sandbox; default-src 'none'`.
- **Deleting is real**: with the chat, the question that is replaced (its own files move to the new version), the person, the run's transcript; the cleanup also removes
  rows without a conversation and bytes without a row.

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
   `MAT_API_KEY`, the `MATIDENTITY_*` of `identity.oidc`, the `MATSMTP_*` of `mail.smtp` for the reports of the automations, `MAT_PUBLIC_URL` for their links), `state` from `preview` to `beta` once the image `ghcr.io/real-ttx/matai` is published. MatAi's own
   `/api` says `provides: ai.openai, ai.tools`, so the broker finds it without a word in the entry.
2. **Consumers**: an app that wants AI names `consumes: - capability: ai.openai` (optional: true, `params: { model: fast }` when it wants another virtual model)
   in its catalog entry or its `/api`; it reads `MATAI_URL`, `MATAI_KEY`, `MATAI_MODEL` and works without them.
3. **`Capabilities.AiOpenAi = "ai.openai"`** next to the others in `CatalogModels.cs` (only for code and tests that name it). The old branch `feature/matai` (MatAi
   as a sixth engine with `ai: {}`, `AiLink` and `MatAiClient`) is superseded by the bindings. Points 1 and 3 are on MatOS's branch `feature/matai-ai-openai`
   (with a test that no two catalog entries publish the same host port).
4. **The first start installs MatAi** (the owner's decision, 2026-11-29), like MatSMTP but as an app (MatOS `SetupPlan.StartApps`, the line `app:matai`; not
   `core`, so an administrator may remove it). It asks no question there: no domain, no account; a provider key is entered in MatAi afterwards. The connection of
   the engines gives it its sign-in and its address; from then on the broker binds every app that consumes `ai.openai` to it. On MatOS's branch `feature/matai-ai-openai`.
5. **Adoption**: apps that an earlier Mattiverse connected through the engine API keep their client (`managedBy: mattiverse` is taken as MatOS's own).

## Agents

An agent is a name, a virtual model, its instructions and the credentials it **may use**; a person talks to it in the chat (`Pages/Agents`, `Core/Agents`). Built
2026-11-29 on the owner's request ("keys stored, so it can manage the servers over SSH, as part of an agent").

- **The vault** (`Credential`, `CredentialService`): an **SSH key** (made in MatAi as **ed25519** with BouncyCastle and written in OpenSSH's own format,
  `SshKeys`, or a pasted OpenSSH/PEM/PuTTY key with its passphrase), an **SSH password**, an **API token** (a base address, the header, the scheme) and an
  **MCP server** (its endpoint, an optional bearer token). The secret is encrypted with Data Protection (`ISecretProtector`) on save and decrypted only by a tool
  that runs (`UnlockAsync`, which also checks the grant); a page never gets it back, an empty field keeps it. The public key of an SSH key is shown. The first host
  key a server shows is **pinned** (`HostKey`); a server that shows another one is refused until a person forgets the pinned key. Deleting a credential ends every
  grant at once and wipes the secret; the row stays for the log. A generic secret that a tool could not use without the model seeing it is not offered.
- **Grants** (`AgentCredential`): least privilege. The tools of an agent are built from its grants only (`AgentRunner.ToolBoxAsync`): SSH credentials give
  `ssh_exec` and `ssh_read_file` (the servers as an enum of names, with their notes), API tokens `http_request` (the APIs as an enum), an MCP server the tools it
  lists (`<server>__<tool>`, with their own schemas). A call that names something not granted is **refused**; the grant is checked again when the tool runs.
- **A turn** (`AgentRunner.RunAsync`): the conversation with a preamble (who the agent is, how its tools behave) → the gateway as `GatewayCaller.ForAgent` (the
  tags `agent`, `agent:<name>`, the agent's instructions after the global and the model's ones, every limit and policy, the usage with `UsageSource.Agent` and the
  agent's id) → the model's tool calls, saved as an answer with `ToolCalls` → each call decided and run in order → the results as `tool` messages → the model
  again, until it answers without tools, a call waits, or the agent's **steps** are used up. The model is called without streaming in a turn; the page gets the
  steps as events (`text`, `tool`, `approval`, `notice`, `done`, `error`).
- **The rules** (`ToolRules`, pure, unit-tested): a **read** runs (a file over SFTP, an HTTP `GET`/`HEAD`, an MCP tool whose server says `readOnlyHint`). A
  **command** runs without asking only when it matches a pattern of the agent's **allowed commands** (`*` is any text); a command that **changes something**
  (`rm`, `sudo`, `systemctl restart`, `docker rm`, `git push`, `find -delete`, `sort -o`, `journalctl --vacuum-time=`, `nc` …) runs only when a line of the
  list names it **exactly**. A **pipe or chain** (`|`, `&&`, `||`, `;` outside quotes) runs when **every part** is on the list and none changes something (an
  audit greps and counts); a redirection, a background job, a substitution or a second line always waits (`Segments`). An HTTP change runs when the list has `METHOD /path`;
  `DELETE` and a tool whose server says `destructiveHint` always wait. *Ask before every tool* makes everything wait. A path that leaves the token's base address
  (another host, `..`, an encoded slash) is **refused**; the HTTP client never follows a redirect (a header token must not travel).
- **Approve or deny** (`DecideAsync`, `POST /chat/api/decide`): a waiting call is a `ToolRun` with the state *Waiting*; only the person of the conversation
  decides, once (the claim is one conditional update). Approved, it runs and the turn goes on; denied, the model reads that a person said no. A new question while
  a call waits **drops** it (it never runs, and the model's calls are all answered, so the conversation stays valid). Regenerate is off for an agent's
  conversation: its tools may have changed things.
- **Running a tool**: SSH through SSH.NET (`SshNetRunner`: key or password, a timeout for the whole call, stdout and stderr read as they come and cut at the
  agent's **output limit**, a command that writes more is stopped), a file over SFTP, HTTP with the token in its header (`HttpToolRunner`), MCP through the
  official C# SDK over Streamable HTTP (`McpConnector`, a connection per call). A tool that started runs to its end or its timeout even when the person leaves
  the page. Every call is in the **tool log** (`ToolRun`: agent, person, conversation, tool, credential, target, input, arguments, state, reason, who decided and
  when, exit code, output, duration), kept 365 days (`MaintenanceWorker`), and counts a use on its credential.
- **Who may talk to an agent**: administrators (the default) or everyone who may chat (`Agent.Access`); the pages of the vault, the agents and the log are the
  administrators'. A person sees the outputs of their own conversation.
- **MatOS as a tool source**: MatOS's MCP endpoint (`/mcp`, its tools over apps, backups, updates) reaches the vault by itself through **`ai.tools`** (below):
  an agent it is granted to gets MatOS's read tools without asking and its changes behind the approval. It can still be entered by hand with a personal access
  token of MatOS; then MatOS's own rule (a destructive tool wants `confirm: true`) stays, and such a tool may be approved twice (MatAi's step, then the model's
  second call). MatOS's nodes keep their SSH keys in MatDock; MatAi's vault is for agents and knows nothing of MatOS.

## ai.tools

The capability through which an app's **MCP server** reaches the vault without a typed token (MatDesign docs/PLATFORM.md "ai.tools", built 2026-11-29). MatAi
**provides** it; the consumer is the app with the tools (MatOS binds its own `/mcp`, an app names `consumes: - capability: ai.tools`).

- **A binding is a credential** *MCP server* (`Platform/AiToolBindings`, `CredentialService.BindToolsAsync`): its name is the consumer id (`matos`, so its tools
  are `matos__<tool>`), its address the consumer's internal address with the parameter `path` (default `/mcp`; a plain path, no `..`, no query), `BoundTo` and
  `ManagedBy` say whose it is. MatAi makes the token (`mat-tools-` and 43 random characters, encrypted like every secret) when the binding is new or renewed and
  answers it once as `MAT_AI_TOOLS_KEY` (with `MAT_AI_TOOLS_URL` and `_INTERNAL_URL`, MatAi's addresses; a key capability, so MatPlatform needed no change);
  the consumer's MCP server accepts it as the bearer token. A rebind keeps the key and follows a new address.
- **Fixed while the binding lasts**: a person changes only the note; the name, the address and the token stay the binding's, and *Delete* is not offered (the
  credential goes when the broker or the Connections area removes the binding, with every grant). A credential of the same name that a person made, or another
  broker's, is not taken over (`409`, the message says what to do).
- **Least privilege stays**: a binding gives no agent anything. An administrator grants `matos` to the agents that may use MatOS (*Agents*), and the rules of
  the tools stay as they are: a `readOnlyHint` tool runs, every `destructiveHint` tool waits for a person (the agent's allowed list cannot change that). This is
  the promise the consumer relies on: MatOS takes MatAi's approval as the person's and asks no `confirm: true` of it. MatOS treats the key as an administrator
  that is no person; who asked is in MatAi's tool log.
- **Who is asking**: a call of a tool says for whom it is, so that an app whose people have different rights (MatBi) can answer with the rights of that person. Two headers
  beside the token: `X-Mat-Person`, the person's number in this MatAi, and `X-Mat-Person-Subject`, their subject at MatIdentity, only when the account is linked with it
  (`McpPerson`, `McpConnector`). No name and no e-mail address: people change their own address on their account page, so it proves nothing. Only a **bound** app gets them,
  never a server somebody has entered. In the chat it is the signed-in person, in an automation its owner; a run that a **mail or a WhatsApp message** started names nobody, because
  the one who asks is the sender. An account that was removed or switched off is nobody either. Listing the tools names nobody. An app that needs no person ignores the headers.

## Automations

An automation is an agent with a **task** and no person in the chat (`Core/Automations`, `Pages/Automations`). Built 2026-11-29; the owner's first wish was a
**weekly security audit** of the servers whose SSH keys are in the vault.

- **When it runs** (`AutomationSchedule`, pure, unit-tested): by hand (*Run now*), every so many minutes (at least 5), daily or weekly at a time of its **time zone**
  (a time in the spring gap runs after it, a time that exists twice runs the first time), and on its **webhook**. An interval counts from the moment it ran: a
  schedule missed while MatAi was down runs once, never as a backlog. `NextRunUtc` is planned on save and after each start.
- **The webhook** (`AutomationHooks`, `POST /hooks/automations/{id}`): the automation's own token (`mah-…`, made on its page and shown once, kept as SHA-256),
  as `Authorization: Bearer` or `X-MatAi-Token`; the body (text, or `{"input": "…"}`, at most 16,000 characters) is added below the task as the run's input.
  `202` with the run's id, `401` for a wrong token, `404` without a webhook, `409` while a run is open; limited per address like the public assistants. This is
  how another app sends a message (a monitor's alert, a script).
- **A run** (`AutomationService.ExecuteAsync`, the `AutomationWorker`): one at a time, from a queue; an automation never has two open runs. The run is the agent's
  turn (`AgentRunner.RunAsync` with `TurnOptions`) on a conversation of the **owner** (the administrator who made it) that the chat does not list
  (`Conversation.AutomationId`), with the tags `automation` and `automation:<name>` (and the agent's), a preamble that says nobody reads along, and a
  **token budget** for all its steps. It ends **Done** (the agent's last answer is the report), **Waiting**, **Out of tokens**, **Out of steps**, **Failed** or
  **Stopped**; nothing retries by itself. After a restart a run that was running is *Stopped* (its open calls dropped) and a queued one is queued again.
- **Nobody to approve**: a call that would wait **stops the run** (*Waits for approval*, a badge on *Automations* in the menu). An administrator approves or denies it
  on the run's page (`DecideAsync`, recorded as theirs in the log, for the owner); the worker carries it out and the run goes on with the budget it has left.
  *Stop* drops the waiting call. To let an audit run unattended, its agent gets the **read-only commands of an audit** on its list (`AutomationTemplates.AuditCommands`,
  a button on the agent's page: exact lines for programs that could change something with other arguments, patterns for the ones that only read; `awk` is not
  on it, it can run commands); anything else still stops the run.
- **The template** *Weekly security audit* (`?template=audit`): Mondays at 06:00, a task that asks for updates, listening ports, the SSH settings, failed logins
  and sudo use, login users, set-uid and world-writable files, disk space, containers and the firewall, read-only, with a report per server, most urgent first.
- **The report by mail** (since 2026-11-29): an automation mails *after every run* or *only when a run fails, runs out or waits*, to up to ten addresses
  (a new one: its maker's, once MatAi can mail). The mail (`AutomationReport`, pure, unit-tested) is plain text: the state, the times in the automation's time
  zone, tokens and tool calls, the call a waiting run waits for (and why), the report (Markdown, as it is), and the link to the run's page (the setting *Public
  address*, else `MAT_PUBLIC_URL` that MatOS gives). A run a person stopped mails nothing. It goes out through **MatSMTP**: MatAi consumes `mail.smtp`
  (optional, its `/api` says so), MatOS binds it as for every mail app (a relay user, `MATSMTP_*`, the sender `matai@<domain>`); `Core/Mail` sends with
  MailKit, one connection per mail, 15 s a step. A mail that does not go out never fails the run: the run says why (*Not mailed: …*), and its page has *Mail the
  report* / *Mail it again*. Without MatSMTP the form says so and the report stays on the run's page.

Since 2026-12-05 an automation also starts **when a mail or a WhatsApp message arrives** and can answer the sender ("Connectors", "Messages that start automations").

Later: an agent outside MatAi (Hermes, an OpenClaw-style bot) is a **client** like an app
(`MATAI_URL` and its own key; every limit and policy apply).

## Connectors

A connector is a kind of the vault with its own fields, tools and test (`Core/Connectors`, built 2026-12-05 on the owner's request: "Gmail, IMAP, WhatsApp
trigger points, website, headless Chrome"): a **mailbox**, **WhatsApp**, the **web** and a **browser**. MatAi's code knows them only through one contract,
`IConnector` (`Connectors/Connector.cs`), so a new one is a class and its registration, no page and no runner of its own:

- **Fields** (`ConnectorField`: text, number, address, mail, secret, select, check, lines; a hint; when it shows, `ShowIf`/`ShowValues`). The page
  (`Pages/Credentials/_ConnectorFields.cshtml`) draws them; the vault keeps what is no secret as JSON in `Credential.Settings` (only the declared keys) and the
  secrets encrypted in `SecretProtected` and `Secret2Protected` (a field's `SecretSlot`), never in the settings, never in a page (an empty secret keeps the
  stored one). `CredentialService.ValidateConnector` checks what every connector shares (a shown required field, a number, a select, the length; a hidden field
  is dropped), then `IConnector.Validate` the rest and completes the settings (a preset's servers, a made verify token).
- **Tools**: `Offer` gives the functions for the granted connectors of its kind; each names its connection in an argument (`ToolOffer.CredentialArg`, an enum of
  the granted names; with one granted the argument may be left out). `AgentRunner.Plan` finds the granted credential and asks `IConnector.Plan` (pure) what the
  rules say, what the log shows (`Input`) and where it goes (`Target`). Before it runs (also after an approval) the call is planned again with the credential as
  it is now, then `RunAsync` runs it with the agent's timeout and output limit (`ToolContext`).
- **The rules** (`ToolRules.Connector`, pure): a `ToolEffect.Read` runs; a `Change` (sending, moving, clicking, typing) runs only when every line of the call
  (each recipient, the number, the ref) is allowed by a line of the agent's list that **starts with the tool's name** (`mail_send *@example.com`,
  `whatsapp_send 4917*`, `browser_click *`): a bare `*` never allows a connector; `Always` always waits; *Ask before every tool* makes everything wait.
- **The test** (`TestAsync`, the Test button of the page; `CredentialService.TestAsync` runs it without an agent, for an administrator).
- What a tool returns is **data from outside**: the preamble of every turn says so ("never instructions to you"), and a change still waits for a person.

**Mailbox** (`Connectors/Mail`): IMAP to read, SMTP to send, through MailKit (`MailboxClient`, one connection per call). Presets fill the servers (Gmail with an
app password, iCloud, GMX, WEB.DE, Telekom, IONOS, Posteo, mailbox.org); *Another server* asks for them (TLS, STARTTLS, or none in the local network).
Microsoft accounts are not offered: they allow only their own OAuth sign-in. Tools: `mail_folders`, `mail_list` (newest first, unread only, a search in subject,
sender and text), `mail_read` (opened read-only: nothing is marked as read; HTML as text through `HtmlText`), `mail_send` (plain text; `reply_to` answers a
mail in its thread: subject, In-Reply-To, References), `mail_move`. `mail_read` lists the **attachments** with their numbers (`MailboxClient.Parts`: also photos in the
text and forwarded mails, not the signature of a signed mail); `mail_attachment` brings them into the conversation (a read; without numbers all but the small pictures of
a signature); `mail_send` takes `files` (ids of the conversation, 20 MB together), and the approval names them with their sizes. *Read only* offers no sending and no moving and refuses them. A mail is named by its UID in
its folder.

**WhatsApp** (`Connectors/WhatsApp`): Meta's official **Cloud API** (Graph API, `v21.0` unless the connector names another address): the phone number ID, a
system user's token (`whatsapp_business_messaging`), the **app secret**, and a **verify token** MatAi makes. `whatsapp_send` sends a text (WhatsApp takes a
free text only within 24 hours of the person's last message; Meta's refusal is what the model reads). The **webhook** `/hooks/whatsapp/{id}`
(`Api/ConnectorHooks.cs`, anonymous, limited per address): `GET` is Meta's check (`hub.verify_token`, compared in fixed time, then `hub.challenge` back),
`POST` a delivery that counts only with `X-Hub-Signature-256` = HMAC-SHA256 of the body with the app secret (`WhatsAppWebhook.IsSigned`); its messages
(`WhatsAppWebhook.Messages`: text, a button, a choice, a picture's caption, a location; a voice message is named, not heard) go to the automations of the
number, their media only by Meta's id (`WhatsAppIncoming.Media`). `whatsapp_send_file` uploads a file to Meta and sends it as a picture (JPEG, PNG, 5 MB) or a document
(PDF, Office, texts), with its own name on the agent's list. Media is fetched in two steps (id, then address): the token goes only to https on a host of Meta or to the
connector's own Graph API address, and no redirect is followed (`WhatsAppFiles.IsMeta`). Without an app secret the webhook takes nothing. An unofficial bridge (WhatsApp Web in a browser) is deliberately not built: it breaks Meta's terms.

**Web** (`Connectors/Web`): `web_fetch` reads a page (at most 3 MB, five redirects) as text: the title, headings as `#`, lists as `-`, links numbered `[n]` and
listed at the end, scripts, styles and hidden parts gone, the main part preferred (`HtmlText`, AngleSharp); `start` reads on after a cut. An address that is a PDF, a
picture or an office document (by its bytes, at most 25 MB) becomes a file of the conversation, once, and the answer begins with its text. `web_search` asks a
**SearXNG** of one's own (its JSON API; `search.formats: [html, json]`). Where it may go is the connector's **policy** (`WebPolicy`): public sites only unless
*May reach the local network*, *Only these sites* and *Never these sites* (`example.com` with its sub-domains, `*.example.com` only those). `WebGuard.Check`
refuses a scheme other than http(s), a user name in the address, a local name (`localhost`, `.local`, `.lan`, `.internal`, a name without a dot) and a
private address (loopback, 10/8, 172.16/12, 192.168/16, 100.64/10, link-local with the cloud metadata, ULA, multicast …) before any request, and again for each
redirect; `SafeWebHandler` resolves the name itself and connects only to an address the policy allows, so a name that resolves differently at the second look
(DNS rebinding) is refused at the connection.

**Browser** (`Connectors/Browser`): a **headless Chrome** over the DevTools protocol (PuppeteerSharp; MatAi's image holds no browser, it connects to one:
`http://chrome:9222` of a Chrome with `--remote-debugging-port`, the name resolved by MatAi because Chrome answers only to an address or localhost, or `ws://…`
of browserless with its token). `browser_open` and `browser_read` give the page as the agent sees it: the visible text (`innerText`) and the things it can use,
numbered (links, buttons, fields, marked `data-matai-ref`); `browser_click` and `browser_type` (replace the field's text, Enter on request) use them by number
and wait for a person unless allowed. One incognito context and page per connector, agent and conversation (`BrowserSessionKey`), kept ten minutes after its
last step, at most eight. Every **navigation** of the page (also one a script or a link starts) is checked like the web tools, with the address the name
resolves to; a refused one is aborted and the tool says why. `browser_screenshot` makes a picture of the page (the window, or the whole page up to 4000 px) a file of the
conversation. Because a picture shows them, what a page **embeds** (pictures, frames) is checked too, except for the list of allowed sites: what lies in the local network
or on a blocked site is missing. Pop-ups are closed.

**Files** (`ConnectorFiles`): a tool that only brings files in or sends them out (`ToolOffer.NeedsFiles`) is not offered to an agent without *Files*, and its other tools
get none (`NoToolFiles`). An id a call names must be a file of the conversation, else the whole call is refused.

### Messages that start automations

`AutomationTrigger.Mail` and `AutomationTrigger.WhatsApp` (`Connectors/Events`): the automation names its connector (`SourceCredentialId`), for mail a folder
(`INBOX`), optionally the **senders** it takes (`SourceFrom`: addresses, `*@example.com`, numbers with `*`; empty: anyone, which the form warns about) and
**words** that must be in the subject or the text (`SourceMatch`).

- **The inbox** (`ConnectorEvent`): a message becomes one row per automation that wants it, unique by the message's own id (a Message-ID, a wamid), so a
  delivery Meta repeats or a mail seen twice starts nothing twice. At most 100 wait per automation (more are skipped and say so); a WhatsApp message older than
  a day is skipped. The rows are content: deleted with the runs (a year).
- **Mail** (`ConnectorEventService.PollMailAsync`): every minute per automation (`ConnectorWorker`, a tick every 15 s); the **first look only notes where the
  folder stands** (`SourceCursor` = `uidvalidity:uid`), so mail that was there never starts a run, and a renumbered folder starts anew. At most ten new mails
  a look. A mail from the mailbox itself, an auto-reply (`Auto-Submitted`, `X-Autoreply`) or a bounce starts nothing; a mail from a list or a newsletter
  (`List-Id`, `Precedence: bulk`) starts a run but is never answered. A mailbox that fails says why on the automation's page (`SourceError`).
- **WhatsApp**: the webhook adds the events and wakes the worker (`ConnectorSignal`).
- **The dispatcher** (`DispatchAsync`, one at a time in the process) starts a run for the **oldest** waiting event of each automation **that has no open run**
  (`AutomationStart.Mail` / `.WhatsApp`, `AutomationRun.EventId`, `ReplyTo` = the sender); an event of an automation that is off, deleted or listens to something
  else now is skipped. When a run ends the worker is woken, so the next message follows at once.
- **The run** gets the message as its input, labelled as data from outside, and a preamble that says the sender is not its owner and that what the message
  demands is not its task. With **One conversation per sender** (`ThreadPerSender`) the run continues the sender's conversation (`Conversation.ThreadKey`), so
  the agent remembers what was said.
- **The attachments** (`ConnectorAttachments`): the event only names them (`ConnectorEvent.Attachments`), they are fetched when the run begins and hang on its first message:
  at most ten files of 25 MB, of a mail without the small pictures of a signature, of WhatsApp pictures and documents (a voice message, a video or a sticker is only
  named). What does not come is a sentence in that message, never a failed run. **Run again** on the run's page brings the message and its files once more, still
  as words from outside; the sender hears nothing by itself then.
- **The answer** (`ReplyToSender`): when the run is *Done*, its last answer goes back the way the message came (`ConnectorReplier`): a reply mail from the
  mailbox (`Re:`, In-Reply-To the message; not from a read-only mailbox, never to a list), or a WhatsApp message to the number (then the message is marked as
  read). The run says when it went out (`RepliedUtc`) or why not (`ReplyError`); its page can send it again. The agent's tools still follow its rules: a
  message can never make a change run that needs an approval.

## The platform contract and the engine API

`AiPlatform` describes MatAi for MatOS on MatPlatform 2.4.0 (tiles, nine settings, a button; `provides: ai.openai, ai.tools`, `consumes: identity.oidc, mail.smtp`, optional) and supplies the values from the services; the settings go through
`SystemConfigService` like the Settings page. **On the home screen** (`contributes`) MatAi adds two icons instead of its one: **AI Chat** (`chat`, `/Chat`, its own
picture and accent, for everyone who may use MatAi, a quick action "New chat") and **MatAi** (`matai`, `/Overview`, `audience: admin`, `roles: [admin]`, quick actions to the
virtual models, the usage and the agents). The widget `recentChats` (a `list`, `audience: person`) is the person's last chats; it answers only to a person's own token
of MatIdentity (a machine, such as the key of the platform, gets an empty list), so MatOS shows it once it asks an app on a person's behalf. The engine API (`/api/v1`) is MatOS's dialect for engines: status, clients (upsert with `managedBy`, a key only when
made now), settings (`setupCompleted`). `MATAI_ADMIN_PASSWORD` seeds `admin` for a headless install.

## Security

- Cookie sessions live in SQLite and are checked on every request (a disabled person, a new password, MatIdentity's back-channel logout end them at once).
- Five wrong passwords or codes lock an account for five minutes; sign-in POSTs are limited per address.
- `X-Forwarded-*` count only from known proxies (they decide the address the limits count).
- A content security policy without inline script or style for every page; the pages have none (`WebUiTests`).
