// The browser check of MatAi against the running dev stack (./scripts/redeploy.ps1) and the fake OpenAI-compatible server of stub/ on its network
// (alias "ollama", so a profile of the kind Ollama finds it at its default address; never a real provider, never a real key):
//   docker run -d --name matai-dev-stub --network matai-dev_default --network-alias ollama -v <tests/e2e/stub>:/stub:ro node:22-alpine node /stub/server.js
//   cd tests/e2e && npm install && node run.js [http://localhost:2310]
// It signs in with the test account, makes a profile (Ollama), two virtual models, a client, a routing policy and a binding of ai.openai through the real forms
// and the platform API, calls /v1 with the client's key (the policy decides, X-MatAi-Policy says so), chats in the chat (a streamed answer), opens every page
// light, dark and on a phone (no script error, nothing wider than the screen) and removes everything it made. MATAI_E2E_KEY is the platform key (default dev-key).
// The agents: an SSH key made in the vault, its public key put into a throwaway sshd on the dev network (alias "sshd", user deploy), an agent granted it; in the
// chat an allowed command runs by itself, a change waits and runs once approved, a denied one never runs; the host key is pinned, the tool log has every call:
//   docker run -d --name matai-e2e-sshd --network matai-dev_default --network-alias sshd node:22-alpine sh -c "apk add --no-cache openssh >/dev/null && ssh-keygen -A
//     && adduser -D -s /bin/sh deploy && sed -i 's/^deploy:!/deploy:*/' /etc/shadow && exec /usr/sbin/sshd -D -e"
// The automations: one runs by hand and on its webhook (a token shown once) with the agent's allowed command, one stops at a change until it is approved on
// the run's page; the audit's template and the run pages are checked like every page.
// MATAI_E2E_SSHD names that container (default matai-e2e-sshd); "off" leaves the agents out. Remove the container afterwards.
// The report by mail: with the stack started with MATSMTP_HOST=ollama MATSMTP_PORT=2025 MATSMTP_USERNAME=matai MATSMTP_PASSWORD=x MATSMTP_FROM=matai@example.test
// and MAT_PUBLIC_URL=<base>, the runs mail through the real sender to the SMTP server of the stub (MATAI_E2E_STUB names its container, default matai-dev-stub),
// which this check reads; MATAI_E2E_MAIL=off leaves it out.
// The route form: each route's model is a list of the chosen profile's models (loaded when the profile or the kind changes), "Another name …" a typed one; a
// route with a profile and no model is refused, never saved as a model without a route.
// Without Docker (a `dotnet run` of the site on its own port and the stub started with node): MATAI_E2E_STUB_URL=http://127.0.0.1:<stub port> is where both
// MatAi and this check reach the stub (the profile is then OpenAI-compatible at that address, the ChatGPT sign-in is confirmed over HTTP); start the site with
// MatAi__ChatGpt__Issuer=<that address> and MatAi__ChatGpt__BackendBase=<that address>/backend-api/codex, and run with MATAI_E2E_SSHD=off MATAI_E2E_MAIL=off.
// With MAT_FRAME_ANCESTORS=<that address> too, AI Chat is checked in a frame of the stub's origin, as in the window of MatOS's home screen (chat.js).
// AI Chat (/ and /Chat) has its own check: chat.js. MATAI_E2E_SHOTS=<folder> keeps pictures.
// The connectors (the start page, the form of a connector, web_fetch, a WhatsApp number's signed webhook; with MATAI_E2E_CHROME a headless Chrome, with
// MATAI_E2E_IMAP and MATAI_E2E_SMTP a mail server whose mail starts an automation that answers): connectors.js.
const { chromium } = require('playwright-core');
const checkChat = require('./chat');
const checkFiles = require('./files');
const checkConnectors = require('./connectors');
const { execFileSync } = require('child_process');

const base = (process.argv[2] || 'http://localhost:2310').replace(/\/$/, '');
const platformKey = process.env.MATAI_E2E_KEY || 'dev-key';
const EMAIL = 'admin@example.com', PASS = 'Start12345'; // the test account of every Mat app (Development only)
const tag = 'e2e' + Date.now().toString(36);
const sshd = process.env.MATAI_E2E_SSHD || 'matai-e2e-sshd';
const inSshd = command => execFileSync('docker', ['exec', sshd, 'sh', '-c', command], { encoding: 'utf8' }).trim();
const stub = process.env.MATAI_E2E_STUB || 'matai-dev-stub';
const mailOn = process.env.MATAI_E2E_MAIL !== 'off';
const stubUrl = (process.env.MATAI_E2E_STUB_URL || '').replace(/\/$/, '');

// A route of the form's first row: the profile, then its model from the list the page loads for it (or "Another name …" and the field).
async function routeTo(page, profileId, model) {
  if (await page.locator('.ai-routes .ai-route').count() === 0) { await page.click('[data-route-add]'); }
  const row = page.locator('.ai-routes .ai-route').first();
  await row.locator('select[name$=".ProfileId"]').selectOption(String(profileId));
  const pick = row.locator('[data-model-pick]');
  const listed = await pick.locator(`option[value="${model}"]`).waitFor({ state: 'attached', timeout: 15000 }).then(() => true, () => false);
  if (listed) {
    await pick.selectOption(model);
  } else {
    if (await pick.isVisible()) { await pick.selectOption({ label: 'Another name …' }); }
    await row.locator('[data-model-name]').fill(model);
  }
}

