// A fake OpenAI-compatible server for the browser checks and the screenshots: it answers /v1/models, /v1/chat/completions (also as a stream) and /v1/embeddings
// with made-up text, so no real provider and no real key is ever used. Offered tools (an agent of MatAi), it calls them: "run: <command>" calls ssh_exec on the
// first server, "read: <path>" ssh_read_file, "tool: <name> <json>" any tool it is offered; after a tool result it answers with the result's last line. It also stands in for MatSMTP (an SMTP server on
// 2025 that keeps the mail, GET /mail lists it; see the end) and for OpenAI's sign-in and backend of a ChatGPT account (see chatgpt() below). Run on MatAi's dev
// network with the alias "ollama":
//   docker run -d --name matai-dev-stub --network matai-dev_default --network-alias ollama -v <this folder>:/stub:ro node:22-alpine node /stub/server.js
const http = require('http');
const zlib = require('zlib');

const port = Number(process.env.PORT || 11434);
const models = ['llama3.1:8b', 'qwen2.5:7b', 'nomic-embed-text'];

// The answer: "code: <language>" answers with a code block in that language, "long: <n>" with n paragraphs (a long answer to scroll; it streams slowly, so
// that Stop and "Jump to latest" can be tried), anything else with a short text that says what it saw.
// The text of a message, also of one in parts (a question with pictures).
function textOf(message) {
  const content = message?.content;
  if (typeof content === 'string') { return content; }
  return Array.isArray(content) ? content.filter(p => p.type === 'text').map(p => p.text).join('\n') : '';
}

function questionOf(messages) {
  const last = [...messages].reverse().find(m => m.role === 'user');
  return textOf(last).trim() || 'your question';
}

// What it saw of the files: the pictures and the marked texts of all messages.
function filesOf(messages) {
  const parts = messages.flatMap(m => Array.isArray(m.content) ? m.content : []);
  const names = messages.filter(m => m.role === 'user').flatMap(m => [...textOf(m).matchAll(/<file id="\d+" name="([^"]+)"/g)].map(f => f[1]));
  return { pictures: parts.filter(p => p.type === 'image_url').length, names };
}

function reply(messages) {
  const question = questionOf(messages);
  const code = /^code:\s*(\w+)/.exec(question);
  if (code) {
    return `Here is a small ${code[1]} example:\n\n\`\`\`${code[1]}\nfunction greet(name) {\n  return 'Hello, ' + name;\n}\n\`\`\`\n\nCopy it with the button above the code.`;
  }
  const long = /^long:\s*(\d+)/.exec(question);
  if (long) {
    return Array.from({ length: Math.min(200, Number(long[1])) }, (_, i) => `Paragraph ${i + 1} of a long answer from the test server.`).join('\n\n') + '\n\nThe end of the long answer.';
  }
  const system = messages.filter(m => m.role === 'system').length;
  const files = filesOf(messages);
  const seen = files.pictures || files.names.length ? `\n- It got ${files.pictures} picture(s) and the text of ${files.names.length ? files.names.join(', ') : 'no file'}.` : '';
  return `This is the test server answering "${question.slice(0, 80)}".\n\n- It saw ${messages.length} message(s), ${system} of them instructions.\n- **No real model** was asked.${seen}`;
}

// An agent's turn: a tool call for "run:" / "read:", the result after a tool message, else null (the usual answer).
function agent(body) {
  const tools = Array.isArray(body.tools) ? body.tools : [];
  if (!tools.length) { return null; }
  const messages = body.messages || [];
  const last = messages[messages.length - 1] || {};
  if (last.role === 'tool') {
    const lines = String(last.content || '').trim().split('\n');
    return { role: 'assistant', content: 'The tool answered: ' + lines[lines.length - 1] };
  }
  const user = [...messages].reverse().find(m => m.role === 'user');
  const text = textOf(user).trim();
  // The pictures of the tool results come in a message of their own after them.
  if (text.startsWith('The pictures of the tool results above')) { return { role: 'assistant', content: `The tool showed ${last.content.filter(p => p.type === 'image_url').length} picture(s).` }; }
  // Like a model, it reads the instruction of the first line (an automation's webhook input follows below it).
  const first = text.split('\n')[0].trim();
  // "tool: <name> <json>": any tool it is offered, with those arguments (an MCP tool such as matos__list_apps).
  const named = /^tool:\s*(\S+)\s*(\{.*\})?$/.exec(first);
  if (named) {
    if (!tools.some(t => t.function?.name === named[1])) { return null; }
    return { role: 'assistant', content: null, tool_calls: [{ id: 'call_' + Date.now().toString(36), type: 'function', function: { name: named[1], arguments: named[2] || '{}' } }] };
  }
  const m = /^(run|read):\s*(.+)$/.exec(first);
  const name = m && (m[1] === 'run' ? 'ssh_exec' : 'ssh_read_file');
  const tool = name && tools.find(t => t.function?.name === name);
  if (!tool) { return null; }
  const server = tool.function.parameters?.properties?.server?.enum?.[0];
  const args = m[1] === 'run' ? { server, command: m[2] } : { server, path: m[2] };
  return { role: 'assistant', content: null, tool_calls: [{ id: 'call_' + Date.now().toString(36), type: 'function', function: { name, arguments: JSON.stringify(args) } }] };
}

// A PNG of 640 x 400: a plain landscape in two colours.
const photo = (() => {
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type), data]);
    const length = Buffer.alloc(4), crc = Buffer.alloc(4);
    length.writeUInt32BE(data.length);
    crc.writeUInt32BE(zlib.crc32(body));
    return Buffer.concat([length, body, crc]);
  };
  const head = Buffer.from([0, 0, 2, 128, 0, 0, 1, 144, 8, 2, 0, 0, 0]);
  const rows = Buffer.concat(Array.from({ length: 400 }, (_, y) => Buffer.concat([Buffer.from([0]), Buffer.alloc(640 * 3, Buffer.from(y < 240 ? [120, 170 + (y >> 3), 215] : [96, 140, 84]))])));
  return Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', head), chunk('IDAT', zlib.deflateSync(rows)), chunk('IEND', Buffer.alloc(0))]);
})();

