<div align="center">

<img src="src/MatAi.Web/wwwroot/img/logo.svg" width="96" alt="MatAi" />

# MatAi

**The AI engine of the Mat family.**

One place for your AI providers: every app talks to MatAi like to OpenAI, with its own key and its own limits, and MatAi decides which
provider answers – OpenAI, Anthropic, Gemini, Mistral, Azure OpenAI, your ChatGPT account or the Ollama on your NAS – with fallbacks when one fails.
A chat for your people and public assistants for your websites come with it. Self-hosted, one container, one volume.

</div>

![The overview: requests, tokens and the cost of the month, a failing profile, the latest requests](docs/images/home.png)

---

## What this is about

Every app of the family that wants AI (MatPaper reading documents, MatMail drafting answers, MatSplit sorting receipts, …) would otherwise need its own
provider key, its own model names and its own idea of what is allowed. MatAi is the one gateway in between:

- **Apps speak OpenAI.** `POST /v1/chat/completions` (streaming, tools, images), `GET /v1/models`, `POST /v1/embeddings` with
  `Authorization: Bearer <key of the app>`. Any OpenAI SDK works: point its base URL at MatAi.
- **Apps ask for virtual models**, not for providers: `default`, `fast`, `smart`, `vision`, `embed` or one of your own (`support-de`). You decide
  where each one goes and what it may cost; change the provider and no app notices.
- **People chat** in MatAi itself – the chat **is the start page**, as in ChatGPT – with the models their role may use, or with an **agent** that acts: it runs
  commands on your servers over SSH, calls an API with a stored token, reads and sends **mail**, writes on **WhatsApp**, reads the **web** and uses pages in a
  **headless Chrome**, or uses the tools of an MCP server such as MatOS's – with keys it never sees, and what changes something waits for your approval.
- **Messages start agents**: a mail in a mailbox, a WhatsApp message to your business number, a webhook or a schedule starts an **automation**, and its
  answer can go straight back to the sender.
- **Visitors of your websites** ask a public assistant, on its own page or in a small widget, without an account and within the budget you set.

With [MatOS](https://github.com/Real-TTX/MatOS) you do not even hand out the keys: MatAi **provides the capability `ai.openai`** of the Mat platform, and
every app that consumes it gets its own client in MatAi and the variables `MATAI_URL`, `MATAI_KEY` and `MATAI_MODEL` when it is installed – the way MatSMTP
gives every app its own relay user.

## At a glance

**The gateway**
- **Profiles**: connections to **OpenAI**, **Anthropic** (Messages API), **Google Gemini**, **Mistral**, **Azure OpenAI** (deployments, api-version), a local
  **Ollama** (no key, `http://ollama:11434/v1` by default) and every **OpenAI-compatible** server (LM Studio, vLLM, LiteLLM …). Keys are **encrypted at rest** (Data Protection), never shown again, never
  logged; a **connection test** per profile (and one for all of them)
- A **ChatGPT account** instead of an API key: *Connect* shows a code, you confirm it at OpenAI (the device sign-in of the Codex CLI), and its models answer
  like any provider's – in routes, fallbacks, policies, the chat, the agents and for every app. The sign-in is **encrypted**, **renewed on its own**, shown with
  its account, plan and models, and **disconnected** with one button; the plan's usage limit says when it resets and passes the request to the next route
- **Virtual models** with a **route**: a profile and a real model, then **fallbacks in order** – a provider that fails, times out or rate-limits passes the request
  to the next one. Kinds: chat or embeddings; one may read images. The model of a route is **chosen from a list of the profile's models** (asked from the
  provider, kept ten minutes; for a ChatGPT account that lists none, the models of the Codex CLI), *Another name …* takes any other. A profile's page routes
  every model **without a route** to it in one step. Wherever a virtual model is chosen (agents, assistants, the settings, policies, clients) the list says
  what a model lacks (*no route yet*, *off*, *its profiles are off or not connected*)
- **Instructions on three levels**: **global** ones (Settings), the **virtual model's** and the **app's** (Clients), each a system message in this order **in front**
  of the request; an assistant's prompt follows, and the app's own system message stays and comes last
