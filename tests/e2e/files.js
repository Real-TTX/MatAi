// Files in AI Chat (run.js calls it after chat.js, which made `${tag}-chat` a model that sees; `${tag}-local` does not): the chips of the composer (a picture with
// its thumbnail, a text), the model that sees offered before sending, the question with its files (the stub says what reached it), a picture large, the download,
// removing, an upload that fails and is tried again, a file that is refused, more than ten, Send that waits for an upload, a question the server refuses or never gets, a scan, a long file, drag and
// drop, paste, an agent that lists, reads, looks at and makes files, and a phone. With shots it keeps pictures of the page.
// It returns the address of the agent's chat (run.js opens it light, dark and on a phone); sweep() in run.js removes what it leaves.

const NOTES = '# Notes\nThe tent is in the cellar.';

// A picture made in the browser: a sky, a sun, a hill, so that it can be told from another one on a screenshot.
async function picture(page, name, width, height, hue) {
  const url = await page.evaluate(([w, h, c]) => {
    const canvas = document.createElement('canvas');
    canvas.width = w; canvas.height = h;
    const g = canvas.getContext('2d');
    const sky = g.createLinearGradient(0, 0, 0, h);
    sky.addColorStop(0, `hsl(${c} 70% 45%)`); sky.addColorStop(1, `hsl(${c + 40} 80% 80%)`);
    g.fillStyle = sky; g.fillRect(0, 0, w, h);
    g.fillStyle = 'hsl(45 95% 70%)'; g.beginPath(); g.arc(w * .7, h * .35, h * .12, 0, 7); g.fill();
    g.fillStyle = `hsl(${c + 110} 35% 30%)`; g.beginPath(); g.moveTo(0, h); g.quadraticCurveTo(w * .35, h * .45, w, h); g.fill();
    return canvas.toDataURL('image/jpeg', .85);
  }, [width, height, hue]);
  return { name, mimeType: 'image/jpeg', buffer: Buffer.from(url.split(',')[1], 'base64') };
}

// A PDF with a page and no text on it.
function scan() {
  const objects = ['<</Type/Catalog/Pages 2 0 R>>', '<</Type/Pages/Kids[3 0 R]/Count 1>>', '<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]>>'];
  let pdf = '%PDF-1.7\n';
  const at = objects.map((o, i) => { const start = pdf.length; pdf += `${i + 1} 0 obj\n${o}\nendobj\n`; return start; });
  const table = pdf.length;
  pdf += `xref\n0 4\n0000000000 65535 f \n${at.map(p => String(p).padStart(10, '0') + ' 00000 n \n').join('')}trailer\n<</Size 4/Root 1 0 R>>\nstartxref\n${table}\n%%EOF`;
  return Buffer.from(pdf);
}

const text = (name, content = NOTES, mimeType = 'text/plain') => ({ name, mimeType, buffer: Buffer.from(content) });

