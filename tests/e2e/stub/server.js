// A fake OpenAI-compatible server for the browser checks and the screenshots: it answers /v1/models, /v1/chat/completions (also as a stream) and /v1/embeddings
// with made-up text, so no real provider and no real key is ever used. Offered tools (an agent of MatAi), it calls them: "run: <command>" calls ssh_exec on the
// first server, "read: <path>" ssh_read_file, "tool: <name> <json>" any tool it is offered; after a tool result it answers with the result's last line. It also stands in for MatSMTP (an SMTP server on
// 2025 that keeps the mail, GET /mail lists it; see the end). Run on MatAi's dev network with the alias "ollama":
//   docker run -d --name matai-dev-stub --network matai-dev_default --network-alias ollama -v <this folder>:/stub:ro node:22-alpine node /stub/server.js
const http = require('http');

const port = Number(process.env.PORT || 11434);
const models = ['llama3.1:8b', 'qwen2.5:7b', 'nomic-embed-text'];

function reply(messages) {
  const last = [...messages].reverse().find(m => m.role === 'user');
  const question = typeof last?.content === 'string' ? last.content : 'your question';
  const system = messages.filter(m => m.role === 'system').length;
  return `This is the test server answering "${question.slice(0, 80)}".\n\n- It saw ${messages.length} message(s), ${system} of them instructions.\n- **No real model** was asked.`;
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
  const text = typeof user?.content === 'string' ? user.content.trim() : '';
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

function json(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify(body));
}

http.createServer((req, res) => {
  let raw = '';
  req.on('data', c => { raw += c; });
  req.on('end', () => {
    const path = req.url.split('?')[0];
    if (req.method === 'GET' && path === '/v1/models') {
      return json(res, 200, { object: 'list', data: models.map(id => ({ id, object: 'model', owned_by: 'stub' })) });
    }
    if (req.method === 'GET' && path === '/mail') {
      return json(res, 200, mails); // what the SMTP server below kept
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
      }, 25);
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