// The options of the model list of a row once it is filled (the visible list, or none when the provider cannot list).
async function modelOptions(page, n = 0) {
  await page.waitForFunction(i => {
    const hint = document.querySelectorAll('.ai-routes .ai-route')[i]?.querySelector('[data-model-hint]');
    return hint && !/Loading/.test(hint.textContent);
  }, n, { timeout: 15000 }).catch(() => {});
  return (await page.locator('.ai-routes .ai-route').nth(n).locator('[data-model-pick] option').allTextContents()).filter(t => !['Another name …', 'Choose a model …'].includes(t));
}
// What the SMTP server of the stub kept.
const sentMail = () => JSON.parse(execFileSync('docker', ['exec', stub, 'wget', '-qO-', 'http://127.0.0.1:11434/mail'], { encoding: 'utf8' }));
// The mails whose subject has the text, once there are at least so many (10 s at most).
async function mailsAbout(page, text, atLeast = 1) {
  for (let i = 0; i < 20; i++) {
    const found = sentMail().filter(m => m.subject.includes(text));
    if (found.length >= atLeast) { return found; }
    await page.waitForTimeout(500);
  }
  return sentMail().filter(m => m.subject.includes(text));
}
const problems = [];
let checks = 0;

function expect(ok, what) {
  checks++;
  if (!ok) { problems.push(what); console.log('  FAIL ' + what); } else { console.log('  ok   ' + what); }
}

async function submit(page, selector = '.mat-btn-row button.mat-btn--primary') {
  await Promise.all([page.waitForLoadState('networkidle'), page.click(selector)]);
  const errors = (await page.locator('.mat-error:not(:empty), .mat-summary li').allTextContents()).filter(t => t.trim());
  if (errors.length) { problems.push(page.url() + ': ' + errors.join(' | ')); }
}

// A button with data-confirm opens the toolkit's dialog: its last button goes ahead; then the post and its redirect are waited for (a next goto would race them).
async function confirmed(page, selector) {
  await page.click(selector);
  await Promise.all([page.waitForEvent('framenavigated', { predicate: f => f === page.mainFrame() }), page.locator('dialog[open] .mat-dialog__foot button[value=ok], dialog[open] button[value=ok]').last().click()]);
  await page.waitForLoadState('networkidle');
}

async function idOf(page, list, text) {
  await page.goto(`${base}/${list}?q=${encodeURIComponent(text)}`);
  const href = await page.locator(`a[href*="/${list}/Edit?id="]`).first().getAttribute('href');
  return href ? Number(new URL(href, base).searchParams.get('id')) : null;
}

// Removes what this check makes (also what a run that stopped halfway left): the conversations of the check, then every policy, client, virtual model and profile
// whose name or id starts with "e2e", each through its page.
async function sweep(page) {
  // The chats of the check (by their first question or the name it gave them), through the chat's own API with the token of the page.
  await page.goto(base + '/Chat');
  const chats = await page.$$eval('li[data-conv]', items => items
    .filter(li => /Hello from the browser check|run: uptime|Renamed e2e|Throwaway e2e|Image e2e|Files e2e|tool: file_|tool: web_fetch|tool: browser_/.test(li.textContent))
    .map(li => Number(li.getAttribute('data-conv'))));
  for (const id of chats) {
    await page.evaluate(conversationId => fetch('/chat/api/delete', {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', RequestVerificationToken: document.querySelector('input[name="__RequestVerificationToken"]').value },
      body: JSON.stringify({ conversationId }),
    }), id);
  }
  for (const list of ['Automations', 'Agents', 'Credentials', 'Policies', 'Clients', 'Models', 'Profiles']) {
    for (let i = 0; i < 20; i++) {
      await page.goto(`${base}/${list}?q=e2e`);
      const edit = page.locator(`a[href*="/${list}/Edit?id="]`).first();
      if (!(await edit.count())) { break; }
      await page.goto(new URL(await edit.getAttribute('href'), base).href);
      await confirmed(page, 'button[formaction*="handler=Delete"]');
    }
  }
}

async function layoutOk(page, label) {
  const wide = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(wide <= 1, `${label}: nothing wider than the screen (${wide}px)`);
}