function json(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify(body));
}

// ------------------------------------------------------------------ a ChatGPT account (MatAi's provider kind "ChatGPT account")
// OpenAI's device sign-in and the Codex backend, made up: never a real account. MatAi uses it with MatAi__ChatGpt__Issuer=http://ollama:11434 and
// MatAi__ChatGpt__BackendBase=http://ollama:11434/backend-api/codex (the dev compose: MATAI_CHATGPT_ISSUER, MATAI_CHATGPT_BACKEND). The person's confirmation at
// OpenAI is POST /codex/device/approve?code=<the code>; the backend answers "ChatGPT stub: <question>" in pieces.
const devices = new Map();   // device_auth_id -> { code, approved }
const refreshTokens = new Map();
const accessTokens = new Set();
let issued = 0;

function jwt(claims) {
  const b64 = s => Buffer.from(s).toString('base64url');
  return b64('{"alg":"none"}') + '.' + b64(JSON.stringify(claims)) + '.stub';
}

function issue() {
  const n = ++issued;
  const auth = { chatgpt_account_id: 'acct-stub', chatgpt_plan_type: 'plus' };
  const access = jwt({ exp: Math.floor(Date.now() / 1000) + 3600, 'https://api.openai.com/auth': auth, n });
  const refresh = 'rt-stub-' + n;
  accessTokens.add(access);
  refreshTokens.set(refresh, true);
  return { access_token: access, refresh_token: refresh, id_token: jwt({ email: 'chatgpt-person@example.test', 'https://api.openai.com/auth': auth }), expires_in: 3600 };
}

