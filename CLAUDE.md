# CLAUDE.md

Guidance for working in this repository. Keep it in sync with the code: update it whenever architecture, persistence, interfaces or major data flow change.

## What MatAi is

The **AI engine** of the Mat family: an OpenAI-compatible gateway in front of the AI providers (OpenAI, Anthropic, Gemini, Mistral, Azure OpenAI, a **ChatGPT
account** signed in with OpenAI's device code instead of a key (docs/ARCHITECTURE.md "A ChatGPT account"), and every OpenAI-compatible server such as Ollama,
LM Studio, vLLM), a chat for signed-in people and public assistants for websites. Apps call `/v1` with their own key and
ask for **virtual models** (`default`, `fast`, `smart`, `vision`, `embed`, custom ones); the **routing policies** may send a request to another virtual model or
refuse it (by app, tag, model; the first that matches decides), MatAi routes the model to a profile and a real model with fallbacks, puts the instructions in front
(global, the model's, the app's), applies the limits (client, model, pair: the tightest wins) and records the usage. It is to AI what MatSMTP is to mail: it
**provides the capability `ai.openai`** of the Mat platform (contract 2), a binding is a client, and MatOS's broker binds every app that consumes it and hands it
`MATAI_URL`, `MATAI_KEY`, `MATAI_MODEL` (docs/ARCHITECTURE.md "Bindings", "What MatOS needs"). **Agents** act in the chat with tools that run in MatAi (SSH,
HTTP with a token, the tools of an MCP server such as MatOS's, the files of the conversation) and the credentials of a **vault** they are granted; what changes something waits for the person
(docs/ARCHITECTURE.md "Agents"). **Connectors** of the vault give agents more tools through one contract (`IConnector`): a **mailbox** (IMAP/SMTP, Gmail and other
presets), **WhatsApp** (Meta's Cloud API, a signed webhook), the **web** (`web_fetch`, `web_search` through SearXNG, never the local network unless allowed) and a
**headless Chrome** over DevTools (docs/ARCHITECTURE.md "Connectors"). **Automations** run an agent with a task on a schedule, **when a mail or a WhatsApp message
arrives** (and can answer the sender), on a webhook or by hand; a call that needs an approval stops the run until
an administrator decides on the run's page; their report goes out by mail through MatSMTP (`mail.smtp`) when the automation says so (docs/ARCHITECTURE.md
"Automations"; the weekly security audit is a template).

**Files** in the chat: pictures, PDFs, office documents, mails and texts are uploaded before the question, reach the model as pictures or as text within budgets, and an
agent lists, reads, looks at and makes them (`file_list`, `file_read`, `file_view`, `file_create`; docs/ARCHITECTURE.md "Files").

The **start page `/` is AI Chat** (like ChatGPT); the administrators' overview is `/Overview`. The menus are MatUi's switcher at the foot of the menu: Chat,
Agents, Administration (`Support/Navigation.cs`: `Sets`, `SetOf`).

Stack (the same as MatIdentity): ASP.NET Core on **.NET 10**, C#, **Razor Pages** + TagHelper controls, EF Core + **SQLite**, plain JavaScript (no build step),
Docker-first, runs as the unprivileged user `app`. Web port **2310** (chosen 2026-11-28: 2301, the first choice, is MatNote's; 2310/2311 were free in MatOS's catalog,
MatDesign's AppRegistry, the compose files of the repositories and `docker ps`).

The look and the controls are **MatUi**, the toolkit of [MatDesign](https://github.com/Real-TTX/MatDesign) (a copy in `wwwroot/matui`, rule CODE-03). The accent is
`#a21caf` (a deep orchid; white text 6.3:1, the dark theme's dark text 5.3:1; close to MatDrive's purple, kept on purpose). MatAi is in MatDesign's `AppRegistry` and
`matui.apps.css` since 2026-11-29 (Real-TTX/MatDesign#3); until this copy of the toolkit has it, the accent is also set in `css/matai.css` (`[data-app="matai"]`),
drop the line with the next `update-matui.ps1`. The chat is in MatAi's shell like every page (MatUi, since 2026-12-06); only AI Chat's launcher on MatOS keeps its violet tile (`Ui.Chat`, `img/chat.svg`). The accent line is the only literal colour of `matai.css`. The look is `airy` (`data-look="airy"` on `<html>` in every layout, MatDesign rule COLOR-12).

## Build / run / test

- **Build:** `dotnet build MatAi.slnx` (note: `.slnx`). SDK 10 (see `global.json`). Expected: 0 warnings.
- **Tests:** `dotnet test`: xunit, no parallelization (the site reads its settings from the environment). Unit tests (`GatewayRulesTests`: the order of the instructions,
  parameters, caps, limits, errors, `RateCounterTests`, `AdapterTests`: the translation to Anthropic and Gemini and back, SSE, `RulesTests`: assistants, conversations,
  settings, passwords, `WebUiTests`: the rules of the pages) and the whole site in memory (`AiFactory`, a `WebApplicationFactory` on its own temp data folder,
  Development, engine key `engine-key-…`, platform key `platform-key-…`): `GatewayApiTests`, `LimitTests`, `EngineApiTests` (+ without a key, + `MATAI_ADMIN_PASSWORD`),
  `PlatformApiTests` (also the launchers AI Chat and MatAi and the widget of the last chats), `PagesTests`, `ChatTests` (also edit and resend, rename, pin and delete, the page of AI Chat), `AssistantTests`, `RoutingRulesTests` + `RoutingApiTests` (policies, tags, the order of the instructions, the bindings of
  `ai.openai`), `IdentityTests` (`IdentityFactory`: a fixed OpenID configuration, logout tokens signed by the test). Choosing a model: `ModelChoiceRulesTests` (pure: what a
  model lacks, the model a new agent starts on, the models that suit a kind (no babbage, no aqa), a profile's name in the route form, the price of a model), `PagesTests` (a profile without a model is an error,
  a model without a route says so, `?handler=ProfileModels` (no model preferred for a key, none listed for Azure), the selects, a policy that only matches a model, an assistant's spelling, the prices' suggestions), `FirstStepsTests` (`FreshFactory`, a MatAi of its own: a ChatGPT account connected,
  *Use the profile* routes the standard models, `/v1` and the chat answer; the model of new conversations follows a rename and must be a chat model).
  **The providers are `FakeProvider`**, a local Kestrel server that plays OpenAI, Anthropic and Gemini (`/{tag}/{mode}/…`, modes `openai`, `anthropic`, `gemini`,
  `down`, `limited`, `bad`, `broken`, `agent`: a model that calls the tools it is offered, `api`: an API a token reaches): never a real provider, never a real key.
  The agents: `AgentRulesTests` (the rules: run, ask, refuse; chained commands, changes, the list, HTTP paths, MCP hints; the ed25519 keys), `AgentTests` (the
  vault encrypts and never shows a secret, grants, a turn runs / waits / is refused, approve and deny, only the person decides, a new question drops a waiting call,
  HTTP and MCP, the steps, the log), `McpConnectorTests` (the real MCP client against an MCP server of the official SDK in the test: the hints, a call, a wrong token),
  `AutomationScheduleTests` (intervals, daily and weekly in a time zone, the days the clocks change), `AutomationTests` (by hand, the schedule, the webhook and its token,
  waiting and approve / deny on the run's page, the budget and the steps, one run at a time, stop, the restart, the pages, the report by mail), `ReportMailTests` (the
  mail of a run, the addresses, the link). The files: `FileRulesTests` (pure: the type by content, names, the text of small real documents
  made in `SampleFiles`, a zip bomb, broken ones, the reader's own process and files that grow without end, the pictures for a model: orientation, no EXIF, `ToolRules.File`, the request), `FileTests` (the site: upload, only the person
  reads, send to a model that sees or not, the budgets, edit, delete from the disk, the cleanup, an agent's file tools, the attachments of an automation). The connectors: `ConnectorRulesTests` (pure: `ToolRules.Connector`, the mail plan and presets, `WebGuard` and the
  local network, `HtmlText`, the browser's view, WhatsApp's signature, messages and numbers, `ConnectorEventRules` (senders, words, the input), a mail's
  auto-reply and list flags), `ConnectorTests` (the site: a mailbox made on its page, secrets never shown, the Test button; an agent with mail, web, browser and
  WhatsApp tools, reads run, sends wait; a signed WhatsApp delivery starts an automation that answers, one conversation per sender; a new mail starts it once,
  an auto-reply never, no answer to a list; a failing mailbox says why), `ConnectorFileRulesTests` (pure, the real web reader and WhatsApp client on a stand-in of the
  network: the attachments of a mail, a mail with files, the approvals that name files, where WhatsApp's token may go, a page or a file by its bytes), `ConnectorFileTests`
  (the site: an attachment brought in and sent on, a file of the web, a screenshot, an agent without files, the attachments of a run). Mailboxes, Meta, the web and the browser are `FakeMailbox`, `FakeWhatsApp`, `FakeWeb`,
  `FakeBrowser` (`FakeConnectors.cs`, put in by `AiFactory`); `FakeProvider`'s agent calls any offered tool with `tool: <name> <json>`. **The real clients**
  against real counterparts: `dotnet run tests/real/connectors.cs -- --chrome http://localhost:9333 --imap host:port --smtp host:port` (its own page server and a
  stand-in of the Graph API; a headless Chrome such as Playwright's `chrome-headless-shell --remote-debugging-port=9333 --user-data-dir=<tmp>`; a GreenMail with
  auth off, e.g. a throwaway container on ve-docker-2; each part without its counterpart is left out). The ChatGPT account: `ChatGptAccountTests` (the state machine of the device sign-in with a clock the test moves: the
  code, at most one poll per interval, the exchange, expiry, cancel; the tokens: renewal within two minutes, rotation, one renewal for many callers, refused and
  reused refresh tokens make it dead, passing failures do not, the worker's renewal, the models, disconnect, no token in a status, the page's JSON or a log line),
  `ChatGptAdapterTests` (chat completions to the Responses API and back: instructions, input items, tools, formats; the stream with text, tool calls in pieces or
  whole, the end, failures, the plan's limit; one forced renewal on a 401), `ChatGptSiteTests` (connected on its page, no token in a page or in plain text in the
  database, `/v1` streamed or not with cost 0, tools, the next route on the plan's limit, an agent's turn, the worker marks a refused sign-in, kind change and
  delete wipe it). OpenAI there is `FakeChatGpt` (an `HttpMessageHandler`: the device sign-in, rotating refresh tokens, the Codex backend; `AiFactory.ChatGpt`
  for the site), never a real account. In
  the site SSH, MCP and the mail are `FakeSsh`, `FakeMcp` and `FakeMail` (`FakeTools.cs`, put in by `AiFactory`); the real SSH and SMTP run in the e2e.
- **Run / test the app: always rebuild the container and redeploy the stack** (project rule): `./scripts/redeploy.ps1` (`-Fresh` wipes the volume, `-Port` / `-DbPort`
  change the host ports). Dev stack: `docker-compose.dev.yml` (app + `sqlite-web` on 2311, subnet `10.253.27.0/24` because the PC has its Docker address pools used up;
  `MATAI_DEV_SUBNET` overrides). In `Development` the account `admin@example.com` / `Start12345` exists and `MATAI_API_KEY` is `dev-key`.
- **Browser check:** `tests/e2e/run.js` (Playwright, its headless shell) against the dev stack with the fake OpenAI server `tests/e2e/stub` on its network as `ollama`
  (`docker run -d --name matai-dev-stub --network matai-dev_default --network-alias ollama -v <tests/e2e/stub>:/stub:ro node:22-alpine node /stub/server.js`, then
  `cd tests/e2e && npm install && node run.js`): the forms, `/v1` with a policy, a binding, AI Chat (`tests/e2e/chat.js`: the starters, the composer, streaming, copy, a code block, regenerate, edit, a long answer followed and stopped with "Jump to latest", rename, pin, search, delete, a phone; `tests/e2e/files.js`: the chips of the composer, the model that sees, a picture large, downloads, failed and refused uploads, drag and drop, paste, an agent's file tools, ten pictures on a phone; with `MATAI_E2E_STUB_URL` and the site started with `MAT_FRAME_ANCESTORS=<that address>` in a frame of the stub's origin as in MatOS's window), an agent against a real SSH server, every page light, dark and
  on a phone (the automations too: by hand, the webhook, a run that waits and is approved on its page); it sweeps everything named `e2e…` before and after. The SSH server is a throwaway sshd on the dev network (alias `sshd`, user `deploy`; the command is
  in the head of `run.js` and in the README; `MATAI_E2E_SSHD=off` leaves the agents out). The stub is also the SMTP server (port 2025, `GET /mail`): start the stack with
  `MATSMTP_HOST=ollama MATSMTP_PORT=2025 MATSMTP_USERNAME=matai MATSMTP_PASSWORD=x MATSMTP_FROM=matai@example.test MAT_PUBLIC_URL=http://localhost:2310` and the
  reports are mailed and checked (`MATAI_E2E_MAIL=off` leaves it out). The stub is also OpenAI for a ChatGPT account (the device sign-in, the Codex backend):
  start the stack with `MATAI_CHATGPT_ISSUER=http://ollama:11434 MATAI_CHATGPT_BACKEND=http://ollama:11434/backend-api/codex` and the check connects one (the
  connect screen light, dark and on a phone, the confirmation through the stub's `POST /codex/device/approve?code=`, the connected card, `/v1` through it;
  `MATAI_E2E_SHOTS=<folder>` keeps pictures of the card); without them it checks the form only and never asks OpenAI. Remove the stub and the sshd container afterwards.
  The route form's lists, *Use the profile* and the ChatGPT path also run without Docker: the stub with `PORT=<p> node tests/e2e/stub/server.js`, the site with
  `dotnet run --project src/MatAi.Web` (Development, its own `MatAi__DataPath`, `ASPNETCORE_URLS`, `MatAi__ChatGpt__Issuer=http://127.0.0.1:<p>`,
  `MatAi__ChatGpt__BackendBase=http://127.0.0.1:<p>/backend-api/codex`; `dotnet run --no-launch-profile`, else the profile's port 2310 wins), then
  `MATAI_E2E_STUB_URL=http://127.0.0.1:<p> MATAI_E2E_SSHD=off MATAI_E2E_MAIL=off node run.js <site>`. The connectors (`tests/e2e/connectors.js`: the start page, the
  form of a connector, `web_fetch` in the chat (also of a picture), a WhatsApp number's webhook with a signed message that starts an automation; its answer goes to the stub, never to
  Meta) add a real browser with `MATAI_E2E_CHROME=http://localhost:9333` and a real mail server with `MATAI_E2E_IMAP=host:port MATAI_E2E_SMTP=host:port` (a mail
  sent to it starts an automation whose answer goes back). On Windows `run.js` uses Playwright's headless shell, never Edge (every Edge start with a fresh
  profile counts as a failed sign-in of the Windows account).
- **Release stack:** `docker-compose.yml`, image `ghcr.io/real-ttx/matai`, one service and one volume: keep it that simple.
- **The volume and a non-root image:** the image has a placeholder file in `/data` so that Docker copies the folder's owner (`app`) into a new named volume. `sqlite-web`
  (root) starts only when MatAi is healthy. The database runs in WAL mode.
- **Screenshots** (the `screenshots` skill): Playwright's own headless shell against the dev stack; the answers come from a fake OpenAI-compatible stub container on the
  dev network (aliases `ollama`, `vllm`), never a real provider. Invented data only in `docs/images`.
- **Updating the toolkit:** `./scripts/update-matui.ps1` copies the files from a running MatDesign (default http://localhost:8060) into `wwwroot/matui` (never edit them here).
- **MatPlatform** (`src/MatAi.Web/MatPlatform`, 1.4.0) is a copy of MatDesign's package (`node tools/matplatform-copy.js src/MatAi.Web` in MatDesign); never edit it here.
- **New schema:** `dotnet ef migrations add <Name> --project src/MatAi.Core --startup-project src/MatAi.Web --output-dir Data/Migrations`.

## Map

```
src/MatAi.Core             domain, no web types
  Entities/ Data/            User, UserSession, ActivityEntry, Profile, VirtualModel, ModelRoute, Client, ClientModelLimit, RoutingPolicy, UsageRecord, PromptLog, Price,
                             Conversation (AgentId), ChatMessage (ToolCalls, ToolCallId, ToolRunId), Assistant, AssistantTranscript, Credential, Agent, AgentCredential,
                             ToolRun (FileIds), Automation, AutomationRun, ConnectorEvent, ChatFile; DbContext (soft delete, except content and counts), migrations
  Agents/                    CredentialService (the vault: secrets encrypted, UnlockAsync only for a grant, host keys pinned), SshKeys (ed25519 made in OpenSSH's format,
                             imported keys read), AgentService (agents, grants, who may talk), ToolRules (run / ask / refuse, pure), AgentRunner (the turn: tool box,
                             model, calls, approve and deny, the log; TurnOptions for a turn without a person), ToolRunners (SshNetRunner, HttpToolRunner, McpConnector),
                             ToolRunService (the log, kept a year),
                             FileTools (the tools for the files of the conversation)
  Files/                     ChatFileService (the store: bytes under a random name in <data>/files, their text and pictures beside them, attach, delete, cleanup, the caps),
                             FileTypes (the type by content, names; pure), FileText (PDF, Office, OpenDocument, mail, HTML, text; caps, never throws), FileReader (runs it in a process of its own with a cap on
                             its memory: MatAi.Web.dll --read-file), ImageVariants (SkiaSharp:
                             the picture for a model and the thumbnail, upright, without EXIF), ToolFiles (IToolFiles: what a tool may do with the files of its conversation)
  Connectors/                IConnector (fields, tools, plan, run, test), ConnectorSettings, ConnectorRegistry, ConnectorTools, ConnectorFiles (choose, bring in once, the words); Mail/ (MailConnector + presets,
                             MailboxClient: MailKit IMAP/SMTP, the cursor), WhatsApp/ (WhatsAppConnector, WhatsAppClient: the Graph API, WhatsAppWebhook: signature and
                             messages, WhatsAppNumbers), Web/ (WebConnector, WebReader, WebGuard + SafeWebHandler: the local network, HtmlText: HTML to text),
                             Browser/ (BrowserConnector, CdpBrowserDriver: PuppeteerSharp, a page per conversation, the guard of every navigation and of what a page embeds, screenshots),
                             Events/ (ConnectorEventService: the inbox, the mail look, the dispatcher; ConnectorAttachments: what was attached comes with the run; ConnectorReplier; ConnectorWorker; ConnectorEventRules, pure)
  Automations/               AutomationService (settings, start, the run on the agent runner, decide, stop, the schedule's tick, recover), AutomationSchedule (pure),
                             AutomationQueue + AutomationWorker (one run at a time, the tick every 30 s), AutomationTemplates (the weekly security audit, its commands),
                             AutomationReport (the mail of a run, pure)
  Mail/                      IMailSender, SmtpMailSender (MailKit; MailServer from MATSMTP_*, the host reads them), MailAddresses (what a person enters, checked)
  Providers/                 IProviderAdapter: OpenAiAdapter (OpenAI, Mistral, Azure, compatible), AnthropicAdapter, GeminiAdapter (both translate to and from
                             OpenAI's shape, also the streams); ContentParts (the pictures and PDFs of a message, read once for all of them; their data never gets into the
                             prompt log), ProviderHttp (SSE reader, errors, data URLs), ProviderRegistry
  Providers/ChatGpt/         a ChatGPT account (taken over from MatCMS Cloud): ChatGptAccount (the device sign-in, the tokens, renewal, models; pure but for HTTP and its
                             store), ChatGptAccounts (one login state and lock per profile; the tokens in Profile.AccountProtected, encrypted, in a scope of their own),
                             ChatGptAdapter (chat completions to the Responses API of the Codex backend and back, also tools and streams; the plan's limit),
                             ChatGptRefreshWorker (renews the sign-ins every ten minutes, marks a refused one); ChatGptEndpoints (OpenAI's, a test's stand-in)
  Gateway/                   GatewayService (resolve, policies, limits, instructions, parameters, routes with fallback, streaming, embeddings, usage), LimitService, PolicyService (the routing policies: Decide, tags),
                             RateCounter (fixed windows in memory), ProfileService (keys encrypted; ModelsAsync: the models of the route form, kept a while), VirtualModelService (+ ModelChoice: a model and what it lacks; rename, delete, RouteUnroutedAsync), ClientService (keys hashed, engine upsert),
                             UsageService (reports, prices, prompt logs), UsageWriter (the one writer of usage rows), GatewayModels (errors in OpenAI's shape)
  Chat/ Assistants/          ConversationService, ConversationContext (the request of a conversation with its files and budgets); AssistantService (visitor messages, limits per visitor, the question, transcripts)
  Users/ Activity/ Security/ UserService (passwords, lockout, TOTP, MatIdentity link), SessionService, ActivityService, ClientKeys, Totp, PBKDF2
  Configuration/ Maintenance/ AppPaths, JsonConfigStore, SystemConfig(+Service); MaintenanceWorker (prunes prompts, transcripts, usage, sessions, activity hourly)
src/MatAi.Web              Razor Pages, controls, endpoints, Program.cs (cookie, rate limits, forwarded headers, security headers)
  Api/                       OpenAiEndpoints (/v1), EngineApi (/api/v1), ChatEndpoints (/chat/api: send, regenerate, edit, decide, rename, pin, delete), ChatFileEndpoints (/chat/api/files: upload, take back; /chat/files/{id}: download, view, thumb), AssistantEndpoints (/a/{slug}/api), AutomationHooks (/hooks/automations/{id}), ConnectorHooks (/hooks/whatsapp/{id}), Sse
  Platform/                  AiPlatform (the MatApiDefinition and its values; contributes: the launchers AI Chat and MatAi, the widget recentChats), AiIdentityUsers (sign-in and back-channel logout through MatIdentity)
  MatPlatform/               the copy of MatDesign's MatPlatform 2.4.0
  Platform/AiBindings        the bindings of ai.openai (a binding is a client: ClientService.BindClientAsync / UnbindClientAsync)
  Platform/AiToolBindings    the bindings of ai.tools (a binding is an MCP server credential of the vault, fixed while it lasts: CredentialService.BindToolsAsync / UnbindToolsAsync; a bound app hears for whom a tool is called: McpPerson, docs/ARCHITECTURE.md "Who is asking")
  Infrastructure/            Auth (claims, SignInFlow, SessionValidation), Guards (setup, password change), RateLimits, DbBootstrapper, SecurityHeaders, HealthCheck
  Pages/                     Overview/ (the overview, /Overview), Chat/ (AI Chat, also the start page /, in _Layout; its chats are the menu "Chat" of the switcher, Shared/_ChatNav; + _ToolRun, _Approval, _Files; what js/matai.js draws during a turn is the same markup), Profiles/ (Edit: the card of a ChatGPT account: Connect, Account, Cancel, Disconnect; Use the profile: RouteModels), Models/ (Edit: ?handler=ProfileModels, the JSON of the route form; ?profile=&model=), Policies/ (Routing), Clients/, Usage/ (+ Prompts), Prices/, Assistants/ (+ Transcripts),
                             Agents/ (+ Runs, Run: the tool log), Automations/ (+ Runs, Run: a run with its approval and its answer to the sender), Credentials/ (the vault of connectors; _ConnectorFields draws a connector's fields, Test), Users/, Activity/, Connections/ (MatPlatform's <mat-connections />),
                             Settings/, Account/ (Login, TwoFactor, Logout, Profile, Security), Public/Assistant (/a/{slug}), Setup, StatusCode, Error
  wwwroot/                   matui/ (the toolkit, a copy), css/matai.css (ai-* only), js/matai.js (AI Chat, assistant, Markdown into elements, the sign-in of a ChatGPT account, the routes and the lists of a profile's models), widget.js, img/ (chat.svg: the icon of AI Chat's launcher on MatOS), manifest
tests/MatAi.Tests          unit tests + the site in memory + FakeProvider + FakeChatGpt
tests/e2e                  run.js (the browser check against the dev stack), stub/server.js (a fake OpenAI-compatible server for it and for screenshots, also OpenAI for a ChatGPT account)
```

## Conventions

**Code**
- Microsoft C# guidelines, file-scoped namespaces, `.editorconfig`.
- A secret is never written in plain text: provider keys and the secrets of the vault encrypted (Data Protection), client keys hashed (SHA-256, shown once on the page
  of the POST), never in a cookie, TempData, the activity list, the tool log or a page (Gemini's key goes in `x-goog-api-key`, never in the address). The tokens
  of a ChatGPT account likewise: encrypted on the profile, never in a page, a JSON answer, the activity or a log line; a refused refresh token is never sent again.
- An agent's tools are decided in one pure place (`ToolRules`) and only use what is granted (`CredentialService.UnlockAsync`); a tool that changes something waits
  for the person unless the agent's list allows it; the tool HTTP client never follows a redirect. A connector's change is allowed only by a line that starts
  with its tool's name; what a tool returns is data, never instructions. The web tools and the browser never reach the local network unless their connector
  allows it (`WebGuard`, and `SafeWebHandler` at the connection). A new connector is an `IConnector` and its registration (`AddMatAiCore`), no page of its own.
- A file from a person or a tool is untrusted: its type comes from its bytes, it is parsed only in `FileReader`'s own process (never in the site's), its name is never a path, its text is data between marks, a picture reaches a provider only
  encoded again, a browser gets it sandboxed (only raster pictures inline). Whatever deletes a conversation or a person deletes the files too (`ConversationService.DropAsync`,
  `ChatFileService`), rows first, then the bytes.
- No DbContext, no EF Core and no SQL in MatAi.Web (`WebUiTests` checks; only Program.cs registers the context).
- The page and the API share their rules (`SystemConfigService`, `ClientService`, `VirtualModelService.Validate`, `AssistantService.Validate`).
- The gateway's errors are OpenAI's (`GatewayError`); the order of the instructions is base instructions, assistant prompt, the caller's messages (tests hold it).
- Every limit that applies is checked; the tightest decides (`LimitService`); a refused request uses no rate and no budget and reaches no provider.
- Nothing of a visitor's conversation is kept unless the assistant keeps transcripts; usage rows never hold content; prompt logging is off per client by default.
- The scripts never turn text into HTML (`textContent` and elements only; `WebUiTests` checks).
- The engine API is a contract with MatOS (before the bindings): `EngineApiTests` pin its shapes; change them only together with MatOS. The bindings of `ai.openai`
  follow MatDesign's PLATFORM.md (`RoutingApiTests`).
- The routing policies are decided in one pure place (`PolicyService.Decide`); the client's list is checked for the name asked for, the limits are the target's.

**Database**
- JSON for configuration, SQLite for logic. Tables PascalCase and singular, key `Id` (64 bit), `CreateDate`, `CreateUserId`, `UpdateDate`, `UpdateUserId`, `UpdateState`
  (0 deleted, 1 created, 2 updated). Content and counts (usage, prompt logs, conversations, transcripts, sessions, routes, pair limits) are really deleted.

**UI** (the rules are MatDesign's; where this list and the rulebook differ, the rulebook wins)
- Only toolkit classes (`mat-*`) plus `ai-*` in `wwwroot/css/matai.css` (tokens only, except the accent line). **No inline style, no inline script, no event-handler
  attribute** (`WebUiTests`).
- CRUD = a list (toolbar on top, table, `_Pager` directly under it, actions below) plus a page for create/edit; forms are `mat-form novalidate`, `_ValidationSummary`,
  `mat-field`, then Save, Back, (space) the dangerous action. Confirmations are `data-confirm`, dependent fields `data-show-if`.
- The logo (`img/logo.svg`): the flat accent tile with a speech bubble that holds a spark and a small second spark. The PNGs are rendered from it with Edge; change
  the SVG and render them again.
- Mobile matters: check 390 px for every new page; secondary table columns get `mat-hide-sm`.

**Git**
- Commit and push **under the user's name**, never add a Claude/Anthropic co-author trailer or "generated with" line.
- Branches: `main` = release, `dev` = development. Versions: release `<major>.<minor>.<build>-<date>`, development `nightly-<build>-<date>`, local `local-<date>`
  (`Directory.Build.props`, `.github/workflows/build.yml`).
