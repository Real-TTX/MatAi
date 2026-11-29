// A fake OpenAI-compatible server for the browser checks and the screenshots: it answers /v1/models, /v1/chat/completions (also as a stream) and /v1/embeddings
// with made-up text, so no real provider and no real key is ever used. Offered tools (an agent of MatAi), it calls them: "run: <command>" calls ssh_exec on the
// first server, "read: <path>" ssh_read_file; after a tool result it answers with the result's last line. Run on MatAi's dev network with the alias "ollama":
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
  const m = /^(run|read):\s*(.+)$/.exec(text.split('\n')[0].trim());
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