function chatgpt(req, res, path, query, raw) {
  const form = () => Object.fromEntries(new URLSearchParams(raw));
  const body = () => { try { return JSON.parse(raw || '{}'); } catch { return {}; } };
  const bearer = (req.headers.authorization || '').replace(/^Bearer /, '');
  if (req.method === 'POST' && path === '/api/accounts/deviceauth/usercode') {
    const id = 'deviceauth_' + (++issued);
    const code = Math.random().toString(36).slice(2, 6).toUpperCase() + '-' + Math.random().toString(36).slice(2, 7).toUpperCase();
    devices.set(id, { code, approved: false });
    json(res, 200, { device_auth_id: id, user_code: code, interval: '3' });
    return true;
  }
  if (req.method === 'POST' && path === '/codex/device/approve') {
    const code = query.get('code');
    const found = [...devices.values()].find(d => d.code === code);
    if (found) { found.approved = true; }
    json(res, found ? 200 : 404, { approved: !!found });
    return true;
  }
  if (req.method === 'POST' && path === '/api/accounts/deviceauth/token') {
    const b = body();
    const device = devices.get(b.device_auth_id);
    if (!device || device.code !== b.user_code) { json(res, 404, { error: 'unknown device' }); return true; }
    if (!device.approved) { json(res, 403, { error: 'authorization_pending' }); return true; }
    json(res, 200, { authorization_code: 'code-' + b.device_auth_id, code_verifier: 'verifier-' + b.device_auth_id });
    return true;
  }
  if (req.method === 'POST' && path === '/oauth/token') {
    const f = form();
    if (f.grant_type === 'authorization_code' && f.code_verifier === 'verifier-' + String(f.code).slice(5)) { json(res, 200, issue()); return true; }
    if (f.grant_type === 'refresh_token' && refreshTokens.get(f.refresh_token)) { refreshTokens.set(f.refresh_token, false); json(res, 200, issue()); return true; }
    json(res, 400, { error: 'invalid_grant' });
    return true;
  }
  if (path.startsWith('/backend-api/codex/')) {
    if (!accessTokens.has(bearer)) { json(res, 401, { detail: 'Unauthorized' }); return true; }
    if (req.method === 'GET' && path === '/backend-api/codex/models') {
      json(res, 200, { models: [{ slug: 'gpt-stub', display_name: 'GPT Stub', visibility: 'list' }, { slug: 'gpt-stub-mini', display_name: 'GPT Stub mini', visibility: 'list' }] });
      return true;
    }
    if (req.method === 'POST' && path === '/backend-api/codex/responses') {
      const b = body();
      const user = (b.input || []).filter(i => i.role === 'user').pop();
      const text = 'ChatGPT stub: ' + ((user?.content || [])[0]?.text || '');
      res.writeHead(200, { 'Content-Type': 'text/event-stream' });
      const send = e => res.write(`event: ${e.type}\ndata: ${JSON.stringify(e)}\n\n`);
      send({ type: 'response.created', response: { id: 'resp_stub' } });
      for (const piece of text.split(/(?<= )/)) { send({ type: 'response.output_text.delta', delta: piece }); }
      send({ type: 'response.completed', response: { id: 'resp_stub', usage: { input_tokens: 10, output_tokens: text.split(' ').length } } });
      res.end();
      return true;
    }
  }
  return false;
}