module.exports = async function checkFiles({ base, page, browser, cookies, tag, expect, layoutOk, idOf, submit, shots, expectedErrors = [] }) {
  const textarea = page.locator('#chat-composer textarea');
  const input = page.locator('#chat-composer input[type=file]');
  const chips = page.locator('.ai-attach');
  const note = page.locator('[data-composer-note]');
  const seeing = `${tag}-chat`, blind = `${tag}-local`;
  const shot = async (name, on = page) => { if (shots) { await on.screenshot({ path: `${shots}/files-${name}.png` }); } };
  const until = (locator, state = 'visible', timeout = 15000) => locator.waitFor({ state, timeout }).then(() => true, () => false);
  const uploaded = n => page.waitForFunction(count => document.querySelectorAll('.ai-attach').length === count && !document.querySelector('.ai-attach__meter:not([hidden])'), n, { timeout: 15000 }).then(() => true, () => false);
  const idle = () => page.locator('#chat-composer [data-send]').waitFor({ state: 'visible', timeout: 60000 });
  const answer = words => until(page.locator('.ai-msg--assistant .ai-msg__body', { hasText: words }).last());

  console.log('files in the chat: the chips, the model that sees, the question');
  await page.goto(base + '/Chat');
  await page.locator('#chat-composer [data-model]').selectOption(blind);
  expect(await page.locator('[data-attach]').isVisible(), 'every model takes files');
  const photo = await picture(page, 'Lake.jpg', 1600, 1000, 205);
  await input.setInputFiles([photo, text('notes.md')]);
  expect(await uploaded(2), 'both files upload at once, each with its chip');
  expect(await chips.nth(0).locator('.ai-file__face img').count() === 1 && (await chips.nth(1).innerText()).includes('MD, 34 bytes'), 'a picture shows itself, a text its type and size');
  expect((await note.innerText()).includes(`${blind} does not see pictures`), 'a model that does not see says so before the question is sent');
  await textarea.fill(`Files ${tag}`);
  await textarea.press('Enter');
  expect(await page.locator('.ai-msg--user').count() === 0 && await note.locator('button', { hasText: seeing }).evaluate(b => b === document.activeElement), 'Send leads to the model that sees instead');
  await shot('blind-model');
  await note.locator('button', { hasText: seeing }).click();
  expect(await page.locator('#chat-composer [data-model]').inputValue() === seeing && await note.isHidden(), 'a click changes the model');
  await textarea.press('Enter');
  expect(await answer('It got 1 picture(s) and the text of notes.md'), 'the picture and the text reach the model');
  await idle();
  expect(await chips.count() === 0 && await page.locator('[data-attached]').isHidden(), 'the composer is empty again');
  const question = page.locator('.ai-msg--user').last();
  expect(await question.locator('.ai-file-picture img').evaluate(i => i.complete && i.naturalWidth > 0) && await question.locator('a.ai-file[download]').count() === 1, 'the question shows the thumbnail and a card for the text');
  await shot('question');
  const [download] = await Promise.all([page.waitForEvent('download'), question.locator('a.ai-file').click()]);
  expect(download.suggestedFilename() === 'notes.md', 'a click on the card downloads the file under its name');
  const cards = () => question.locator('[data-files] a').evaluateAll(all => JSON.stringify(all.map(a => [a.className, a.getAttribute('href'), a.title, a.innerText])));
  const drawn = await cards();
  await page.reload();
  expect(await cards() === drawn, 'after a reload the page draws the same');

  console.log('a picture large');
  await question.locator('[data-file-view]').click();
  const viewer = page.locator('dialog.ai-viewer[open]');
  expect(await until(viewer) && await viewer.locator('img').evaluate(async i => { await i.decode(); return i.naturalWidth; }) === 1600, 'a click shows the whole picture');
  expect(await viewer.locator('[aria-label="Next picture"]').isHidden(), 'one picture needs no arrows');
  await page.waitForTimeout(400);
  await shot('viewer');
  await page.keyboard.press('Escape');
  expect(await until(viewer, 'hidden') && await question.locator('[data-file-view]').evaluate(a => a === document.activeElement), 'Escape closes it and the focus goes back');

  await page.locator('#chat-composer [data-model]').selectOption(blind);
  expectedErrors.push('/chat/api/regenerate');
  await page.locator('[data-regenerate]').click();
  await until(page.locator('.mat-toast', { hasText: blind }));
  expect(await page.locator('.ai-msg--assistant .ai-msg__body', { hasText: 'It got 1 picture(s)' }).count() === 1, 'a model that does not see cannot answer again, and the old answer stays');
  await page.locator('#chat-composer [data-model]').selectOption(seeing);

  console.log('removing, an upload that fails, a file that is refused, more than ten, Send that waits');
  await input.setInputFiles([text('one.txt'), text('two.txt')]);
  await uploaded(2);
  const [removal] = await Promise.all([page.waitForResponse('**/chat/api/files/delete'), chips.nth(0).locator('button[aria-label="Remove one.txt"]').click()]);
  expect(removal.status() === 204 && await chips.count() === 1, 'a file taken back is gone on the server too');
  expectedErrors.push('/chat/api/files');
  await page.route('**/chat/api/files', route => route.fulfill({ status: 503, contentType: 'text/html', body: 'down' }), { times: 1 });
  await input.setInputFiles([text('three.txt')]);
  expect(await until(chips.locator('.ai-file__meta', { hasText: 'The upload failed (503).' })), 'a failed upload stays and says why');
  await textarea.fill('With a file that failed');
  await textarea.press('Enter');
  expect((await note.innerText()).includes('Remove the file that did not arrive') && await page.locator('.ai-msg--user').count() === 1, 'nothing is sent without it');
  await shot('failed');
  await page.locator('button[aria-label="Try three.txt again"]').click();
  expect(await uploaded(2) && await page.locator('.ai-attach.is-error').count() === 0, 'tried again it arrives');
  const heic = Buffer.concat([Buffer.from([0, 0, 0, 24]), Buffer.from('ftypheic'), Buffer.from([0, 0, 0, 0]), Buffer.from('mif1heic')]);
  await input.setInputFiles([{ name: 'IMG_0001.HEIC', mimeType: 'image/heic', buffer: heic }]);
  expect(await until(chips.locator('.ai-file__meta', { hasText: 'This browser cannot open HEIC pictures.' })), 'a HEIC the browser cannot convert says what to do');
  await page.locator('button[aria-label="Remove IMG_0001.HEIC"]').click();
  await input.setInputFiles(Array.from({ length: 10 }, (_, i) => text(`many-${i + 1}.txt`)));
  expect(await uploaded(10) && (await note.innerText()).includes('2 were left out'), 'ten files at most, and the rest is named');
  while (await chips.count()) { await chips.first().locator('button[aria-label^="Remove"]').click(); }
  let release;
  const held = new Promise(done => { release = done; });
  await page.route('**/chat/api/files', async route => { await held; await route.continue(); }, { times: 1 });
  await input.setInputFiles([text('slow.txt')]);
  await textarea.fill('With a slow file');
  await textarea.press('Enter');
  expect((await note.innerText()).includes('Sends as soon as the files have arrived') && await page.locator('[data-stop]').isVisible(), 'Send waits for the upload and can be taken back');
  release();
  expect(await answer('the text of notes.md, slow.txt'), 'then it goes by itself');
  await idle();

  console.log('a question the server refuses, drag and drop, paste');
  await input.setInputFiles([text('kept.txt')]);
  await uploaded(1);
  expectedErrors.push('/chat/api/send');
  await page.route('**/chat/api/send', route => route.fulfill({ status: 429, contentType: 'application/json', body: JSON.stringify({ error: 'Refused for the browser check.' }) }), { times: 1 });
  await textarea.fill('Refused question');
  await textarea.press('Enter');
  expect(await until(note.locator('span', { hasText: 'Refused for the browser check.' })) && await textarea.inputValue() === 'Refused question' && await chips.count() === 1
    && await page.locator('.ai-msg--user', { hasText: 'Refused question' }).count() === 0, 'a refused question is back in the composer with its file');
  expectedErrors.push('/chat/api/send');
  await page.route('**/chat/api/send', route => route.abort('internetdisconnected'), { times: 1 });
  await textarea.press('Enter');
  expect(await until(note.locator('span', { hasText: 'No connection to MatAi. Send it again.' })) && await textarea.inputValue() === 'Refused question' && await chips.count() === 1
    && await page.locator('.ai-msg--user', { hasText: 'Refused question' }).count() === 0, 'without a connection the question and its file are back too');
  await chips.first().locator('button[aria-label^="Remove"]').click();
  await textarea.fill('');

  console.log('a scan and a model that does not see, a file longer than what is sent');
  await page.locator('#chat-composer [data-model]').selectOption(blind);
  await input.setInputFiles([{ name: 'letter.pdf', mimeType: 'application/pdf', buffer: scan() }]);
  expect(await uploaded(1) && (await note.innerText()).includes(`${blind} cannot read a scan`), 'a scan leads to the model that sees too');
  await note.locator('button', { hasText: seeing }).click();
  await chips.first().locator('button[aria-label^="Remove"]').click();
  await input.setInputFiles([text('long.txt', 'word '.repeat(20000))]);
  await uploaded(1);
  await textarea.fill('Sum it up');
  await textarea.press('Enter');
  expect(await until(page.locator('.ai-msg--assistant').last().locator('.ai-msg__note', { hasText: 'only the beginning of long.txt' })), 'the page says that the model got only the beginning');
  await shot('cut');
  await idle();
  const transfer = await page.evaluateHandle(() => { const t = new DataTransfer(); t.items.add(new File(['dropped'], 'dropped.txt', { type: 'text/plain' })); return t; });
  await page.locator('.ai-chat__log').dispatchEvent('dragover', { dataTransfer: transfer });
  expect(await page.locator('[data-chat-drop]').isVisible(), 'files over the conversation: it says they may be dropped');
  await shot('drop');
  await page.locator('.ai-chat__log').dispatchEvent('drop', { dataTransfer: transfer });
  expect(await uploaded(1) && await page.locator('[data-chat-drop]').isHidden(), 'a dropped file is attached');
  await textarea.evaluate(t => {
    const data = new DataTransfer();
    data.items.add(new File(['pasted'], 'pasted.txt', { type: 'text/plain' }));
    t.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  });
  expect(await uploaded(2), 'a pasted file too');
  while (await chips.count()) { await chips.first().locator('button[aria-label^="Remove"]').click(); }

  console.log('an agent that lists, reads, looks at and makes files');
  await page.goto(base + '/Agents/Edit');
  await page.fill('[name="Input.Name"]', `${tag}-files`);
  await page.selectOption('[name="Input.VirtualModel"]', seeing);
  expect(await page.isChecked('[name="Input.Files"]'), 'a new agent works with files');
  await submit(page);
  const agentId = await idOf(page, 'Agents', `${tag}-files`);
  await page.goto(`${base}/Chat?agent=${agentId}`);
  await input.setInputFiles([photo, text('notes.md')]);
  await uploaded(2);
  await textarea.fill('tool: file_list {}');
  await textarea.press('Enter');
  expect(await answer('notes.md'), 'the agent lists the files of the question');
  await idle();
  const ids = await page.locator('.ai-msg--user [data-file]').evaluateAll(all => all.map(a => a.getAttribute('data-file')));
  await textarea.fill(`tool: file_read {"id":${ids[1]}}`);
  await textarea.press('Enter');
  expect(await answer('The tent is in the cellar.'), 'it reads one');
  await idle();
  await textarea.fill(`tool: file_view {"id":${ids[0]}}`);
  await textarea.press('Enter');
  expect(await answer('The tool showed 1 picture(s).'), 'it looks at a picture');
  await idle();
  await page.waitForTimeout(300);
  expect(await page.locator('.ai-chat__log').evaluate(l => l.scrollHeight - l.scrollTop - l.clientHeight < 40) && await page.locator('[data-chat-jump]').isHidden(), 'the conversation followed the picture to its end');
  await textarea.fill('tool: file_create {"name":"packing-list.csv","content":"thing;count\\ntent;1"}');
  await textarea.press('Enter');
  const made = page.locator('.ai-tool + .ai-files a.ai-file', { hasText: 'packing-list.csv' });
  expect(await until(made), 'the file it made stands below the closed card of the call');
  await idle();
  const [csv] = await Promise.all([page.waitForEvent('download'), made.click()]);
  expect(csv.suggestedFilename() === 'packing-list.csv', 'and downloads');
  const agentChat = new URL(page.url()).searchParams.get('c');
  await shot('agent');
  await page.goto(`${base}/Chat?c=${agentChat}`);
  expect(await made.count() === 1 && await page.locator('.ai-tool + .ai-files .ai-file-picture').count() === 1, 'the history has them too');
  await page.goto(`${base}/Agents/Edit?id=${agentId}`);
  await page.uncheck('[name="Input.Files"]');
  await submit(page);
  await page.goto(`${base}/Chat?c=${agentChat}`);
  expect(await page.locator('[data-attach]').isHidden(), 'an agent without files offers no attachment');

  console.log('files on a phone');
  const phone = await browser.newContext({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true });
  await phone.addCookies(cookies);
  const p = await phone.newPage();
  await p.goto(base + '/Chat');
  await p.locator('#chat-composer [data-model]').selectOption(seeing);
  const pictures = [];
  for (let i = 0; i < 10; i++) { pictures.push(await picture(page, `Holiday at the lake, picture ${i + 1}.jpg`, i % 2 ? 900 : 1200, i % 2 ? 1200 : 800, i * 36)); }
  await p.locator('#chat-composer input[type=file]').setInputFiles(pictures);
  await p.waitForFunction(() => document.querySelectorAll('.ai-attach').length === 10 && !document.querySelector('.ai-attach__meter:not([hidden])'), null, { timeout: 30000 });
  const composer = await p.locator('#chat-composer').boundingBox();
  expect(composer.height < 260 && composer.y + composer.height <= 845, `phone: ten files keep the composer small (${Math.round(composer.height)}px)`);
  await layoutOk(p, 'phone: ten files in the composer');
  await shot('phone-ten', p);
  await p.locator('#chat-composer textarea').fill(`Files ${tag} from the phone`);
  await p.locator('#chat-composer [data-send]').tap();
  expect(await p.locator('.ai-msg--assistant .ai-msg__body', { hasText: 'It got 10 picture(s)' }).waitFor({ timeout: 20000 }).then(() => true, () => false), 'phone: ten pictures reach the model');
  await p.locator('.ai-msg--user [data-file-view]').first().tap();
  await p.locator('dialog.ai-viewer[open] [aria-label="Next picture"]').tap();
  expect((await p.locator('.ai-viewer__count').innerText()) === '2 of 10', 'phone: the arrows go through the pictures of the question');
  await layoutOk(p, 'phone: a picture large');
  await p.waitForTimeout(500);
  await shot('phone-viewer', p);
  await p.locator('dialog.ai-viewer [data-dialog-close]').tap();
  await shot('phone-question', p);
  await phone.close();

  return `/Chat?c=${agentChat}`;
};