(async () => {
  const browser = await chromium.launch({ ...__launchTarget('msedge'), headless: true });
  const ctx = await browser.newContext({ viewport: { width: 1360, height: 900 }, permissions: ['clipboard-read', 'clipboard-write'] });
  const page = await ctx.newPage();
  page.on('pageerror', e => problems.push('JS: ' + e.message));
  // A check that makes a request fail on purpose names its address here first: that one error of the browser is expected (chat.js: a refused edit).
  const expectedErrors = [];
  page.on('console', m => {
    if (m.type() !== 'error') { return; }
    const at = (m.location() && m.location().url) || '';
    const known = expectedErrors.findIndex(u => at.includes(u));
    if (known >= 0) { expectedErrors.splice(known, 1); return; }
    problems.push('console: ' + m.text());
  });

  console.log('sign in');
  await page.goto(base + '/Account/Login?local=1');
  await page.fill('[name="Input.Username"]', EMAIL);
  await page.fill('[name="Input.Password"]', PASS);
  await Promise.all([page.waitForLoadState('networkidle'), page.click('button[type=submit]')]);
  expect(!page.url().includes('/Account/Login'), 'the test account signs in');
  const cookies = await ctx.cookies();
  await sweep(page);

  console.log(stubUrl ? `an OpenAI-compatible profile at the stub (${stubUrl})` : 'a profile of the kind Ollama at its default address');
  await page.goto(base + '/Profiles/Edit');
  await page.fill('[name="Input.Name"]', `Local ${tag}`);
  if (stubUrl) {
    await page.selectOption('[name="Input.Kind"]', 'OpenAiCompatible');
    await page.fill('[name="Input.BaseUrl"]', stubUrl + '/v1');
  } else {
    await page.selectOption('[name="Input.Kind"]', 'Ollama');
  }
  await submit(page);
  const profileId = await idOf(page, 'Profiles', tag);
  expect(profileId, 'the profile is saved');
  await page.goto(`${base}/Profiles/Edit?id=${profileId}`);
  await Promise.all([page.waitForLoadState('networkidle'), page.click('button[formaction*="handler=Test"]')]);
  expect(/llama3\.1:8b|answers|ok/i.test(await page.locator('main').innerText()), 'the test of the profile reaches the stub and names its models');

  console.log('the route form: a list of the models of the chosen profile');
  await page.goto(base + '/Models/Edit');
  expect(await page.locator('.ai-routes .ai-route select[name$=".ProfileId"]').first().inputValue() === '', 'a new model\'s row chooses no profile (it cannot look like a route)');
  await page.locator('.ai-routes .ai-route select[name$=".ProfileId"]').first().selectOption(String(profileId));
  const chatOptions = await modelOptions(page);
  expect(chatOptions.includes('llama3.1:8b') && chatOptions.includes('qwen2.5:7b') && !chatOptions.includes('nomic-embed-text'),
    `the list offers the profile's chat models (${chatOptions.join(', ')})`);
  const firstPick = page.locator('.ai-routes [data-model-pick]').first();
  expect(await page.locator('.ai-routes [data-model-name]').first().inputValue() === '' && await firstPick.inputValue() === ''
    && (await firstPick.locator('option:checked').innerText()) === 'Choose a model …' && await page.locator('.ai-routes [data-model-name]').first().isHidden(),
    'a key\'s list chooses nothing by itself (the first is often no chat model): "Choose a model …", the field hides behind the list');
  await firstPick.selectOption('qwen2.5:7b');
  expect(await page.locator('.ai-routes [data-model-name]').first().inputValue() === 'qwen2.5:7b', 'a model of the list goes into the field');
  await page.selectOption('#Input_Kind', 'Embedding');
  const embedOptions = await modelOptions(page);
  expect(embedOptions.length === 1 && embedOptions[0] === 'nomic-embed-text', `an embedding model gets the embedding models (${embedOptions.join(', ')})`);
  expect(await page.locator('.ai-routes [data-model-name]').first().inputValue() === '', 'a chat model of the list does not stay when the kind changes');
  await page.selectOption('#Input_Kind', 'Chat');
  await modelOptions(page);
  await page.locator('.ai-routes [data-model-pick]').first().selectOption({ label: 'Another name …' });
  expect(await page.locator('.ai-routes [data-model-name]').first().isVisible(), '"Another name …" opens the field');
  await page.fill('[name="Input.Name"]', `${tag}-empty`);
  await page.fill('.ai-routes [data-model-name]', '');
  await Promise.all([page.waitForLoadState('networkidle'), page.click('.mat-btn-row button.mat-btn--primary')]);
  expect((await page.locator('main').innerText()).includes('Every route needs the name of the model at the provider.'), 'a profile without a model is refused, not saved without a route');
  expect(!(await (await page.request.get(base + '/Models?q=' + tag + '-empty')).text()).includes(`${tag}-empty<`), 'and nothing was saved');

  console.log('a route to a name the profile does not list is named on the page of its model');
  await page.goto(base + '/Models/Edit');
  await page.fill('[name="Input.Name"]', `${tag}-typo`);
  await routeTo(page, profileId, 'qwen-typo');
  await submit(page);
  const typoId = await idOf(page, 'Models', `${tag}-typo`);
  await page.goto(`${base}/Models/Edit?id=${typoId}`);
  await modelOptions(page);
  const typoHint = page.locator('.ai-routes [data-model-hint]').first();
  expect((await typoHint.innerText()).includes('qwen-typo is not among the models of this profile') && await typoHint.evaluate(e => e.classList.contains('mat-text-warning'))
    && await page.locator('.ai-routes [data-model-name]').first().isVisible(), 'the name stays in the field with a warning under it');
  await page.locator('.ai-routes [data-model-pick]').first().selectOption('qwen2.5:7b');
  expect((await typoHint.innerText()) === '', 'choosing a model of the list takes the warning away');

  console.log('two virtual models');
  for (const [name, model] of [[`${tag}-chat`, 'qwen2.5:7b'], [`${tag}-local`, 'llama3.1:8b']]) {
    await page.goto(base + '/Models/Edit');
    await page.fill('[name="Input.Name"]', name);
    await routeTo(page, profileId, model);
    await submit(page);
  }
  const chatModelId = await idOf(page, 'Models', `${tag}-chat`);
  const localModelId = await idOf(page, 'Models', `${tag}-local`);
  expect(chatModelId && localModelId, 'both virtual models are saved');

  console.log('a client with instructions and a tag, its key shown once');
  await page.goto(base + '/Clients/Edit');
  await page.fill('[name="Input.ApiId"]', `${tag}-app`);
  await page.fill('[name="Input.DisplayName"]', `App ${tag}`);
  await page.fill('[name="Input.Instructions"]', 'Answer briefly.');
  await page.fill('[name="Input.Tags"]', 'private');
  await submit(page);
  const env = await page.locator('#client-env').innerText();
  const key = (/MATAI_KEY=(\S+)/.exec(env) || [])[1];
  expect(key && key.startsWith('mai-'), 'the key is shown after the save');

  console.log('a routing policy');
  await page.goto(base + '/Policies/Edit');
  await page.fill('[name="Input.Name"]', `Private stays local ${tag}`);
  await page.selectOption('[name="Input.ClientApiId"]', `${tag}-app`);
  await page.selectOption('[name="Input.RequestedModel"]', `${tag}-chat`);
  await page.selectOption('[name="Input.Action"]', 'Route');
  await page.selectOption('[name="Input.TargetModel"]', `${tag}-local`);
  await submit(page);
  expect((await page.locator('main').innerText()).includes(`Private stays local ${tag}`), 'the policy is in the list');
  const policyHref = await page.locator(`a:has-text("Private stays local ${tag}")`).getAttribute('href');

  console.log('the OpenAI-compatible API with the key: the policy decides');
  const api = await page.request.post(base + '/v1/chat/completions', {
    headers: { Authorization: `Bearer ${key}`, 'Content-Type': 'application/json', 'X-MatAi-Tags': 'e2e' },
    data: { model: `${tag}-chat`, messages: [{ role: 'user', content: 'ping' }] },
  });
  const answer = await api.json();
  expect(api.status() === 200, `/v1/chat/completions answers 200 (${api.status()})`);
  expect((api.headers()['x-matai-policy'] || '').includes(`model=${tag}-local`), 'X-MatAi-Policy names the policy and the model it sent the request to');
  // The stub counts what it got: the instructions of the app (a system message) and the question.
  expect(/It saw 2 message\(s\), 1 of them instructions/.test(answer.choices?.[0]?.message?.content || ''), 'the instructions of the app went along');
  const models = await (await page.request.get(base + '/v1/models', { headers: { Authorization: `Bearer ${key}` } })).json();
  expect(models.data?.some(m => m.id === `${tag}-chat`), '/v1/models lists the virtual models of the client');

  console.log('a binding of ai.openai, as MatOS makes it');
  const consumer = `${tag}-bound`;
  const bound = await page.request.put(`${base}/api/bindings/ai.openai/${consumer}`, {
    headers: { 'X-Api-Key': platformKey },
    data: { version: 1, managedBy: 'matos', consumer: { id: consumer, name: `Bound ${tag}` }, provider: { internalUrl: 'http://matai:2310' }, params: { model: `${tag}-chat` }, renew: false },
  });
  const variables = (await bound.json()).variables || {};
  expect(bound.status() === 200 && variables.MATAI_URL === 'http://matai:2310/v1' && String(variables.MATAI_KEY).startsWith('mai-') && variables.MATAI_MODEL === `${tag}-chat`, 'the binding answers MATAI_URL, MATAI_KEY and MATAI_MODEL');
  await page.goto(base + '/Connections');
  expect((await page.locator('main').innerText()).includes(`Bound ${tag}`), 'the Connections page lists the bound app');

  const chatPage = await checkChat({ base, page, browser, cookies, tag, expect, layoutOk, stubUrl, shots: process.env.MATAI_E2E_SHOTS, chatModelId, expectedErrors });
  const filesPage = await checkFiles({ base, page, browser, cookies, tag, expect, layoutOk, idOf, submit, shots: process.env.MATAI_E2E_SHOTS, expectedErrors });
  const connectorPages = await checkConnectors({ base, page, tag, expect, submit, idOf, confirmed, stubUrl, shots: process.env.MATAI_E2E_SHOTS });

  const agentPages = [];
  if (sshd !== 'off') {
    console.log('the vault: an SSH key pair made in MatAi, its public key into the sshd');
    await page.goto(base + '/Credentials/Edit');
    await page.fill('[name="Input.Name"]', `${tag}-web`);
    await page.fill('[name="Input.Host"]', 'sshd');
    await page.fill('[name="Input.Username"]', 'deploy');
    await page.fill('[name="Input.Note"]', 'The throwaway server of the browser check');
    await submit(page);
    const publicKey = (await page.locator('#public-key').innerText()).trim();
    expect(publicKey.startsWith('ssh-ed25519 '), 'the new key pair shows its public key, and only that');
    expect(!(await page.content()).includes('PRIVATE KEY'), 'the private key is never in the page');
    const credentialId = Number(new URL(page.url()).searchParams.get('id'));
    inSshd(`mkdir -p /home/deploy/.ssh && echo '${publicKey}' > /home/deploy/.ssh/authorized_keys && chown -R deploy /home/deploy/.ssh && chmod 700 /home/deploy/.ssh && chmod 600 /home/deploy/.ssh/authorized_keys && rm -f /tmp/e2e-approved`);

    console.log('an agent that may use it, uptime allowed');
    await page.goto(base + '/Agents/Edit');
    await page.fill('[name="Input.Name"]', `${tag}-ops`);
    await page.fill('[name="Input.Description"]', 'Looks after the test server');
    await page.selectOption('[name="Input.VirtualModel"]', `${tag}-chat`);
    await page.check(`input[name="Input.CredentialIds"][value="${credentialId}"]`);
    await page.fill('[name="Input.AllowedCommands"]', 'uptime\ncat /etc/hostname');
    await submit(page);
    const agentId = await idOf(page, 'Agents', tag);
    expect(agentId, 'the agent is saved');
    expect((await page.locator('main').innerText()).includes(`${tag}-web`), 'the list says what the agent may use');

    console.log('the chat with the agent: an allowed command runs by itself');
    await page.goto(`${base}/Chat?agent=${agentId}`);
    await page.fill('.ai-composer textarea', 'run: uptime');
    await page.click('[data-send]');
    const ran = await page.locator('.ai-tool .ai-tool__state', { hasText: /^Ran$/ }).first().waitFor({ timeout: 30000 }).then(() => true, () => false);
    expect(ran, 'uptime ran over SSH without asking');
    const said = await page.locator('.ai-msg--assistant .ai-msg__body', { hasText: 'load average' }).last().waitFor({ timeout: 15000 }).then(() => true, () => false);
    expect(said, 'the agent answers with what the server said');
    await page.waitForLoadState('networkidle');
    const conversation = new URL(page.url()).searchParams.get('c');
    expect(conversation, 'the conversation has its address');

    console.log('a change waits for approval, then runs once');
    await page.fill('.ai-composer textarea', 'run: touch /tmp/e2e-approved');
    await page.click('[data-send]');
    await page.locator('.ai-approval [data-decide="approve"]').waitFor({ timeout: 15000 });
    expect(inSshd('test -e /tmp/e2e-approved && echo yes || echo no') === 'no', 'nothing ran before the approval');
    await page.click('.ai-approval [data-decide="approve"]');
    const approved = await page.locator('.ai-tool .ai-tool__state', { hasText: 'Approved and ran' }).first().waitFor({ timeout: 30000 }).then(() => true, () => false);
    expect(approved, 'the approved command ran');
    expect(inSshd('test -e /tmp/e2e-approved && echo yes || echo no') === 'yes', 'the file exists on the server');
    await page.waitForLoadState('networkidle');

    console.log('a denied change never runs');
    await page.fill('.ai-composer textarea', 'run: rm -f /tmp/e2e-approved');
    await page.click('[data-send]');
    await page.locator('.ai-approval [data-decide="deny"]').waitFor({ timeout: 15000 });
    await page.click('.ai-approval [data-decide="deny"]');
    const denied = await page.locator('.ai-tool .ai-tool__state', { hasText: 'Denied' }).first().waitFor({ timeout: 15000 }).then(() => true, () => false);
    expect(denied, 'the denial is shown');
    await page.waitForLoadState('networkidle');
    expect(inSshd('test -e /tmp/e2e-approved && echo yes || echo no') === 'yes', 'the denied command did not run');

    console.log('the conversation, the host key, the log');
    await page.goto(`${base}/Chat?c=${conversation}`);
    expect(await page.locator('.ai-tool').count() === 3, 'the conversation shows its three tool calls');
    expect(await page.locator('.ai-approval').count() === 0, 'nothing waits any more');
    await page.goto(`${base}/Credentials/Edit?id=${credentialId}`);
    const pinned = await page.locator('.mat-kv strong', { hasText: 'SHA256:' }).allInnerTexts();
    expect(pinned.some(t => /^ssh-ed25519 SHA256:/.test(t)), 'the host key of the sshd is pinned');
    await page.goto(`${base}/Agents/Runs?agent=${agentId}`);
    const log = await page.locator('main').innerText();
    expect(log.includes('uptime') && log.includes('touch /tmp/e2e-approved') && log.includes('rm -f /tmp/e2e-approved'), 'the tool log has every call');
    const runHref = await page.locator('a[href*="/Agents/Run?id="]').first().getAttribute('href');

    // Waits until the page of an automation's run (it loads itself again while the run is open) shows one of the states.
    async function runEnds(states, timeout = 45000) {
      const end = Date.now() + timeout;
      while (Date.now() < end) {
        const state = (await page.locator('.mat-card__head .mat-pill').first().innerText().catch(() => '')).trim();
        if (states.includes(state)) { return state; }
        await page.waitForTimeout(1000);
        await page.reload({ waitUntil: 'networkidle' }).catch(() => {});
      }
      return null;
    }

    console.log('an automation: by hand, with its webhook');
    await page.goto(base + '/Automations/Edit');
    if (mailOn) {
      expect((await page.locator('main').textContent()).includes('Through MatSMTP (ollama:2025) as matai@example.test.'), 'the form says where the mail goes');
      expect(await page.inputValue('[name="Input.MailWhen"]') === 'EveryRun' && await page.inputValue('[name="Input.MailTo"]') === EMAIL, 'a new automation mails its report to its maker');
    }
    await page.fill('[name="Input.Name"]', `${tag}-check`);
    await page.selectOption('[name="Input.AgentId"]', String(agentId));
    await page.fill('[name="Input.Task"]', 'run: uptime');
    await page.check('[name="Input.WebhookEnabled"]');
    await submit(page);
    expect(page.url().includes('/Automations/Edit?id='), 'with the webhook on it stays on its page for the token');
    const automationId = Number(new URL(page.url()).searchParams.get('id'));
    await confirmed(page, 'button[formaction*="handler=NewToken"]');
    const call = await page.locator('#hook-curl').innerText();
    const hookToken = (/Bearer (mah-\S+)"/.exec(call) || [])[1];
    expect(hookToken, 'the token of the webhook is shown once, in a call to copy');
    await page.goto(`${base}/Automations?q=${tag}`);
    await Promise.all([page.waitForURL(/\/Automations\/Run\?id=/), page.click('button[formaction*="handler=Run"]')]);
    expect(await runEnds(['Done', 'Failed']) === 'Done', 'the run by hand ends');
    expect((await page.locator('main').innerText()).includes('load average'), 'its report has what the server said');
    if (mailOn) {
      const runId = new URL(page.url()).searchParams.get('id');
      const [report] = await mailsAbout(page, `${tag}-check: the report of run ${runId}`);
      expect(report && report.to.includes(EMAIL) && report.user === 'matai' && report.from === 'matai@example.test', 'the report went through the SMTP server, signed in as the relay user, to the maker');
      expect(report && report.text.includes('load average') && report.text.includes(`${base}/Automations/Run?id=${runId}`), 'the mail has the report and the link to the run');
      await page.reload({ waitUntil: 'networkidle' });
      expect((await page.locator('main').textContent()).includes('to ' + EMAIL), 'the run says where its mail went');
      await Promise.all([page.waitForLoadState('networkidle'), page.click('button[formaction*="handler=Mail"]')]);
      expect((await mailsAbout(page, `${tag}-check: the report of run ${runId}`, 2)).length === 2, 'Mail it again sends it once more');
    }
    const hooked = await page.request.post(`${base}/hooks/automations/${automationId}`, { headers: { Authorization: `Bearer ${hookToken}` }, data: { input: 'from the browser check' } });
    expect(hooked.status() === 202, `the webhook starts a run (${hooked.status()})`);
    const wrong = await page.request.post(`${base}/hooks/automations/${automationId}`, { headers: { Authorization: 'Bearer mah-wrong' }, data: {} });
    expect(wrong.status() === 401, 'a wrong token is refused');
    const hookRun = (await hooked.json()).run;
    await page.goto(`${base}/Automations/Run?id=${hookRun}`);
    expect(await runEnds(['Done', 'Failed']) === 'Done', 'the run of the webhook ends');
    expect((await page.locator('main').textContent()).includes('from the browser check'), 'the run shows what the webhook sent');

    console.log('an automation that stops at a change until it is approved');
    inSshd('rm -f /tmp/e2e-auto');
    await page.goto(base + '/Automations/Edit');
    await page.fill('[name="Input.Name"]', `${tag}-change`);
    await page.selectOption('[name="Input.AgentId"]', String(agentId));
    await page.fill('[name="Input.Task"]', 'run: touch /tmp/e2e-auto');
    if (mailOn) { await page.selectOption('[name="Input.MailWhen"]', 'Problems'); }
    await submit(page);
    await page.goto(`${base}/Automations?q=${tag}-change`);
    await Promise.all([page.waitForURL(/\/Automations\/Run\?id=/), page.click('button[formaction*="handler=Run"]')]);
    expect(await runEnds(['Waits for approval', 'Failed', 'Done']) === 'Waits for approval', 'the run stops and waits for approval');
    expect(inSshd('test -e /tmp/e2e-auto && echo yes || echo no') === 'no', 'nothing ran before the approval');
    if (mailOn) {
      const [note] = await mailsAbout(page, `${tag}-change: run `);
      expect(note && note.subject.endsWith('waits for your approval') && note.text.includes('    touch /tmp/e2e-auto'), 'a run that waits mails the call it waits for');
    }
    const waitingRun = page.url();
    await page.goto(base + '/Automations');
    expect(await page.locator('.mat-nav__badge--warn').count() > 0, 'the menu shows that a run waits');
    await page.goto(waitingRun);
    await Promise.all([page.waitForLoadState('networkidle'), page.click('button[formaction*="handler=Decide"][value="true"]')]);
    expect(await runEnds(['Done', 'Failed']) === 'Done', 'after the approval the run goes on and ends');
    expect(inSshd('test -e /tmp/e2e-auto && echo yes || echo no') === 'yes', 'the approved command ran on the server');
    if (mailOn) {
      await page.waitForTimeout(1500);
      expect(sentMail().filter(m => m.subject.includes(`${tag}-change: `)).length === 1, 'only problems: the run that then ends well mails nothing more');
    }
    const automationRun = new URL(page.url()).pathname + new URL(page.url()).search;
    agentPages.push('/Automations', `/Automations/Edit?id=${automationId}`, '/Automations/Edit?template=audit', '/Automations/Runs', automationRun);
    agentPages.push('/Agents', `/Agents/Edit?id=${agentId}`, '/Credentials', `/Credentials/Edit?id=${credentialId}`, '/Agents/Runs', runHref, `/Chat?c=${conversation}`);
  }

  const views = [['light', { viewport: { width: 1360, height: 900 }, colorScheme: 'light' }], ['dark', { viewport: { width: 1360, height: 900 }, colorScheme: 'dark' }],
    ['phone', { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }]];

  // A ChatGPT account, connected against the stub's OpenAI (never a real account): only when the stack was started with MATAI_CHATGPT_ISSUER=http://ollama:11434
  // and MATAI_CHATGPT_BACKEND=http://ollama:11434/backend-api/codex (MATAI_E2E_APP names its container, default matai-dev); otherwise only the form is checked,
  // and nothing asks OpenAI. MATAI_E2E_CHATGPT=off leaves the connection out; MATAI_E2E_SHOTS=<folder> keeps pictures of the connect screen.
  console.log('a ChatGPT account');
  let issuer = '';
  if (stubUrl) {
    issuer = stubUrl; // a local run: the site was started with MatAi__ChatGpt__Issuer=<the stub>
  } else {
    try { issuer = execFileSync('docker', ['exec', process.env.MATAI_E2E_APP || 'matai-dev', 'printenv', 'MatAi__ChatGpt__Issuer'], { encoding: 'utf8' }).trim(); } catch { issuer = ''; }
  }
  const chatgptOn = process.env.MATAI_E2E_CHATGPT !== 'off' && (issuer.startsWith('http://ollama') || (stubUrl !== '' && issuer === stubUrl));
  const shots = process.env.MATAI_E2E_SHOTS;
  await page.goto(base + '/Profiles/Edit');
  await page.selectOption('[name="Input.Kind"]', 'ChatGpt');
  expect(await page.locator('[name="Input.ApiKey"]').isHidden() && await page.locator('[name="Input.BaseUrl"]').isHidden(), 'a ChatGPT account asks for neither an address nor a key');
  expect((await page.locator('main').innerText()).includes('Your ChatGPT plan instead of an API key'), 'the form says what a ChatGPT account is');
  await page.fill('[name="Input.Name"]', `${tag}-chatgpt`);
  await submit(page);
  const chatgptId = await idOf(page, 'Profiles', `${tag}-chatgpt`);
  expect(chatgptId, 'the ChatGPT profile is saved');
  const chatgptPage = `/Profiles/Edit?id=${chatgptId}`;
  const chatgptPages = [chatgptPage];
  await page.goto(base + chatgptPage);
  expect(await page.locator('[data-chatgpt-connect]').isVisible(), 'its page offers to connect the account');
  if (!chatgptOn) {
    console.log('  (not connected: the stack does not point at the stub, see the head of this file)');
  } else {
    for (const [label, options] of views) {
      const view = await browser.newContext(options);
      await view.addCookies(cookies);
      const p = await view.newPage();
      p.on('pageerror', e => problems.push(`JS (${label}): ` + e.message));
      await p.goto(base + chatgptPage);
      // The first view starts the sign-in; the next ones open the page while it runs (the code is shown again: the reload case).
      if (await p.locator('[data-chatgpt-connect]').isVisible()) { await p.click('[data-chatgpt-connect]'); }
      await p.locator('[data-chatgpt-pending]').waitFor({ state: 'visible' });
      const shown = (await p.locator('[data-chatgpt-code]').innerText()).trim();
      expect(/^[A-Z0-9]{4}-[A-Z0-9]{5}$/.test(shown), `${label}: the connect screen shows OpenAI's code (${shown})`);
      expect(await p.locator('[data-chatgpt-link]').getAttribute('href') === issuer + '/codex/device', `${label}: the button leads to OpenAI's page for the code`);
      expect(/^\d+:\d\d$/.test((await p.locator('[data-chatgpt-left]').innerText()).trim()), `${label}: the time the code is valid counts down`);
      expect(await p.locator('[data-chatgpt-idle]').isHidden(), `${label}: Connect is gone while the code is shown`);
      await layoutOk(p, `${label} the connect screen`);
      if (shots) { await p.locator('[data-chatgpt]').screenshot({ path: `${shots}/chatgpt-connect-${label}.png` }); }
      await view.close();
    }

    // The person confirms the last code at "OpenAI"; the page notices it by itself and shows the account.
    await page.goto(base + chatgptPage);
    const code = (await page.locator('[data-chatgpt-code]').innerText()).trim();
    expect(await page.locator('[data-chatgpt-pending]').isVisible() && code.length > 0, 'a reload in the middle shows the code that is still valid');
    if (stubUrl) {
      await page.request.post(`${stubUrl}/codex/device/approve?code=${encodeURIComponent(code)}`);
    } else {
      execFileSync('docker', ['exec', stub, 'wget', '-qO-', '--post-data=', `http://127.0.0.1:11434/codex/device/approve?code=${code}`]);
    }
    await page.waitForSelector('[data-chatgpt] .mat-alert--success', { timeout: 30000 });
    const card = await page.locator('[data-chatgpt]').innerText();
    expect(card.includes('chatgpt-person@example.test') && card.includes('plus'), 'connected: the card names the account and its plan');
    expect(card.includes('gpt-stub, gpt-stub-mini'), 'connected: the card lists the models of the account');
    expect(!(await page.content()).includes('rt-stub-') && !(await page.content()).includes('eyJ'), 'no token reaches the page');
    if (shots) { await page.locator('[data-chatgpt]').screenshot({ path: `${shots}/chatgpt-connected.png` }); }

    console.log('  the next step: its page leads to a virtual model with the account\'s models');
    const use = page.locator('[data-use-profile]');
    expect(await use.isVisible(), 'connected: the page offers to use the profile');
    const unrouted = await use.locator('form').count() > 0;
    if (unrouted) {
      await page.waitForFunction(() => document.querySelectorAll('[data-use-profile] [data-model-pick] option').length > 1, null, { timeout: 15000 }).catch(() => {});
      const offered = (await use.locator('[data-model-pick] option').allTextContents()).filter(t => !['Another name …', 'Choose a model …'].includes(t));
      expect(offered.join(', ') === 'gpt-stub, gpt-stub-mini', `the models without a route can be routed here with one of the account's models (${offered.join(', ')})`);
    }
    if (shots) { await use.screenshot({ path: `${shots}/chatgpt-use.png` }); }
    await Promise.all([page.waitForLoadState('networkidle'), use.locator('a[href*="/Models/Edit?profile="]').click()]);
    expect(await page.locator('.ai-routes select[name$=".ProfileId"]').first().inputValue() === String(chatgptId), '"Add a virtual model with this profile" starts the route with it');
    const accountOptions = await modelOptions(page);
    expect(accountOptions.join(', ') === 'gpt-stub, gpt-stub-mini', `the route lists the account's models (${accountOptions.join(', ')})`);
    expect(await page.locator('.ai-routes [data-model-name]').first().inputValue() === 'gpt-stub', 'and takes the first the account lists (its own list is what the plan offers)');
    expect((await page.locator('.ai-routes select[name$=".ProfileId"] option:checked').first().innerText()).includes('(ChatGPT account)'), 'the profile is named with its kind');

    console.log('  a virtual model routed to the account, reached through /v1 with the app\'s key and in the chat');
    await page.fill('[name="Input.Name"]', `${tag}-gpt`);
    await submit(page);
    expect((await page.locator('main').innerText()).includes(`${tag}-gpt`) && !(await page.locator('.mat-alert--warning').count()), 'saved with its route, no warning');
    const viaAccount = await page.request.post(base + '/v1/chat/completions', {
      headers: { Authorization: `Bearer ${key}`, 'Content-Type': 'application/json' },
      data: { model: `${tag}-gpt`, messages: [{ role: 'user', content: 'ping' }] },
    });
    const said = (await viaAccount.json()).choices?.[0]?.message?.content || '';
    expect(viaAccount.status() === 200 && said === 'ChatGPT stub: ping', `/v1 answers through the ChatGPT account (${viaAccount.status()}: ${said})`);
    await page.goto(base + '/Chat');
    const chatPick = page.locator('#chat-composer [data-model]');
    expect(await chatPick.locator(`option[value="${tag}-gpt"]`).count() === 1, 'the chat offers the model');
    await chatPick.selectOption(`${tag}-gpt`);
    await page.fill('.ai-composer textarea', 'Hello from the browser check via ChatGPT');
    await page.click('[data-send]');
    const viaChat = await page.locator('.ai-msg--assistant .ai-msg__body', { hasText: 'ChatGPT stub' }).last().waitFor({ timeout: 15000 }).then(() => true, () => false);
    expect(viaChat, 'the chat answers through the ChatGPT account');
    await page.waitForLoadState('networkidle');
    const gptModelId = await idOf(page, 'Models', `${tag}-gpt`);
    chatgptPages.push(`/Models/Edit?id=${gptModelId}`, `/Models/Edit?profile=${chatgptId}`);
  }

  console.log('every page: light, dark, phone');
  const pages = [...agentPages, ...chatgptPages, ...connectorPages, '/', '/Chat', chatPage, filesPage, '/Profiles', `/Profiles/Edit?id=${profileId}`, '/Models', `/Models/Edit?id=${localModelId}`, '/Models/Edit', '/Agents/Edit',
    '/Assistants/Edit', '/Policies/Edit', '/Policies', policyHref, '/Clients', '/Clients/Edit',
    '/Usage', '/Usage?by=model', '/Prices', '/Assistants', '/Users', '/Activity', '/Connections', '/Settings', '/Account/Profile', '/Account/Security'];
  for (const [label, options] of views) {
    const view = await browser.newContext(options);
    await view.addCookies(cookies);
    const p = await view.newPage();
    p.on('pageerror', e => problems.push(`JS (${label}): ` + e.message));
    for (const path of pages) {
      const response = await p.goto(base + path);
      expect(response.status() === 200, `${label} ${path}: 200`);
      await layoutOk(p, `${label} ${path}`);
    }
    if (label === 'dark') { expect(await p.evaluate(() => matchMedia('(prefers-color-scheme: dark)').matches), 'dark: the system theme is dark'); }
    await view.close();
  }

  console.log('clean up');
  const unbound = await page.request.delete(`${base}/api/bindings/ai.openai/${consumer}?managedBy=matos`, { headers: { 'X-Api-Key': platformKey } });
  expect(unbound.status() === 204, 'the binding is removed by the broker that made it');
  await sweep(page);
  expect(!(await (await page.request.get(base + '/Profiles?q=' + tag)).text()).includes(`Local ${tag}`), 'everything it made is gone');
  if (sshd !== 'off') {
    const left = (await (await page.request.get(base + '/Agents?q=' + tag)).text()) + (await (await page.request.get(base + '/Credentials?q=' + tag)).text())
      + (await (await page.request.get(base + '/Automations?q=' + tag)).text());
    const chats = await (await page.request.get(base + '/Chat')).text();
    expect(!left.includes(`${tag}-ops`) && !left.includes(`${tag}-web`) && !left.includes(`${tag}-check`) && !left.includes(`${tag}-change`) && !chats.includes('run: uptime'),
      'the agent, its credential, the automations and the conversation are gone');
  }

  await browser.close();
  console.log(`\n${checks} checks, ${problems.length} problem(s)`);
  problems.forEach(p => console.log(' - ' + p));
  process.exit(problems.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(2); });

// On Windows, Playwright's own headless shell instead of Edge/Chrome: at start-up Edge checks whether the
// Windows account has a blank password by signing in without one, and that counts as a failed logon.
// Playwright gives every launch a fresh profile, so every run costs one, and ten lock the account.
// Elsewhere (CI on Linux) the channel stays as it was; on Windows without a headless shell it stops.
function __launchTarget(channel) {
  if (process.platform !== 'win32') return channel ? { channel } : {};
  const fs = process.getBuiltinModule('fs'), path = process.getBuiltinModule('path');
  const custom = process.env.PLAYWRIGHT_BROWSERS_PATH;
  const root = custom && custom !== '0' ? custom : path.join(process.env.LOCALAPPDATA || '', 'ms-playwright');
  const shells = fs.existsSync(root) ? fs.readdirSync(root).filter(d => d.startsWith('chromium_headless_shell-')) : [];
  shells.sort((a, b) => Number(b.split('-')[1]) - Number(a.split('-')[1]));
  for (const d of shells) {
    const exe = path.join(root, d, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe');
    if (fs.existsSync(exe)) return { executablePath: exe };
  }
  throw new Error(`No Playwright headless shell under ${root}: run "npx playwright-core install chromium-headless-shell" (never Edge or Chrome on Windows).`);
}