http.createServer((req, res) => {
  let raw = '';
  req.on('data', c => { raw += c; });
  req.on('end', () => {
    const path = req.url.split('?')[0];
    if (chatgpt(req, res, path, new URLSearchParams(req.url.split('?')[1] || ''), raw)) {
      return;
    }
    if (req.method === 'GET' && path === '/v1/models') {
      return json(res, 200, { object: 'list', data: models.map(id => ({ id, object: 'model', owned_by: 'stub' })) });
    }
    if (req.method === 'GET' && path === '/mail') {
      return json(res, 200, mails); // what the SMTP server below kept
    }
    // A stand-in for the media of WhatsApp's Graph API, in its two steps (the connector gets .../graph/v21.0 as its address): what the picture is, then the picture.
    if (req.method === 'GET' && path === '/graph/v21.0/e2e-photo') {
      return json(res, 200, { id: 'e2e-photo', mime_type: 'image/png', file_size: photo.length, url: `http://${req.headers.host}/graph/media/e2e-photo` });
    }
    if (req.method === 'GET' && path === '/graph/media/e2e-photo') {
      res.writeHead(200, { 'Content-Type': 'image/png' });
      return res.end(photo);
    }
    // A stand-in for the window of MatOS's home screen: a page of another origin that frames ?src= (MatAi allows it when MAT_FRAME_ANCESTORS names this origin).
    if (req.method === 'GET' && path === '/frame') {
      const src = new URLSearchParams(req.url.split('?')[1] || '').get('src') || '';
      if (!/^https?:\/\/[\w.:-]+\/[\w/?=&%.-]*$/.test(src)) { return json(res, 400, { error: 'src must be an address' }); }
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      return res.end(`<!DOCTYPE html><html><head><title>Window</title><link rel="icon" href="data:,"><style>body{margin:0}iframe{display:block;width:720px;height:640px;border:0}</style></head><body><iframe id="window" src="${src}"></iframe></body></html>`);
    }
    let body = {};
    try { body = raw ? JSON.parse(raw) : {}; } catch { return json(res, 400, { error: { message: 'Not JSON.' } }); }
    if (req.method === 'POST' && path === '/v1/embeddings') {
      const inputs = Array.isArray(body.input) ? body.input : [body.input];
      return json(res, 200, { object: 'list', model: body.model, data: inputs.map((_, i) => ({ object: 'embedding', index: i, embedding: [0.1, 0.2, 0.3] })), usage: { prompt_tokens: 3, total_tokens: 3 } });
    }
    if (req.method === 'POST' && path === '/v1/chat/completions') {
      const call = agent(body);
      if (call) {
        return json(res, 200, { id: 'chatcmpl-stub', object: 'chat.completion', created: Math.floor(Date.now() / 1000), model: body.model, choices: [{ index: 0, message: call, finish_reason: call.tool_calls ? 'tool_calls' : 'stop' }], usage: { prompt_tokens: 30, completion_tokens: 8, total_tokens: 38 } });
      }
      const text = reply(body.messages || []);
      const usage = { prompt_tokens: 12, completion_tokens: text.split(/\s+/).length, total_tokens: 12 + text.split(/\s+/).length };
      if (!body.stream) {
        return json(res, 200, { id: 'chatcmpl-stub', object: 'chat.completion', created: Math.floor(Date.now() / 1000), model: body.model, choices: [{ index: 0, message: { role: 'assistant', content: text }, finish_reason: 'stop' }], usage });
      }
      res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache' });
      const words = text.split(/(?<= )/);
      let i = 0;
      const chunk = delta => `data: ${JSON.stringify({ id: 'chatcmpl-stub', object: 'chat.completion.chunk', created: Math.floor(Date.now() / 1000), model: body.model, choices: [{ index: 0, delta, finish_reason: null }] })}\n\n`;
      const timer = setInterval(() => {
        if (i < words.length) { res.write(chunk({ content: words[i++] })); return; }
        clearInterval(timer);
        res.write(`data: ${JSON.stringify({ id: 'chatcmpl-stub', object: 'chat.completion.chunk', model: body.model, choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage })}\n\n`);
        res.end('data: [DONE]\n\n');
      }, /^long:/.test(questionOf(body.messages || [])) ? 60 : 25);
      res.on('close', () => clearInterval(timer));
      return;
    }
    json(res, 404, { error: { message: `No ${req.method} ${path} here.` } });
  });
}).listen(port, () => console.log(`stub on ${port}`));

// ------------------------------------------------------------------ the mail
// A stand-in for MatSMTP: an SMTP server on SMTP_PORT (default 2025, MatSMTP's port in the network) without TLS that takes AUTH PLAIN and LOGIN and keeps every
// mail, which GET /mail on the HTTP port lists ({ user, from, to, subject, text }, the newest last; the text decoded from quoted-printable). Nothing is delivered.
const net = require('net');
const smtpPort = Number(process.env.SMTP_PORT || 2025);