- **Policy-based routing** (*Routing*): ordered policies send a request to **another virtual model**, or **refuse** it, by the **app**, a **tag** (of the request,
  `X-MatAi-Tags`, or of the app) and the **model it asks for** – the first that matches decides; *private stays on the local Ollama*, *the support app gets the
  fast model*. The fallbacks are the routes of the model the request ends up at; `X-MatAi-Policy` names the policy that decided
- **Parameters** per virtual model (temperature, top p, presence and frequency penalty) as **defaults** an app may change, or **locked**
- **Limits on three levels** – the client, the virtual model, and the client with that model: requests per minute, tokens per month, the most output tokens.
  Every one that applies is checked, **the tightest wins**, and the answer is OpenAI's own `429` (`rate_limit_exceeded` with `Retry-After`, or `insufficient_quota`)
- Translated **server-side**: an app always speaks OpenAI; Anthropic gets its Messages API (system, image blocks, `tool_use` / `tool_result`), Gemini its
  `generateContent` (system instruction, `inlineData`, function calls), and the answers and their streams come back as OpenAI's. **PDFs** too (OpenAI's `file`
  part): each of them gets its own shape, a server that takes none (Mistral, Ollama, compatible ones) reads that there was one
- **Usage** of every request (tokens in and out, the virtual and the real model, the time, a **cost estimate** from a price table you edit), as tables with bars
  **per client, per virtual model and per day**; never the content
- **Prompt logging** is **off** by default; switched on per client it keeps prompt and answer for the days of the settings (of a picture
  or a PDF only the type and size)

**The chat**
- **The start page** (`/`), like ChatGPT or Claude: the conversations at the side, the composer at the bottom; administrators reach the overview (`/Overview`)
  and the rest of MatAi from its menu
- Conversations per person, with history: rename, delete, **stop**, **answer again**, **copy**
- The answer **streams** in and is shown as **Markdown that cannot inject HTML** (the text becomes elements, never markup)
- The person picks one of the virtual models **their role may use** (everyone, administrators, nobody)
- **Files** in a question (attached, dropped or pasted; up to ten of 25 MB): photos for a model that sees (without the place a phone writes into them), PDFs, Word,
  Excel, PowerPoint, OpenDocument, mails and texts for every model. Pictures stand in the chat as thumbnails and open large, everything else is a card to download

