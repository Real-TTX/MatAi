// The browser check of MatAi against the running dev stack (./scripts/redeploy.ps1) and the fake OpenAI-compatible server of stub/ on its network
// (alias "ollama", so a profile of the kind Ollama finds it at its default address; never a real provider, never a real key):
//   docker run -d --name matai-dev-stub --network matai-dev_default --network-alias ollama -v <tests/e2e/stub>:/stub:ro node:22-alpine node /stub/server.js
//   cd tests/e2e && npm install && node run.js [http://localhost:2310]
// It signs in with the test account, makes a profile (Ollama), two virtual models, a client, a routing policy and a binding of ai.openai through the real forms
// and the platform API, calls /v1 with the client's key (the policy decides, X-MatAi-Policy says so), chats in the chat (a streamed answer), opens every page
// light, dark and on a phone (no script error, nothing wider than the screen) and removes everything it made. MATAI_E2E_KEY is the platform key (default dev-key).
const { chromium } = require('playwright-core');

const base = (process.argv[2] || 'http://localhost:2310').replace(/\/$/, '');
const platformKey = process.env.MATAI_E2E_KEY || 'dev-key';
const EMAIL = 'admin@example.com', PASS = 'Start12345'; // the test account of every Mat app (Development only)
const tag = 'e2e' + Date.now().toString(36);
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

// A button with data-confirm opens the toolkit's dialog: its last button goes ahead.
async function confirmed(page, selector) {
  await page.click(selector);
  await Promise.all([page.waitForLoadState('networkidle'), page.locator('dialog[open] .mat-dialog__foot button[value=ok], dialog[open] button[value=ok]').last().click()]);
}

async function idOf(page, list, text) {
  await page.goto(`${base}/${list}?q=${encodeURIComponent(text)}`);
  const href = await page.locator(`a[href*="/${list}/Edit?id="]`).first().getAttribute('href');
  return href ? Number(new URL(href, base).searchParams.get('id')) : null;
}

// Removes what this check makes (also what a run that stopped halfway left): the conversations of the check, then every policy, client, virtual model and profile
// whose name or id starts with "e2e", each through its page.
async function sweep(page) {
  for (;;) {
    await page.goto(base + '/Chat');
    const link = page.locator('a[href*="/Chat?c="]', { hasText: 'Hello from the browser check' }).first();
    if (!(await link.count())) { break; }
    await page.goto(new URL(await link.getAttribute('href'), base).href);
    await confirmed(page, 'form[action*="handler=Delete"] button');
  }
  for (const list of ['Policies', 'Clients', 'Models', 'Profiles']) {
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
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  const ctx = await browser.newContext({ viewport: { width: 1360, height: 900 } });
  const page = await ctx.newPage();
  page.on('pageerror', e => problems.push('JS: ' + e.message));
  page.on('console', m => { if (m.type() === 'error') { problems.push('console: ' + m.text()); } });

  console.log('sign in');
  await page.goto(base + '/Account/Login?local=1');
  await page.fill('[name="Input.Username"]', EMAIL);
  await page.fill('[name="Input.Password"]', PASS);
  await Promise.all([page.waitForLoadState('networkidle'), page.click('button[type=submit]')]);
  expect(!page.url().includes('/Account/Login'), 'the test account signs in');
  const cookies = await ctx.cookies();
  await sweep(page);

  console.log('a profile of the kind Ollama at its default address');
  await page.goto(base + '/Profiles/Edit');
  await page.fill('[name="Input.Name"]', `Local ${tag}`);
  await page.selectOption('[name="Input.Kind"]', 'Ollama');
  await submit(page);
  const profileId = await idOf(page, 'Profiles', tag);
  expect(profileId, 'the profile is saved');
  await page.goto(`${base}/Profiles/Edit?id=${profileId}`);
  await Promise.all([page.waitForLoadState('networkidle'), page.click('button[formaction*="handler=Test"]')]);
  expect(/llama3\.1:8b|answers|ok/i.test(await page.locator('main').innerText()), 'the test of the profile reaches the stub and names its models');

  console.log('two virtual models');
  for (const [name, model] of [[`${tag}-chat`, 'qwen2.5:7b'], [`${tag}-local`, 'llama3.1:8b']]) {
    await page.goto(base + '/Models/Edit');
    await page.fill('[name="Input.Name"]', name);
    if (await page.locator('.ai-routes .ai-route').count() === 0) { await page.click('[data-route-add]'); }
    await page.selectOption('.ai-routes .ai-route select', String(profileId));
    await page.fill('.ai-routes .ai-route input', model);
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

  console.log('the chat: a streamed answer');
  await page.goto(base + '/Chat');
  const picker = page.locator('.ai-chat__bar select');
  if (await picker.count()) { await picker.selectOption(`${tag}-chat`); }
  await page.fill('.ai-composer textarea', 'Hello from the browser check');
  await page.click('[data-send]');
  await page.locator('.ai-msg--assistant .ai-msg__body', { hasText: 'test server' }).last().waitFor({ timeout: 15000 });
  // While it streams the text is plain; at its end the answer is drawn from Markdown (elements with text, never HTML).
  const strong = await page.locator('.ai-msg--assistant strong', { hasText: 'No real model' }).last().waitFor({ timeout: 15000 }).then(() => true, () => false);
  expect(strong, 'the answer is drawn from Markdown once it is complete');
  await page.waitForLoadState('networkidle');

  console.log('every page: light, dark, phone');
  const pages = ['/', '/Chat', '/Profiles', `/Profiles/Edit?id=${profileId}`, '/Models', `/Models/Edit?id=${localModelId}`, '/Policies', policyHref, '/Clients', '/Clients/Edit',
    '/Usage', '/Usage?by=model', '/Prices', '/Assistants', '/Users', '/Activity', '/Connections', '/Settings', '/Account/Profile', '/Account/Security'];
  for (const [label, options] of [['light', { viewport: { width: 1360, height: 900 }, colorScheme: 'light' }], ['dark', { viewport: { width: 1360, height: 900 }, colorScheme: 'dark' }],
    ['phone', { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true }]]) {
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

  await browser.close();
  console.log(`\n${checks} checks, ${problems.length} problem(s)`);
  problems.forEach(p => console.log(' - ' + p));
  process.exit(problems.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(2); });
