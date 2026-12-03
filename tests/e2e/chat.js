// AI Chat in the browser (run.js calls it once the virtual model `${tag}-chat` answers through the stub): an app of its own without MatAi's menu, the starters,
// the composer (Enter sends, Shift+Enter is a new line), a streamed answer in Markdown, copy, a code block with its language and its copy button, regenerate,
// edit and resend (a refusal changes nothing), the live region, a long answer that is followed while the person is at the end ("Jump to latest" when they scrolled up) and stopped, the list at the side
// (groups as headings, rename, pin, search, new chat, delete with its question, hidden on a wide screen and remembered, the focus kept), an agent as the
// assistant, an image for a model that reads images (the model is changed to one), a phone (a modal drawer, Escape, the composer on the screen, the button
// sends) and, with
// MATAI_E2E_STUB_URL and the site started with MAT_FRAME_ANCESTORS=<that address>, the chat in a frame of another origin as in the window of MatOS.
// It returns the address of the chat it leaves behind (the pages of run.js are checked light, dark and on a phone); sweep() in run.js removes it.

const atEnd = scroller => scroller.evaluate(s => s.scrollHeight - s.scrollTop - s.clientHeight < 40);

async function answered(page, text, timeout = 20000) {
  return page.locator('.ai-msg--assistant .ai-msg__body', { hasText: text }).last().waitFor({ timeout }).then(() => true, () => false);
}

// Waits until no answer streams any more (the send button is back).
async function idle(page) {
  await page.locator('#chat-composer [data-send]').waitFor({ state: 'visible', timeout: 60000 });
}

async function clipboard(page) {
  return page.evaluate(() => navigator.clipboard.readText()).catch(() => '');
}