**Agents and the vault**
- **Connectors** (*Agents, Connectors*), each with its own fields and a **Test** button:
  - a **mailbox** (IMAP to read, SMTP to send) with presets for **Gmail**, iCloud, GMX, WEB.DE, Telekom, IONOS, Posteo, mailbox.org or any server; Gmail and
    iCloud with an **app password**; optionally **read only**. Tools: `mail_folders`, `mail_list`, `mail_read` (nothing is marked as read), `mail_send`
    (also as a reply in the thread, with files), `mail_move`, `mail_attachment` (brings attachments into the conversation)
  - **WhatsApp** through Meta's official **Cloud API** (a business number, a system user's token, the app secret): `whatsapp_send`, `whatsapp_send_file`; its **webhook**
    (`/hooks/whatsapp/{id}`, Meta's check and **signed** deliveries) brings the messages to the number
  - the **web**: `web_fetch` reads a page as text (headings, lists, numbered links) and takes a PDF, a picture or an office document as a file, `web_search` searches through your **SearXNG**; public sites only unless
    the connector allows the local network, a list of allowed and of blocked sites (checked again for every redirect and at the connection itself)
  - a **headless Chrome** (`http://chrome:9222` or browserless): `browser_open` and `browser_read` see a page as a person does (JavaScript included) with its
    links, buttons and fields numbered, `browser_click` and `browser_type` use them, `browser_screenshot` takes a picture; one page per conversation, the same rules where it may go
- **Credentials**: an **SSH key** (MatAi makes an **ed25519** pair and shows the public key for `authorized_keys`, or you paste one), an
  **SSH password**, an **API token** for one base address (its header and scheme), an **MCP server** (Streamable HTTP, an optional bearer token). The secret is
  **encrypted** (Data Protection) and **never shown again**; the first host key a server shows is **pinned**, a server that shows another is refused
- **Agents**: a name, a virtual model, instructions, who may talk to it, and the credentials it **may use** – a credential that is not granted does not exist
  for it. Its requests carry the tags `agent` and `agent:<name>`, so the routing policies give agents their own models; its usage is its own
- **Tools that run in MatAi**: `ssh_exec` (a command on a granted server), `ssh_read_file` (over SFTP, never through a shell), `http_request` (below the token's
  address; the token only in its header, no redirects), and the **tools of an MCP server** – so MatOS's MCP endpoint (apps, backups, updates) is a tool source
  with a personal access token in the vault. A **timeout** and an **output cap** per agent
- **Files for agents**: `file_list`, `file_read`, `file_view` and `file_create` – an agent reads what is attached, looks at pictures and **makes files to
  download** (texts, tables as CSV, HTML, code), only in its own conversation; attachments of mails and WhatsApp messages, files from the web and screenshots
  come in through the connectors and go out with a mail or a WhatsApp message. One checkbox per agent switches it off
- **Confirm before a change**: a read runs (a file, an HTTP GET, an MCP tool that says it only reads, a mail, a page); a command runs without asking only when it
  is on the agent's **list of allowed commands** (`uptime`, `docker ps*`, `systemctl status *`), one that changes something only when the list names it exactly, a
  pipe or chain only when every part is listed and none changes something; a redirection or substitution, a `DELETE`, a destructive MCP tool **always wait**.
  Sending a mail or a WhatsApp message, moving a mail, clicking or typing in a page wait too, unless a line of the list allows exactly that
  (`mail_send *@example.com`, `whatsapp_send 4917*`, `browser_click *`) – in the chat, **Approve and run** or **Deny**. What a tool brings back (a mail, a page,
  a message) is told to the model as data, never as instructions
- **Automations**: an agent with a task that runs **every N minutes, daily or weekly** (in a time zone), **when a mail arrives** in a mailbox of the vault (looked at
  every minute, mail that was there before never counts, auto-replies and bounces never do), **when a WhatsApp message arrives**, on its **webhook**
  (`POST /hooks/automations/{id}` with its own token; the body is the run's input – another app's message, a monitor's alert) or by hand. A mail or message
  automation takes only the **senders of its list** (`*@example.com`, `4917*`) and, if you like, only messages with certain words; it can **answer the sender**
  with the agent's last answer (a reply mail in the thread, a WhatsApp message; never a mailing list) and keep **one conversation per sender**, so the agent
  remembers. The **attachments** of the mail, or the picture or document of the message, come with the run. Messages wait in line while a run goes on, none is lost, the same one never runs twice. One run at a time, a **token budget** per run; a call that
  needs an approval **stops the run** until an administrator approves or denies it on the run's page (a badge in the menu); nothing retries by itself. Every run
  has its report and its steps. A template: the **weekly security audit** of every server the agent has an SSH key for (updates, open ports, SSH settings,
  failed logins, sudo, set-uid files, disk, containers, firewall), with the read-only commands it needs for the agent's list. The **report by mail** through
  MatSMTP: after every run, or only when a run fails, runs out or waits for approval (then with the call it waits for), with a link to the run
- The **tool log**: every call, what ran where, for whom, who decided, the exit code, the output; kept a year

**Public assistants**
- An assistant is a name, a prompt (after the base instructions of its model), a virtual model, a welcome text, a **monthly budget**, **limits per visitor**
  (per minute and per day, counted for the address and for the browser), the longest question, how many messages go along, and the sites that may embed it
- Its own page **`/a/{slug}`** and a **widget** for any site: `<script src="https://ai.example.com/widget.js" data-assistant="club"></script>`
- **Abuse protection**: the limits above, the budget stop, only MatAi's own pages may call it, an **optional question** (a small sum) before the first message,
  `frame-ancestors` so only the allowed sites may show it
- **Nothing is kept** of a conversation unless the assistant says so: the conversation lives in the visitor's tab; with *Keep the conversations (days)* the questions
  and answers are kept for that many days

**Around it**
- First-run setup, people with roles (administrator, user), sessions in SQLite that **survive a restart**, an optional **authenticator app** (TOTP),
  five wrong passwords lock an account for five minutes, rate limits per address, forwarded headers only from known proxies
- Optional **sign-in through MatIdentity** (single sign-on, the proof of both identities before an account is linked, back-channel logout)
- The **Mat platform contract** 2 (`/api`, MatPlatform 2.4.0): MatAi **provides `ai.openai`** (a binding is a client of the gateway), consumes `identity.oidc`,
  and has the **Connections** page of every Mat app (connect an app by hand without MatOS); the older **engine API** (`/api/v1`) stays for MatOS versions before the bindings
- MatUi (the toolkit of MatDesign): light and dark, made for phones too

## Screenshots

### The chat

![A conversation with a table in the answer, the conversations at the side](docs/images/chat.png)

| A new conversation: the answer streams in, Stop ends it, copy and answer again below it | Dark |
|---|---|
| ![An answer streaming in](docs/images/chat-streaming.png) | ![The chat, dark](docs/images/chat-dark.png) |

### Agents

![An agent in the chat: uptime and df -h ran by themselves, systemctl restart waits for Approve and run or Deny](docs/images/agent-chat.png)

| An SSH key made in MatAi: only the public key is shown | An agent: its model, the credentials it may use, the commands that run without asking | On a phone |
|---|---|---|
| ![The public key of a new SSH key](docs/images/credential-key.png) | ![The editor of an agent](docs/images/agent-edit.png) | ![The approval on a phone](docs/images/mobile-agent.png) |

### Automations

![The automations: the weekly security audit is done, a restart waits for approval](docs/images/automations.png)

| A run that waits: Approve and run, or Deny | The weekly security audit from its template | On a phone |
|---|---|---|
| ![A run of an automation that waits for approval](docs/images/automation-waiting.png) | ![The template of the weekly security audit](docs/images/automation-audit.png) | ![The approval on a phone](docs/images/mobile-automation.png) |

### Profiles and virtual models

![The profiles: two answer, one fails, one is off](docs/images/profiles.png)

| Virtual models | A virtual model: route, fallbacks, base instructions, limits, parameters |
|---|---|
| ![The virtual models with their routes and their tokens this month](docs/images/models.png) | ![The editor of a virtual model](docs/images/model-edit.png) |

### Clients: the apps and their keys

![The clients: made by MatOS or here, the models they may use, their budget](docs/images/clients.png)

| A new client: the key, shown once, with the variables for the app | Limits per virtual model |
|---|---|
| ![The key of a new client](docs/images/client-key.png) | ![The limits of a client](docs/images/client-edit.png) |

### Usage

| Per client | Per virtual model | Per day |
|---|---|---|
| ![Usage per client](docs/images/usage.png) | ![Usage per virtual model](docs/images/usage-models.png) | ![Usage per day](docs/images/usage-days.png) |

The price table turns tokens into a cost estimate (an exact model, or a prefix ending in `*`):

![The price table](docs/images/prices.png)

### Public assistants

| Its page | The widget on the club's website |
|---|---|
| ![The page of an assistant](docs/images/assistant-page.png) | ![The widget on another site](docs/images/widget.png) |

![An assistant: its address, the widget, prompt and protection](docs/images/assistant-edit.png)

### Sign-in, settings, a phone

| Sign-in | Settings |
|---|---|
| ![The sign-in page](docs/images/login.png) | ![The settings](docs/images/settings.png) |

| Overview, dark | Overview on a phone | Chat on a phone | Menu |
|---|---|---|---|
| ![The overview, dark](docs/images/home-dark.png) | ![The overview on a phone](docs/images/mobile-home.png) | ![The chat on a phone](docs/images/mobile-chat.png) | ![The menu on a phone](docs/images/mobile-menu.png) |

All screenshots show invented data; the answers come from a small fake OpenAI-compatible server, no real provider and no real key.

## Quick start

Ready-made images are published to the GitHub Container Registry:

| Tag | Built from | Use it for |
|---|---|---|
| `ghcr.io/real-ttx/matai:latest` | `main` | releases |
| `ghcr.io/real-ttx/matai:nightly` | `dev` | the newest features |

### 1. Just run it

```yaml
services:
  matai:
    image: ghcr.io/real-ttx/matai:latest
    container_name: matai
    restart: unless-stopped
    ports:
      - "2310:2310"
    volumes:
      - matai-data:/data

volumes:
  matai-data:
```

```bash
docker compose up -d
```

Open **http://localhost:2310**: the first start asks for the administrator (health check: `/api/health`). Then:

1. **Profiles → Add a profile**: the provider, its key (or the address of your Ollama: `http://ollama:11434/v1`), **Test**. For a **ChatGPT account** choose
   *ChatGPT account*, **Save**, then **Connect the ChatGPT account**: open the page of OpenAI, sign in with the account, enter the code MatAi shows; the card
   says *Connected* by itself and lists the models of your plan.
2. **Virtual models**: on the profile's page, *Use the profile* routes `default`, `fast`, `smart`, `vision` (every chat model without a route) to it with
   one of its models; or open a virtual model, choose the profile and one of its models from the list, then fallbacks.
3. **Clients → Add a client**: MatAi shows the key once, with the variables for the app.

Without Compose:

```bash
docker run -d --name matai --restart unless-stopped -p 2310:2310 -v matai-data:/data ghcr.io/real-ttx/matai:latest
```

> **The volume holds the keys that encrypt your provider keys.** Back it up together with the database: without the keys the stored provider keys cannot be read
> (and have to be entered again).

### 2. Behind your reverse proxy, with HTTPS

Put MatAi behind Matcad, Caddy, Traefik or nginx and set the **public address** in *Settings* (the widget of the assistants and the snippets of the clients use it).
`X-Forwarded-*` count only from known proxies: by default loopback and the private networks, or `MatAi__TrustedProxies`.

### 3. With MatOS

Install **MatAi** from the store of MatOS. MatOS hands it `MAT_API_KEY`, `MATAI_API_KEY` and `MATAI_ADMIN_PASSWORD` (no first-run page) and the sign-in through
MatIdentity. Its broker then binds every installed app that consumes `ai.openai` (in its catalog entry or its `/api`): `PUT /api/bindings/ai.openai/<app>` makes
the app's client here, and the answer becomes the app's `MATAI_*` variables (below). Uninstalling the app removes its client. See
[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#what-matos-needs) for what MatOS's catalog needs.

### 4. From source

```bash
git clone https://github.com/Real-TTX/MatAi.git && cd MatAi
docker compose -f docker-compose.dev.yml up -d --build    # the app on 2310 and a SQLite web viewer on 2311
```

### Connectors: what runs next to MatAi

The connectors need nothing in MatAi's image; some want a counterpart (*Agents, Connectors, Add a connector*, then *Test*):

- **A mailbox**: the address and the password. Gmail and iCloud want an **app password**; GMX and WEB.DE want IMAP switched on in their settings.
- **WhatsApp**: a business number of **Meta's Cloud API** (Meta for Developers: an app with WhatsApp, the phone number ID, a system user's token, the app
  secret). After saving, the connector's page shows the **webhook** and its **verify token** to enter at Meta; Meta reaches MatAi only over HTTPS from the
  internet, so set the public address.
- **The web**: nothing for `web_fetch`. For `web_search` a **SearXNG** of your own with JSON switched on (`search: formats: [html, json]` in its `settings.yml`).
- **A browser**: a headless Chrome MatAi reaches, for example `docker run -d --name chrome --restart unless-stopped chromedp/headless-shell` on MatAi's network
  (`http://chrome:9222`), or browserless (`ws://browserless:3000` and its token).

### Settings that matter

| Variable | Default | Meaning |
|---|---|---|
| `MatAi__DataPath` | `/data` | Database, settings and the keys of Data Protection (cookies, the encrypted provider keys, TOTP) |
| `MATAI_API_KEY` | – | The key of the engine API `/api/v1` (`X-Api-Key`); without it the engine API answers `503` |
| `MATAI_ADMIN_PASSWORD` | – | At least 8 characters: seeds the administrator `admin` (no forced change) and skips the first-run page |
| `MAT_API_KEY` | `MATAI_API_KEY` | The key of the platform API `/api/*` |
| `MATIDENTITY_AUTHORITY` | – | `https://id.example.com`: sign-in through MatIdentity |
| `MATIDENTITY_CLIENT_ID` | `matai` | The client id at MatIdentity |
| `MATIDENTITY_CLIENT_SECRET` | – | Its secret |
| `MATIDENTITY_INTERNAL_URL` | – | `http://matidentity:2300` inside Docker |
| `MatAi__TrustedProxies` | private networks | Who may send `X-Forwarded-*` (addresses or networks, comma-separated) |
| `MatAi__RateLimits__SignIn` / `__Api` / `__Public` / `__Upload` | `20` / `240` / `120` / `120` | Requests a minute per address: sign-in attempts, the engine API, the public assistants, uploads in the chat |
| `MATAI_PORT` / `MATAI_DB_PORT` | `2310` / `2311` | Host ports in the compose files |

The rest is in *Settings* (also through the platform API): the name, the public address, the chat and the assistants on or off, the model of new conversations,
how long logged prompts (14 days) and the usage (13 months) are kept, how long MatAi waits for a provider before it tries the next (120 s), how long a sign-in lasts.

MatAi mails only the reports of the automations, through MatSMTP: MatOS sets `MATSMTP_HOST`, `MATSMTP_PORT`, `MATSMTP_USERNAME`, `MATSMTP_PASSWORD`,
`MATSMTP_FROM` and `MATSMTP_TLS` (the binding `mail.smtp`), and `MAT_PUBLIC_URL` for the links in them. Without them nothing is mailed.

## How apps use MatAi

An app gets three variables (MatOS fills them in for every app that consumes `ai.openai`; without MatOS: *Connections*, *Connect an app by hand*, or a client of
the *Clients* page):

| Variable | Example | Meaning |
|---|---|---|
| `MATAI_URL` | `http://matai:2310/v1` | The OpenAI-compatible base URL, on the Docker network (the container of MatAi and its port) |
| `MATAI_KEY` | `mai-…` | The key of the app's client |
| `MATAI_MODEL` | `default` | The virtual model to use when the app does not choose |

```bash
curl $MATAI_URL/chat/completions \
  -H "Authorization: Bearer $MATAI_KEY" -H "Content-Type: application/json" \
  -d '{"model": "'$MATAI_MODEL'", "messages": [{"role": "user", "content": "Hello"}], "stream": true}'
```

```csharp
// .NET (the official OpenAI package): only the endpoint changes.
var client = new OpenAI.Chat.ChatClient(Environment.GetEnvironmentVariable("MATAI_MODEL") ?? "default",
    new System.ClientModel.ApiKeyCredential(Environment.GetEnvironmentVariable("MATAI_KEY")),
    new OpenAI.OpenAIClientOptions { Endpoint = new Uri(Environment.GetEnvironmentVariable("MATAI_URL")!) });
```

- `GET /v1/models` lists exactly the virtual models the client may use; any other model is `404 model_not_found`.
- `stream: true` answers with server-sent events like OpenAI (`stream_options.include_usage` adds the usage chunk); tools and tool calls, `response_format`
  and images (`image_url`, data URLs for Gemini) go through to the provider.
- `POST /v1/embeddings` for a virtual model of the kind *embeddings*.
- Errors are OpenAI's: `{"error": {"message", "type", "param", "code"}}` with `401 invalid_api_key`, `404 model_not_found`, `429 rate_limit_exceeded` /
  `insufficient_quota`, `502 upstream_error` when every provider of the route failed, `503 model_not_configured` for a model without a route.
- The answer names the virtual model as `model`; the header `X-MatAi-Route` says which profile and real model answered, `X-MatAi-Policy` which routing policy
  sent the request elsewhere (`<name>; model=<virtual model>`).
- **An automation's webhook** starts a run from anywhere: `curl -X POST https://ai.example.com/hooks/automations/3 -H "Authorization: Bearer mah-…" -d '{"input": "disk on web-1 is 95% full"}'`
  answers `202` with the run's id (the token is made on the automation's page and shown once).
- **Tags** go along as `X-MatAi-Tags: private, eu-only` (small letters, digits, `.` `_` `-`; at most 16): a routing policy can match them. A policy that refuses
  answers `403 model_not_allowed` before any provider is asked.

## Mat platform: API and the engine API

MatAi speaks the platform contract of the Mat apps (MatDesign [docs/PLATFORM.md](https://github.com/Real-TTX/MatDesign/blob/main/docs/PLATFORM.md), contract 2,
MatPlatform 2.4.0):

| Address | What |
|---|---|
| `GET /api` | The MatApiDefinition (id `matai`): tiles (requests in 24 h, tokens and cost of the month, failing profiles, clients, conversations, public assistants), nine settings, buttons (test all profiles, links). Anonymous |
| `GET /api/health` | `ok` / `degraded` (a failing profile) / `down` with the checks. Anonymous; the Docker health check asks it |
| `GET /api/state[/key]` | The values of the tiles |
| `GET/PUT /api/configure` | The settings |
| `POST /api/actions/testProfiles` | Tests every enabled profile |
| `GET /api/bindings` | The apps bound to `ai.openai` (the clients a broker or the Connections page made) |
| `PUT /api/bindings/ai.openai/{app}` | Makes or updates the app's client: `{"version":1,"managedBy":"matos","consumer":{"id","name"},"provider":{"url","internalUrl"},"params":{"model":"fast"},"renew":false}` → `{"variables":{"MATAI_URL":"<internal address>/v1","MATAI_KEY":"mai-…" (only when made now, else {"isSet":true}),"MATAI_MODEL":"fast"}}`; `409` for a client made by hand |
| `DELETE /api/bindings/ai.openai/{app}?managedBy=matos` | Removes it (`204`, `404` when there is none of that owner) |
| `GET /api/connections` | What MatAi uses, offers and adds to a home screen |

Access with `X-Api-Key: <MAT_API_KEY>` (or the engine key when `MAT_API_KEY` is not set) or a token of MatIdentity for the audience `matai`.

The **engine API** for MatOS before the bindings (`/api/v1`, header `X-Api-Key` = `MATAI_API_KEY`; `503 {"error"}` without a configured key, `401` for a wrong one; the cookie
of a session counts for nothing):

| Call | Body / answer |
|---|---|
| `GET /api/v1/status` | `{"ok":true,"app":"matai","version":"…","apiVersion":1,"openAiPath":"/v1"}` |
| `PUT /api/v1/clients/{id}` | id `[a-z0-9-]{2,64}`; `{"displayName":"…","managedBy":"matos","allowedAliases":["default","fast"] or null for all,"monthlyTokenBudget":null or a number,"renewSecret":false}` → `201`/`200` `{"id":"…","key":"…","created":bool}`; `key` only when the client was created or `renewSecret` was set; `409` when another `managedBy` (or nobody: made in MatAi) owns it |
| `GET /api/v1/clients` | `[{"id","displayName","managedBy","allowedAliases","monthlyTokenBudget","tokensThisMonth","lastUsedUtc"}]`, never a key |
| `DELETE /api/v1/clients/{id}?managedBy=matos` | `204`; `404` when there is none; `409` when another caller manages it (it stays) |
| `GET`/`PUT /api/v1/settings` | `{"setupCompleted":bool}` |

`allowedAliases` are names of virtual models. Errors are `{"error": "…"}` with `400`, `401`, `404`, `409` or `503`.

**Sign-in through MatIdentity** (optional): with `MATIDENTITY_AUTHORITY` the sign-in page goes straight to MatIdentity (`?local=1` shows the password form), the
redirect address is `/signin-oidc`, the signed-out address `/signout-callback-oidc`, the back-channel logout `/signout-backchannel`. A person of MatIdentity
gets an account with the role of the claim `role` (`admin` or `user`); an account here with the same address is linked only after it signed in once with its own
password.

## How it works

```
/data
├─ matai.db               SQLite: people, sessions, profiles (keys encrypted), virtual models and routes, clients (keys hashed), usage, prompt logs,
│                         prices, conversations, assistants, transcripts, credentials (secrets encrypted), agents and their grants, the tool log,
│                         automations (webhook tokens hashed) and their runs, activity
├─ config/system.json     JSON: the settings
├─ files/                 the files of the chat under random names, with their text and their small pictures; gone with their conversation
└─ dataprotection-keys/   the keys of Data Protection: cookies, the provider keys of the profiles, the secrets of the vault, TOTP secrets
```

- A request: the key of the client → the virtual model (on its list?) → the limits of client, model and pair → the base instructions, the parameters, the cap
  of the output → the routes in order until one answers → usage and cost recorded (by one writer, so a burst of requests does not wait on SQLite in parallel).
- More in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Development

Stack: ASP.NET Core 10 (Razor Pages), C#, SQLite via EF Core, plain JavaScript. No Node build step.

```bash
dotnet build MatAi.slnx               # 0 warnings expected
dotnet test                           # unit tests and the whole site in memory against a local fake provider (never a real one)
./scripts/redeploy.ps1                # rebuild the container and redeploy the dev stack
./scripts/redeploy.ps1 -Fresh         # ... with a clean data volume
./scripts/update-matui.ps1            # bring a newer MatUi from a running MatDesign into wwwroot/matui
```

The dev stack is the app plus a SQLite web viewer on `http://localhost:2311`. The browser check (`tests/e2e`, Playwright's own headless shell) runs against
it with a fake OpenAI-compatible server on its network (`tests/e2e/stub`, alias `ollama`, which also plays a model that calls tools) and a throwaway SSH server
(alias `sshd`): the forms, the API with a routing policy, a binding, the chat, an agent that runs, waits for approval and is denied on a real sshd, every page
light, dark and on a phone; it removes what it makes.

```bash
docker run -d --name matai-dev-stub --network matai-dev_default --network-alias ollama -v "$PWD/tests/e2e/stub:/stub:ro" node:22-alpine node /stub/server.js
docker run -d --name matai-e2e-sshd --network matai-dev_default --network-alias sshd node:22-alpine sh -c "apk add --no-cache openssh >/dev/null && ssh-keygen -A && adduser -D -s /bin/sh deploy && sed -i 's/^deploy:!/deploy:*/' /etc/shadow && exec /usr/sbin/sshd -D -e"
cd tests/e2e && npm install && node run.js http://localhost:2310
docker rm -f matai-dev-stub matai-e2e-sshd
``` In `Development` the account **`admin@example.com` / `Start12345`** exists and the
engine key is `dev-key`.

### Branches and versions

| Branch | Purpose | Image tag | Version |
|---|---|---|---|
| `main` | Release | `latest`, `release`, `<version>` | `<major>.<minor>.<build>-<yyyyMMdd>` |
| `dev` | Development | `nightly`, `<version>` | `nightly-<build>-<yyyyMMdd>` |
| local | – | – | `local-<yyyyMMdd>` |

## Status

| Area | Status |
|---|---|
| OpenAI-compatible API: chat (streaming, tools, images), models, embeddings | ✅ |
| Providers: OpenAI, Anthropic, Gemini, Mistral, Azure OpenAI, OpenAI-compatible (Ollama, LM Studio, vLLM) | ✅ (tested against a fake server) |
| A ChatGPT account (device sign-in, encrypted tokens renewed on their own, chat with tools and streams, the plan's limit) | ✅ (tested against a fake OpenAI; not yet with a real account) |
| Virtual models: routes with fallbacks, base instructions, parameters, limits on three levels | ✅ |
| Clients, usage per client / model / day, price table, prompt logging (off by default) | ✅ |
| Chat for signed-in people | ✅ |
| Public assistants: page, widget, limits per visitor, budget, question, transcripts by choice | ✅ |
| Platform contract 2: `ai.openai` bindings, the Connections page; the engine API; sign-in through MatIdentity with back-channel logout | ✅ |
| Routing policies (app, tag, model; send elsewhere or refuse), global, model and app instructions, client tags | ✅ |
| Agents in the chat: a vault (SSH keys, passwords, API tokens, MCP servers), grants, SSH / HTTP / MCP tools, approve or deny, the tool log | ✅ (tested against a fake model and a real sshd) |
| Automations: schedules (interval, daily, weekly in a time zone), webhook with a token, a budget per run, approval on the run's page, the weekly security audit | ✅ (tested against a fake model and a real sshd) |
| A run's report by mail through MatSMTP (every run or only problems, the waiting call, the link; *Mail it again*) | ✅ (tested against an SMTP server of the browser check) |
| `ai.tools`: MatOS (or any app with an MCP server) reaches the vault by itself, a key MatAi makes, fixed while the binding lasts, granted to agents by an administrator | ✅ (tested through MatOS: installed, bound, an agent reads MatOS and an approved destructive tool runs without a second confirm) |
| Agents outside MatAi as clients | Planned: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#automations) |
| Signing in with a ChatGPT subscription | ✗ not built: there is no documented, permitted way for a server to use a ChatGPT subscription; use an API key |

## License

No license file is included yet. If you intend others to reuse this, add a `LICENSE` (for example MIT) at the repo root.
