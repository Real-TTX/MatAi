// The connectors in the browser (run.js calls it once the virtual model `${tag}-chat` answers through the stub): the start page is AI Chat and the overview has
// its own address; the form of a connector shows the fields of its kind (a mailbox's servers only for "another server"); the web connector and an agent with
// web_fetch; a WhatsApp number with its webhook (Meta's check, a signed message that starts an automation); with real counterparts also the browser and the
// mailbox:
//   MATAI_E2E_CHROME=http://localhost:9333   a headless Chrome the site reaches (chrome-headless-shell --remote-debugging-port=9333 --user-data-dir=<tmp>)
//   MATAI_E2E_IMAP=host:port MATAI_E2E_SMTP=host:port   a GreenMail with auth off (docker run -p 3143:3143 -p 3025:3025
//     -e GREENMAIL_OPTS="-Dgreenmail.setup.test.all -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.auth.disabled" greenmail/standalone)
// With them the Test buttons connect, an agent opens a page in Chrome (a field waits for approval and is denied), and a mail sent to the mailbox starts an
// automation whose answer goes back as a reply mail. It returns the pages it made for run.js's check of every page (light, dark, phone); sweep() removes them.
const net = require('net');
const crypto = require('crypto');

// A mail through plain SMTP (the GreenMail of the check takes any sender).
function smtpSend(hostPort, from, to, subject, text) {
  const [host, port] = hostPort.split(':');
  return new Promise((resolve, reject) => {
    const socket = net.connect(Number(port), host);
    const steps = [`EHLO e2e`, `MAIL FROM:<${from}>`, `RCPT TO:<${to}>`, 'DATA',
      `From: <${from}>\r\nTo: <${to}>\r\nSubject: ${subject}\r\nMessage-ID: <${Date.now()}@e2e>\r\n\r\n${text}\r\n.`, 'QUIT'];
    let buffer = '';
    socket.setEncoding('utf8');
    socket.setTimeout(15000, () => { socket.destroy(); reject(new Error('SMTP timed out')); });
    socket.on('data', chunk => {
      buffer += chunk;
      const lines = buffer.split('\r\n').filter(Boolean);
      const last = lines[lines.length - 1] || '';
      if (!/^\d{3} /.test(last)) { return; }
      buffer = '';
      if (/^[45]/.test(last)) { socket.destroy(); reject(new Error('SMTP: ' + last)); return; }
      const next = steps.shift();
      if (next === undefined) { socket.end(); resolve(); return; }
      socket.write(next + '\r\n');
    });
    socket.on('error', reject);
  });
}

async function waitFor(page, what, test, seconds) {
  for (let i = 0; i < seconds; i++) {
    if (await test()) { return true; }
    await page.waitForTimeout(1000);
  }
  return false;
}