module.exports = async function checkChat({ base, page, browser, cookies, tag, expect, layoutOk, stubUrl, shots, chatModelId, expectedErrors = [] }) {
  const model = `${tag}-chat`;
  const textarea = page.locator('#chat-composer textarea');
  const scroller = page.locator('[data-chat-log]');

  console.log('AI Chat: an app of its own, the starters, the composer');
  await page.goto(base + '/Chat');
  expect(await page.locator('html[data-ai-view="chat"]').count() === 1 && await page.locator('.mat-nav').count() === 0, 'AI Chat is an app of its own: no menu of MatAi, its own sidebar');
  expect(await page.locator('link[rel=manifest][href="/chat.webmanifest"]').count() === 1, 'it installs as AI Chat (its own manifest)');
  expect(await page.locator('[data-starter]').count() >= 3, 'an empty chat offers starters');
  await page.locator('[data-starter]').first().click();
  expect((await textarea.inputValue()).length > 10 && await textarea.evaluate(t => t === document.activeElement), 'a starter writes the beginning of a question into the composer');
  await page.locator('#chat-composer [data-model]').selectOption(model);
  await textarea.fill('Hello from the browser check');
  await textarea.press('Shift+Enter');
  expect((await textarea.inputValue()).endsWith('\n'), 'Shift+Enter is a new line');
  await textarea.press('Backspace');
  await textarea.press('Enter');
  expect(await answered(page, 'test server'), 'Enter sends and the answer streams in');
  const strong = await page.locator('.ai-msg--assistant strong', { hasText: 'No real model' }).last().waitFor({ timeout: 15000 }).then(() => true, () => false);
  expect(strong, 'the answer is drawn from Markdown once it is complete');
  await idle(page);
  const conversation = new URL(page.url()).searchParams.get('c');
  expect(conversation, 'the new chat has its address');
  const item = page.locator(`li[data-conv="${conversation}"]`);
  expect(await item.count() === 1 && (await item.getAttribute('class')).includes('is-active'), 'the new chat is at the side, marked as the open one');
  expect((await page.locator('[data-chat-status]').innerText()) === 'The answer is complete.', 'the live region says the answer is complete');
  const firstGroup = await page.locator('.ai-chat__group').first().innerText().catch(() => '');
  expect(['Today', 'Pinned'].includes(firstGroup.trim()), `the chats are grouped by day (${firstGroup})`);
  const grouped = await page.locator(`h2.ai-chat__group + ul.ai-chat__sub li[data-conv="${conversation}"]`).count();
  const labelled = await page.locator('ul.ai-chat__sub').first().evaluate(u => document.getElementById(u.getAttribute('aria-labelledby'))?.tagName);
  expect(grouped === 1 && labelled === 'H2', 'each group is a heading over a list of its own, named by it');
  expect((await page.locator('#chat-title').innerText()).includes('Hello from the browser check'), 'the chat is named after its first question');

  console.log('copy, a code block, answer again, edit and resend');
  await page.locator('.ai-msg--assistant').last().hover();
  await page.locator('.ai-msg--assistant').last().locator('button[aria-label="Copy the answer"]').click();
  expect((await clipboard(page)).includes('No real model'), 'Copy puts the answer (its Markdown) on the clipboard');
  await textarea.fill('code: python');
  await textarea.press('Enter');
  await page.locator('.ai-code .ai-code__lang', { hasText: 'python' }).waitFor({ timeout: 15000 });
  await idle(page);
  expect(await page.locator('.ai-code [data-code-copy]').count() >= 1, 'a code block names its language and has a copy button');
  await page.locator('.ai-code [data-code-copy]').last().click();
  expect((await clipboard(page)).startsWith('function greet(name)'), 'the copy button of the code copies the code only');
  const answers = await page.locator('.ai-msg--assistant').count();
  await page.locator('[data-regenerate]').click();
  await page.locator('.ai-code .ai-code__lang', { hasText: 'python' }).waitFor({ timeout: 15000 });
  await idle(page);
  expect(await page.locator('.ai-msg--assistant').count() === answers, 'Answer again replaces the last answer');
  expect(await page.locator('[data-edit]').count() === 1, 'only the last question can be edited');
  await page.locator('.ai-msg--user').last().hover();
  await page.locator('[data-edit]').click();
  const edit = page.locator('.ai-edit textarea');
  expect((await edit.inputValue()) === 'code: python', 'Edit puts the question into a field in its place');
  // A refusal of the server (here made by the browser: a model of another role, an old page …) changes nothing on the screen; the field stays with the reason.
  expectedErrors.push('/chat/api/edit');
  await page.route('**/chat/api/edit', route => route.fulfill({ status: 400, contentType: 'application/json', body: JSON.stringify({ error: 'Refused for the browser check.' }) }), { times: 1 });
  await edit.fill('code: go');
  await edit.press('Enter');
  const refusal = await page.locator('.ai-edit [role=alert]', { hasText: 'Refused for the browser check.' }).waitFor({ timeout: 5000 }).then(() => true, () => false);
  expect(refusal, 'a refused edit says why in the field');
  expect(await page.locator('.ai-code__lang', { hasText: 'python' }).count() === 1 && await page.locator('.ai-msg--assistant').count() === answers && await edit.isEnabled(),
    'a refused edit keeps the old answer and the field');
  await edit.fill('code: rust');
  await edit.press('Enter');
  await page.locator('.ai-code .ai-code__lang', { hasText: 'rust' }).waitFor({ timeout: 15000 });
  await idle(page);
  expect(await page.locator('.ai-code__lang', { hasText: 'python' }).count() === 0 && await page.locator('.ai-msg--user').count() === 2, 'the changed question and its answer replace the old ones');
  await page.reload();
  expect((await page.locator('.ai-msg--user').last().innerText()).includes('code: rust') && await page.locator('.ai-msg').count() === 4, 'the conversation was changed on the server too');
  expect(await atEnd(scroller), 'a conversation opens at its newest message');

  console.log('a long answer: followed at the end, "Jump to latest" when scrolled up, Stop');
  await page.setViewportSize({ width: 1360, height: 640 });
  await textarea.fill('long: 60');
  await textarea.press('Enter');
  await page.locator('.ai-msg--assistant .ai-msg__body', { hasText: 'Paragraph 12 ' }).last().waitFor({ timeout: 20000 });
  expect(await atEnd(scroller), 'while the answer streams, the conversation follows it');
  expect((await page.locator('[data-chat-status]').innerText()) === 'Answering …', 'the live region says it answers');
  expect(await page.locator('[data-chat-jump]').isHidden(), 'at the end there is no "Jump to latest"');
  await scroller.evaluate(s => { s.scrollTop = 0; });
  await page.mouse.move(700, 300);
  await page.mouse.wheel(0, -400);
  await page.waitForTimeout(800);
  expect(await scroller.evaluate(s => s.scrollTop) < 50, 'scrolled up, the conversation stays where the person reads');
  expect(await page.locator('[data-chat-jump]').isVisible(), '"Jump to latest" appears');
  await page.locator('[data-chat-jump]').click();
  expect(await atEnd(scroller), '"Jump to latest" goes to the end');
  expect(await page.locator('[data-stop]').isVisible() && await page.locator('[data-send]').isHidden(), 'Stop stands in for Send while it answers');
  if (shots) { await page.screenshot({ path: `${shots}/chat-streaming.png` }); }
  await page.locator('[data-stop]').click();
  await idle(page);
  expect(await page.locator('.ai-msg--assistant').last().locator('.ai-msg__note', { hasText: 'Stopped' }).count() === 1, 'Stop ends the answer and says so');
  expect(!(await page.locator('.ai-msg--assistant').last().innerText()).includes('The end of the long answer'), 'the rest of the answer never came');
  expect((await page.locator('[data-chat-status]').innerText()) === 'Stopped.', 'the live region says it was stopped, not complete');
  // The view gets smaller (a composer of several lines; on a phone the keyboard): the end stays in view.
  await page.locator('[data-chat-jump]:visible').click().catch(() => {});
  await textarea.fill('one\ntwo\nthree\nfour\nfive\nsix\nseven');
  await page.waitForTimeout(300);
  expect(await atEnd(scroller), 'a composer that grows keeps the end of the conversation in view');
  await textarea.fill('');
  await page.setViewportSize({ width: 1360, height: 900 });

  console.log('the list beside the conversation: hidden and shown again, remembered, the focus kept');
  const sideToggle = page.locator('.ai-chat__side-head [data-chat-side-toggle]');
  const barToggle = page.locator('.ai-chat__bar [data-chat-side-toggle]');
  expect((await sideToggle.getAttribute('aria-expanded')) === 'true', 'the list is shown, its button says so');
  await sideToggle.focus();
  await page.keyboard.press('Enter');
  expect(await page.locator('.ai-chat__side').isHidden(), 'the list can be hidden on a wide screen');
  expect(await barToggle.evaluate(b => b === document.activeElement) && (await barToggle.getAttribute('aria-expanded')) === 'false' && (await barToggle.getAttribute('aria-label')) === 'Show the chats',
    'hidden, the focus goes to the button that shows it again, which says what it does');
  await page.reload();
  expect(await page.locator('.ai-chat__side').isHidden(), 'the browser keeps the list hidden');
  await barToggle.click();
  expect(await page.locator('.ai-chat__side').isVisible() && await page.locator('[data-chat-search]').evaluate(s => s === document.activeElement), 'shown again, the focus is in its search');

  console.log('the list at the side: rename, pin, search, a new chat, delete');
  await page.goto(`${base}/Chat?c=${conversation}`);
  await page.locator(`li[data-conv="${conversation}"] [data-chat-more]`).click();
  await page.locator('#chat-item-menu [data-chat-action="rename"]').click();
  await page.locator('dialog[open] input[name=value]').fill(`Renamed ${tag}`);
  await page.locator('dialog[open] button[value=ok]').click();
  await page.locator(`li[data-conv="${conversation}"] .ai-chat__conv-title`, { hasText: `Renamed ${tag}` }).waitFor({ timeout: 5000 });
  expect((await page.locator('#chat-title').innerText()) === `Renamed ${tag}`, 'Rename changes the name at the side and above the conversation');
  await page.locator(`li[data-conv="${conversation}"] [data-chat-more]`).click();
  expect((await page.locator('#chat-item-menu [data-chat-pin-label]').innerText()) === 'Pin', 'the menu offers to pin a chat');
  await page.locator('#chat-item-menu [data-chat-action="pin"]').click();
  await page.locator(`li[data-conv="${conversation}"][data-pinned="true"]`).waitFor({ timeout: 5000 });
  expect((await page.locator('.ai-chat__group').first().innerText()) === 'Pinned', 'a pinned chat stands first, under Pinned');
  await page.reload();
  expect(await page.locator(`li[data-conv="${conversation}"][data-pinned="true"]`).count() === 1 && (await page.locator('.ai-chat__group').first().innerText()) === 'Pinned', 'the pin is kept');
  await page.locator('[data-chat-search]').fill(tag);
  expect(await page.locator(`li[data-conv="${conversation}"]`).isVisible(), 'the search finds the chat by its name');
  await page.locator('[data-chat-search]').fill('nothing-is-called-like-this');
  expect(await page.locator('[data-chat-none]').isVisible() && await page.locator('li[data-conv]:visible').count() === 0, 'a search without a match says so');
  await page.locator('[data-chat-search]').fill('');
  await Promise.all([page.waitForURL(u => !u.search.includes('c=')), page.locator('[data-chat-new]').click()]);
  expect(await page.locator('[data-starter]').count() >= 3 && await page.locator('.ai-msg').count() === 0, 'New chat opens an empty chat');
  await textarea.fill(`Throwaway ${tag}`);
  await page.locator('#chat-composer [data-send]').click();
  expect(await answered(page, 'test server'), 'the button sends too');
  await idle(page);
  const throwaway = new URL(page.url()).searchParams.get('c');
  expect(throwaway && throwaway !== conversation && (await page.locator('li[data-conv]').nth(0).getAttribute('data-conv')) === conversation, 'the new chat goes below the pinned one');
  await page.locator(`li[data-conv="${throwaway}"] [data-chat-more]`).click();
  await page.locator('#chat-item-menu [data-chat-action="delete"]').click();
  expect((await page.locator('dialog[open]').innerText()).includes(`Throwaway ${tag}`), 'Delete asks first and names the chat');
  await Promise.all([page.waitForURL(u => !u.search.includes('c=')), page.locator('dialog[open] button[value=ok]').click()]);
  expect(await page.locator(`li[data-conv="${throwaway}"]`).count() === 0, 'the deleted chat is gone, and the open chat with it');
  if (shots) { await page.goto(`${base}/Chat?c=${conversation}`); await page.screenshot({ path: `${shots}/chat.png` }); }

  console.log('the assistant picker: an agent instead of the model; images for a model that reads them');
  await page.goto(base + '/Agents/Edit');
  await page.fill('[name="Input.Name"]', `${tag}-helper`);
  await page.selectOption('[name="Input.VirtualModel"]', model);
  await Promise.all([page.waitForLoadState('networkidle'), page.click('.mat-btn-row button.mat-btn--primary')]);
  await page.goto(base + '/Chat');
  const agentPick = page.locator('#chat-composer [data-agent]');
  const helper = await agentPick.locator('option', { hasText: `${tag}-helper` }).getAttribute('value').catch(() => null);
  expect(helper, 'a new chat offers the agents as assistants');
  if (helper) {
    await agentPick.selectOption(helper);
    expect(await page.locator('#chat-composer [data-model]').isHidden() && await page.locator('[data-chat-starters]').isHidden()
      && (await textarea.getAttribute('placeholder')) === 'Tell the agent what to do', 'an agent chosen: no model picker, no starters, the composer asks for a task');
    await agentPick.selectOption('');
    expect(await page.locator('#chat-composer [data-model]').isVisible() && await page.locator('[data-chat-starters]').isVisible(), 'back to a plain chat: the model picker and the starters again');
    // The agent goes again at once (run.js finds its own agent by the tag).
    await page.goto(`${base}/Agents/Edit?id=${helper}`);
    await page.click('button[formaction*="handler=Delete"]');
    await Promise.all([page.waitForEvent('framenavigated', { predicate: f => f === page.mainFrame() }), page.locator('dialog[open] button[value=ok]').last().click()]);
    await page.waitForLoadState('networkidle');
  }
  if (chatModelId) {
    expect(await page.locator('[data-attach]').isHidden(), 'a model that reads no images offers no attachment');
    await page.goto(`${base}/Models/Edit?id=${chatModelId}`);
    await page.check('[name="Input.Vision"]');
    await Promise.all([page.waitForLoadState('networkidle'), page.click('.mat-btn-row button.mat-btn--primary')]);
    await page.goto(base + '/Chat');
    await page.locator('#chat-composer [data-model]').selectOption(model);
    expect(await page.locator('[data-attach]').isVisible(), 'a model that reads images offers to attach them');
    // A PNG of one pixel.
    const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
    await page.locator('#chat-composer input[type=file]').setInputFiles({ name: 'pixel.png', mimeType: 'image/png', buffer: png });
    await page.locator('.ai-composer__files img').waitFor({ timeout: 5000 });
    await textarea.fill(`Image ${tag}`);
    await textarea.press('Enter');
    expect(await answered(page, 'test server') && await page.locator('.ai-msg--user .ai-msg__images img').count() === 1, 'the image goes with the question and the model answers');
    await idle(page);
    expect(await page.locator('.ai-composer__files').isHidden(), 'the composer is empty again');
    const imageChat = new URL(page.url()).searchParams.get('c');
    if (imageChat) {
      await page.evaluate(id => fetch('/chat/api/delete', {
        method: 'POST', credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', RequestVerificationToken: document.querySelector('input[name="__RequestVerificationToken"]').value },
        body: JSON.stringify({ conversationId: Number(id) }),
      }), imageChat);
    }
  }

  console.log('AI Chat on a phone: the list is a drawer, the composer stays on the screen');
  const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true });
  await phone.addCookies(cookies);
  const p = await phone.newPage();
  await p.goto(`${base}/Chat?c=${conversation}`);
  const side = p.locator('.ai-chat__side');
  expect(!(await side.isVisible()), 'phone: the list is put away');
  const composer = await p.locator('#chat-composer').boundingBox();
  expect(composer && composer.y + composer.height <= 844 + 1, 'phone: the composer is on the screen');
  const opener = p.locator('.ai-chat__bar [data-chat-side-toggle]');
  const drawerOpens = async () => { await opener.tap(); return side.waitFor({ state: 'visible', timeout: 5000 }).then(() => true, () => false); };
  const drawerCloses = () => side.waitFor({ state: 'hidden', timeout: 5000 }).then(() => true, () => false);
  expect(await drawerOpens() && await p.locator('[data-chat-scrim]').isVisible(), 'phone: the list opens as a drawer over the conversation');
  expect(await side.evaluate(s => s.contains(document.activeElement)), 'phone: the focus goes into the drawer');
  expect((await side.getAttribute('role')) === 'dialog' && (await side.getAttribute('aria-modal')) === 'true' && await p.locator('.ai-chat__main').evaluate(m => m.inert),
    'phone: the drawer is modal: a dialog, the conversation behind it inert');
  if (shots) { await p.screenshot({ path: `${shots}/chat-phone-drawer.png` }); }
  await p.keyboard.press('Escape');
  expect(await drawerCloses() && await opener.evaluate(b => b === document.activeElement), 'phone: Escape closes the drawer, the focus goes back to its button');
  expect(!(await p.locator('.ai-chat__main').evaluate(m => m.inert)) && (await side.getAttribute('role')) === null && (await opener.getAttribute('aria-expanded')) === 'false',
    'phone: closed, the conversation can be reached again');
  expect(await drawerOpens(), 'phone: the drawer opens again');
  await p.locator('[data-chat-scrim]').click({ position: { x: 370, y: 400 } });
  expect(await drawerCloses(), 'phone: a tap beside the drawer closes it');
  const phoneText = p.locator('#chat-composer textarea');
  await phoneText.tap();
  await phoneText.fill('From the phone');
  await phoneText.press('Enter');
  expect((await phoneText.inputValue()).includes('\n'), 'phone: Enter is a new line');
  await p.locator('#chat-composer [data-send]').tap();
  expect(await answered(p, 'From the phone'), 'phone: the button sends');
  await layoutOk(p, 'phone /Chat');
  if (shots) { await p.screenshot({ path: `${shots}/chat-phone.png` }); }
  await phone.close();

  if (stubUrl) {
    console.log('AI Chat in the window of MatOS: framed by another origin');
    const policy = (await page.request.get(`${base}/Chat`)).headers()['content-security-policy'] || '';
    if (!policy.includes(stubUrl)) {
      expect(false, `the site allows ${stubUrl} to frame it (start it with MAT_FRAME_ANCESTORS=${stubUrl}); its policy: ${policy}`);
    } else {
      await page.goto(`${stubUrl}/frame?src=${encodeURIComponent(`${base}/Chat?c=${conversation}`)}`);
      const frame = page.frameLocator('#window');
      await frame.locator('#chat-composer textarea').waitFor({ timeout: 15000 });
      expect(await frame.locator('.ai-chat__side').isHidden(), 'in a narrow window the list is a drawer');
      await frame.locator('#chat-composer textarea').fill('From the window');
      await frame.locator('#chat-composer textarea').press('Enter');
      const inFrame = await frame.locator('.ai-msg--assistant .ai-msg__body', { hasText: 'From the window' }).last().waitFor({ timeout: 15000 }).then(() => true, () => false);
      expect(inFrame, 'the chat answers in the window');
      const wide = await frame.locator('html').evaluate(h => h.scrollWidth - h.clientWidth);
      expect(wide <= 1, `in the window nothing is wider than the window (${wide}px)`);
      if (shots) { await page.screenshot({ path: `${shots}/chat-window.png` }); }
    }
  }

  return `/Chat?c=${conversation}`;
};