function decodeQp(text) {
  const bytes = [];
  const soft = text.replace(/=\r?\n/g, '');
  for (let i = 0; i < soft.length; i++) {
    if (soft[i] === '=' && /^[0-9A-F]{2}$/i.test(soft.substr(i + 1, 2))) { bytes.push(parseInt(soft.substr(i + 1, 2), 16)); i += 2; } else { bytes.push(...Buffer.from(soft[i], 'utf8')); }
  }
  return Buffer.from(bytes).toString('utf8');
}

function parseMail(raw) {
  const split = raw.indexOf('\r\n\r\n');
  const head = split < 0 ? raw : raw.slice(0, split);
  let body = split < 0 ? '' : raw.slice(split + 4);
  const header = name => ((new RegExp('^' + name + ':\\s*(.*(?:\\r\\n[ \\t].*)*)', 'mi').exec(head) || [])[1] || '').replace(/\r\n[ \t]/g, ' ').trim();
  const encoding = header('Content-Transfer-Encoding').toLowerCase();
  if (encoding === 'quoted-printable') { body = decodeQp(body); } else if (encoding === 'base64') { body = Buffer.from(body.replace(/\s/g, ''), 'base64').toString('utf8'); }
  return { subject: header('Subject'), text: body.replace(/\r\n/g, '\n') };
}

const mails = [];
net.createServer(socket => {
  let buffer = '', data = null, user = null, auth = null, from = null, to = [];
  const say = line => socket.write(line + '\r\n');
  say('220 stub ESMTP');
  socket.on('data', chunk => {
    buffer += chunk.toString('utf8');
    let at;
    while ((at = buffer.indexOf('\r\n')) >= 0) {
      const line = buffer.slice(0, at);
      buffer = buffer.slice(at + 2);
      if (data !== null) {
        if (line === '.') {
          mails.push({ user, from, to, ...parseMail(data.join('\r\n')) });
          data = null; from = null; to = [];
          say('250 2.0.0 kept');
        } else { data.push(line.startsWith('..') ? line.slice(1) : line); }
        continue;
      }
      if (auth === 'plain') { user = Buffer.from(line, 'base64').toString('utf8').split(String.fromCharCode(0))[1] || null; auth = null; say('235 2.7.0 ok'); continue; }
      if (auth === 'login-user') { user = Buffer.from(line, 'base64').toString('utf8'); auth = 'login-pass'; say('334 UGFzc3dvcmQ6'); continue; }
      if (auth === 'login-pass') { auth = null; say('235 2.7.0 ok'); continue; }
      const [verb, ...rest] = line.split(' ');
      switch (verb.toUpperCase()) {
        case 'EHLO': say('250-stub'); say('250-AUTH PLAIN LOGIN'); say('250 8BITMIME'); break;
        case 'HELO': say('250 stub'); break;
        case 'AUTH': {
          const mechanism = (rest[0] || '').toUpperCase();
          if (mechanism === 'PLAIN' && rest[1]) { user = Buffer.from(rest[1], 'base64').toString('utf8').split(String.fromCharCode(0))[1] || null; say('235 2.7.0 ok'); }
          else if (mechanism === 'PLAIN') { auth = 'plain'; say('334 '); }
          else if (mechanism === 'LOGIN') { auth = 'login-user'; say('334 VXNlcm5hbWU6'); }
          else { say('504 5.5.4 unknown mechanism'); }
          break;
        }
        case 'MAIL': from = (/<([^>]*)>/.exec(line) || [])[1] || ''; say('250 2.1.0 ok'); break;
        case 'RCPT': to.push((/<([^>]*)>/.exec(line) || [])[1] || ''); say('250 2.1.5 ok'); break;
        case 'DATA': data = []; say('354 end with .'); break;
        case 'RSET': from = null; to = []; say('250 ok'); break;
        case 'NOOP': say('250 ok'); break;
        case 'QUIT': say('221 bye'); socket.end(); break;
        default: say('502 5.5.2 not here');
      }
    }
  });
  socket.on('error', () => {});
}).listen(smtpPort, () => console.log(`smtp on ${smtpPort}`));