module.exports = async function checkConnectors({ base, page, tag, expect, submit, idOf, confirmed, stubUrl, shots }) {
  const chrome = process.env.MATAI_E2E_CHROME;
  const imap = process.env.MATAI_E2E_IMAP;
  const smtp = process.env.MATAI_E2E_SMTP;
  const pages = ['/Credentials', '/Credentials/Edit', '/Overview', '/Automations/Edit'];

  console.log('the start page is the chat; the overview has its own address');
  await page.goto(base + '/');
  expect(await page.locator('#chat-composer').count() === 1 && await page.locator('.mat-nav [data-nav-panel="chat"]').isVisible(), 'the start page is AI Chat, its chats are the menu of MatAi\'s shell');
  expect(await page.locator('.mat-nav [data-nav-panel="admin"] a[href="/Overview"]').count() === 1, 'the administration\'s menu leads to the overview');
  await page.goto(base + '/Overview');
  expect((await page.locator('h1').first().innerText()).trim() === 'Overview', 'the overview is at /Overview');
  expect(await page.locator('#mat-nav a[href="/Credentials"]', { hasText: 'Connectors' }).count() === 1, 'the menu calls the vault Connectors');

  console.log('the form of a connector shows the fields of its kind');
  await page.goto(base + '/Credentials/Edit');
  await page.selectOption('#Input_Kind', 'Mailbox');
  expect(await page.locator('#cf-mailbox-provider').isVisible() && await page.locator('#cf-mailbox-imapHost').isHidden() && await page.locator('#cf-web-allowLocal').isHidden(),
    'a mailbox asks for its provider; the servers stay hidden for a preset, the web\'s fields too');
  await page.selectOption('#cf-mailbox-provider', 'other');
  expect(await page.locator('#cf-mailbox-imapHost').isVisible(), '"Another server" asks for the servers');
  await page.selectOption('#Input_Kind', 'Web');
  expect(await page.locator('#cf-web-allowLocal').isVisible() && await page.locator('#cf-mailbox-provider').isHidden(), 'the web asks where it may go');

  console.log('the web: a connector that may reach the local network, and an agent with web_fetch');
  await page.fill('[name="Input.Name"]', `${tag}-net`);
  await page.check('#cf-web-allowLocal');
  await submit(page);
  const webId = Number(new URL(page.url()).searchParams.get('id'));
  expect(webId > 0 && await page.locator('button[formaction*="handler=Test"]').count() === 1, 'the web connector is saved and its page offers the test');
  pages.push(`/Credentials/Edit?id=${webId}`);

  let browserId = null;
  if (chrome) {
    console.log(`the browser: a headless Chrome at ${chrome}`);
    await page.goto(base + '/Credentials/Edit');
    await page.selectOption('#Input_Kind', 'Browser');
    await page.fill('[name="Input.Name"]', `${tag}-chrome`);
    await page.fill('#cf-browser-endpoint', chrome);
    await page.check('#cf-browser-allowLocal');
    await submit(page);
    browserId = Number(new URL(page.url()).searchParams.get('id'));
    await Promise.all([page.waitForLoadState('networkidle'), page.click('button[formaction*="handler=Test"]')]);
    expect(/The browser answered: .*Chrome/.test(await page.locator('body').innerText()), 'its test reaches Chrome');
    pages.push(`/Credentials/Edit?id=${browserId}`);
  }

  await page.goto(base + '/Agents/Edit');
  await page.fill('[name="Input.Name"]', `${tag}-scout`);
  await page.selectOption('[name="Input.VirtualModel"]', `${tag}-chat`);
  await page.check(`input[name="Input.CredentialIds"][value="${webId}"]`);
  if (browserId) { await page.check(`input[name="Input.CredentialIds"][value="${browserId}"]`); }
  await submit(page);
  const agentId = await idOf(page, 'Agents', `${tag}-scout`);
  expect(agentId, 'the agent with the connectors is saved');

  await page.goto(`${base}/Chat?agent=${agentId}`);
  await page.fill('.ai-composer textarea', `tool: web_fetch {"url":"${base}/Account/Login"}`);
  await page.click('[data-send]');
  const fetched = await page.locator('.ai-tool', { hasText: 'web_fetch' }).last().waitFor({ timeout: 20000 }).then(() => true, () => false);
  expect(fetched, 'web_fetch ran in the chat');
  await page.locator('#chat-composer [data-send]').waitFor({ state: 'visible', timeout: 30000 });
  expect((await page.locator('.ai-tool', { hasText: 'web_fetch' }).last().textContent()).includes('Title: Sign in'), 'and read the page as text');
  await page.fill('.ai-composer textarea', `tool: web_fetch {"url":"${base}/img/icon-192.png"}`);
  await page.click('[data-send]');
  await page.locator('#chat-composer [data-send]').waitFor({ state: 'visible', timeout: 30000 });
  expect(await page.locator('.ai-tool + .ai-files .ai-file-picture').count() === 1 && /The tool showed 1 picture/.test(await page.locator('.ai-msg--assistant').last().innerText()),
    'a picture it fetches is a file of the chat, and the model sees it');
  if (browserId) {
    await page.fill('.ai-composer textarea', `tool: browser_open {"url":"${base}/Account/Login"}`);
    await page.click('[data-send]');
    await page.locator('#chat-composer [data-send]').waitFor({ state: 'visible', timeout: 60000 });
    const opened = await page.locator('.ai-tool', { hasText: 'browser_open' }).last().textContent();
    expect(/Title: Sign in/.test(opened) && /\[\d+\] input/.test(opened), 'browser_open opened the page in Chrome and numbered its fields');
    await page.fill('.ai-composer textarea', 'tool: browser_screenshot {}');
    await page.click('[data-send]');
    await page.locator('#chat-composer [data-send]').waitFor({ state: 'visible', timeout: 60000 });
    const taken = page.locator('.ai-tool + .ai-files .ai-file-picture[data-name^="screenshot-"]').last();
    expect(await taken.count() === 1 && /The tool showed 1 picture/.test(await page.locator('.ai-msg--assistant').last().innerText()), 'browser_screenshot shows the page below its card and to the model');
    if (shots) { await page.screenshot({ path: `${shots}/files-screenshot.png` }); }
    await page.fill('.ai-composer textarea', 'tool: browser_type {"ref":1,"text":"someone"}');
    await page.click('[data-send]');
    const waits = await page.locator('.ai-approval').last().waitFor({ timeout: 20000 }).then(() => true, () => false);
    expect(waits, 'typing into a page waits for approval');
    if (waits) {
      await page.locator('.ai-approval button', { hasText: 'Deny' }).last().click();
      await page.locator('#chat-composer [data-send]').waitFor({ state: 'visible', timeout: 30000 });
      expect((await page.locator('.ai-tool', { hasText: 'browser_type' }).last().textContent()).includes('Denied'), 'denied, it never ran');
    }
  }

  console.log('WhatsApp: the webhook at Meta, a signed message starts an automation');
  await page.goto(base + '/Credentials/Edit');
  await page.selectOption('#Input_Kind', 'WhatsApp');
  await page.fill('[name="Input.Name"]', `${tag}-wa`);
  await page.fill('#cf-whatsapp-phoneNumberId', '1234567');
  await page.fill('#cf-whatsapp-accessToken', 'e2e-token');
  await page.fill('#cf-whatsapp-appSecret', 'e2e-secret');
  // Never Meta: the Graph API is the stub's address (it answers 404, so the answer is refused and the run says so).
  await page.fill('#cf-whatsapp-apiBase', (stubUrl || 'http://ollama:11434') + '/graph/v21.0');
  await submit(page);
  const waId = Number(new URL(page.url()).searchParams.get('id'));
  const hook = (await page.locator('#wa-hook').innerText()).trim();
  const verify = (await page.locator('#wa-token').innerText()).trim();
  expect(hook.endsWith(`/hooks/whatsapp/${waId}`) && verify.length === 32, 'the number shows its webhook and a verify token to enter at Meta');
  expect(!(await page.content()).includes('e2e-token') && !(await page.content()).includes('e2e-secret'), 'the token and the app secret are never in the page');
  const challenge = await page.request.get(`${base}/hooks/whatsapp/${waId}?hub.mode=subscribe&hub.verify_token=${verify}&hub.challenge=4711`);
  expect(challenge.status() === 200 && (await challenge.text()) === '4711', 'Meta\'s check gets its challenge back');
  pages.push(`/Credentials/Edit?id=${waId}`);

  await page.goto(base + '/Automations/Edit');
  await page.fill('[name="Input.Name"]', `${tag}-wa-bot`);
  await page.selectOption('[name="Input.AgentId"]', String(agentId));
  await page.fill('[name="Input.Task"]', 'Answer the WhatsApp message in one friendly sentence.');
  await page.selectOption('#Input_Trigger', 'WhatsApp');
  expect(await page.locator('#Input_WhatsAppId').isVisible() && await page.locator('#Input_MailboxId').isHidden(), 'a WhatsApp trigger asks for the number, not for a mailbox');
  await page.selectOption('#Input_WhatsAppId', String(waId));
  await page.fill('#Input_SourceFrom', '4917012345678');
  await page.check('#Input_ReplyToSender');
  await submit(page);
  const waBotId = await idOf(page, 'Automations', `${tag}-wa-bot`);
  expect(waBotId, 'the automation of the number is saved');
  const deliveryOf = message => JSON.stringify({
    object: 'whatsapp_business_account',
    entry: [{ id: '1', changes: [{ field: 'messages', value: { metadata: { phone_number_id: '1234567' }, contacts: [{ wa_id: '4917012345678', profile: { name: 'E2E' } }],
      messages: [{ from: '4917012345678', timestamp: String(Math.floor(Date.now() / 1000)), ...message }] } }] }],
  });
  const sign = body => 'sha256=' + crypto.createHmac('sha256', 'e2e-secret').update(body).digest('hex');
  const delivery = deliveryOf({ id: `wamid.${tag}`, type: 'text', text: { body: 'Hello from the browser check' } });
  const unsigned = await page.request.post(`${base}/hooks/whatsapp/${waId}`, { data: delivery, headers: { 'Content-Type': 'application/json' } });
  expect(unsigned.status() === 403, 'an unsigned delivery is refused');
  const signed = await page.request.post(`${base}/hooks/whatsapp/${waId}`, { data: delivery, headers: { 'Content-Type': 'application/json', 'X-Hub-Signature-256': sign(delivery) } });
  expect(signed.status() === 200, 'a signed delivery is taken');
  const waRun = await waitFor(page, 'the run', async () => (await (await page.request.get(`${base}/Automations/Runs?automation=${waBotId}`)).text()).includes('A WhatsApp message'), 40);
  expect(waRun, 'the message started a run');
  if (waRun) {
    await page.goto(`${base}/Automations/Runs?automation=${waBotId}`);
    const runHref = await page.locator('a[href*="/Automations/Run?id="]').first().getAttribute('href');
    const done = await waitFor(page, 'the end', async () => /Done|Failed/.test(await (await page.request.get(base + runHref)).text()), 30);
    await page.goto(base + runHref);
    const text = await page.locator('main').innerText();
    expect(done && text.includes('The WhatsApp message that started it') && text.includes('did not go out'), 'the run ended, shows the message, and says that the answer was refused by the (stub) Graph API');
    pages.push(runHref, `/Automations/Edit?id=${waBotId}`);

    // A photo: WhatsApp names only its id, the run fetches it (from the stub) and shows it.
    const pictured = deliveryOf({ id: `wamid.${tag}.photo`, type: 'image', image: { id: 'e2e-photo', mime_type: 'image/png', caption: 'Where is this?' } });
    await page.request.post(`${base}/hooks/whatsapp/${waId}`, { data: pictured, headers: { 'Content-Type': 'application/json', 'X-Hub-Signature-256': sign(pictured) } });
    let photoHref = null;
    await waitFor(page, 'the run of the photo', async () => {
      await page.goto(`${base}/Automations/Runs?automation=${waBotId}`);
      photoHref = (await page.locator('a[href*="/Automations/Run?id="]').evaluateAll(all => all.map(a => a.getAttribute('href')))).find(h => h !== runHref) || null;
      return photoHref && /Done|Failed/.test(await (await page.request.get(base + photoHref)).text());
    }, 40);
    if (photoHref) { await page.goto(base + photoHref); }
    expect(photoHref && await page.locator('.ai-file-picture img').first().evaluate(i => i.complete && i.naturalWidth > 0).catch(() => false) && (await page.locator('main').innerText()).includes('It got 1 picture(s)'),
      'the photo of a WhatsApp message comes with the run, stands on its page and reaches the model');
    if (shots) { await page.screenshot({ path: `${shots}/files-run.png`, fullPage: true }); }
    if (photoHref) { pages.push(photoHref); }
  }

  if (imap && smtp) {
    console.log(`a mailbox (IMAP ${imap}, SMTP ${smtp}): a mail starts an automation, the answer goes back`);
    const address = `${tag}-bot@matai.test`;
    await page.goto(base + '/Credentials/Edit');
    await page.selectOption('#Input_Kind', 'Mailbox');
    await page.fill('[name="Input.Name"]', `${tag}-inbox`);
    await page.selectOption('#cf-mailbox-provider', 'other');
    await page.fill('#cf-mailbox-address', address);
    await page.fill('#cf-mailbox-password', 'x');
    await page.fill('#cf-mailbox-imapHost', imap.split(':')[0]);
    await page.fill('#cf-mailbox-imapPort', imap.split(':')[1]);
    await page.selectOption('#cf-mailbox-imapSecurity', 'none');
    await page.fill('#cf-mailbox-smtpHost', smtp.split(':')[0]);
    await page.fill('#cf-mailbox-smtpPort', smtp.split(':')[1]);
    await page.selectOption('#cf-mailbox-smtpSecurity', 'none');
    await submit(page);
    const boxId = Number(new URL(page.url()).searchParams.get('id'));
    await Promise.all([page.waitForLoadState('networkidle'), page.click('button[formaction*="handler=Test"]')]);
    expect((await page.locator('body').innerText()).includes('IMAP: signed in'), 'its test signs in to IMAP and SMTP');
    pages.push(`/Credentials/Edit?id=${boxId}`);

    await page.goto(base + '/Automations/Edit');
    await page.fill('[name="Input.Name"]', `${tag}-mail-bot`);
    await page.selectOption('[name="Input.AgentId"]', String(agentId));
    await page.fill('[name="Input.Task"]', 'Answer the mail in one friendly sentence.');
    await page.selectOption('#Input_Trigger', 'Mail');
    await page.selectOption('#Input_MailboxId', String(boxId));
    await page.check('#Input_ReplyToSender');
    await submit(page);
    const mailBotId = await idOf(page, 'Automations', `${tag}-mail-bot`);
    // The first look notes where the mailbox stands; only a mail after it starts a run.
    const looked = await waitFor(page, 'the first look', async () => !(await (await page.request.get(`${base}/Automations/Edit?id=${mailBotId}`)).text()).includes('not yet (within a minute)'), 40);
    expect(looked, 'the worker looked into the mailbox');
    await smtpSend(smtp, `kim-${tag}@matai.test`, address, `Question ${tag}`, 'When do you open tomorrow?');
    const mailRun = await waitFor(page, 'the run', async () => (await (await page.request.get(`${base}/Automations/Runs?automation=${mailBotId}`)).text()).includes('A mail'), 100);
    expect(mailRun, 'the mail started a run within the next look');
    if (mailRun) {
      await page.goto(`${base}/Automations/Runs?automation=${mailBotId}`);
      const runHref = await page.locator('a[href*="/Automations/Run?id="]').first().getAttribute('href');
      const answered = await waitFor(page, 'the answer', async () => (await (await page.request.get(base + runHref)).text()).includes('Answered'), 40);
      expect(answered, `the answer went back to kim-${tag}@matai.test as a reply mail`);
      pages.push(runHref, `/Automations/Edit?id=${mailBotId}`);
    }
  }

  return pages;
};
