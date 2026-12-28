/* MatAi: the behaviour only this app has. Plain JavaScript, no build step.
   The shell, the theme, dialogs (data-confirm), forms, validation, copy (data-copy) and the dependent fields (data-show-if) are the toolkit's:
   wwwroot/matui/matui.js. Every behaviour here is switched on by a data-* attribute.

   - data-meter="42"            the width of a .mat-meter__fill in percent (a bar in a table: a chart as a table)
   - data-reload="4"            the page loads itself again after so many seconds (a run of an automation that is queued or running)
   - data-routes                the routes of a virtual model: add, remove and move rows (a <template data-route-template> is the new row); each row's
                                model is a list of the chosen profile's models (data-models-url, refilled when the profile or the kind changes)
   - data-model-pick            a list of a profile's models beside the field that is posted (data-model-name); "Another name …" opens the field
   - data-model-picker          such a list with a fixed address (data-models-url): the next step on a profile's page
   - data-chat                  AI Chat, the chat of a signed-in person (/Chat): send, stream (followed while the person is at the end, else "Jump to
                                latest"), stop, regenerate, edit and resend the last question, copy, files (attach, paste, drop: uploaded at once, sent with the
                                next question), the starters; the
                                past chats at the side (grouped by day, search, rename, pin, delete; a drawer on a narrow screen); with an agent its
                                tool calls and the approve / deny step (POST /chat/api/decide)
   - data-file-view             a picture of a message (Pages/Chat/_Files): a click shows it large, with the others of its message
   - data-assistant-chat        the chat of a public assistant (/a/{slug}): the conversation stays in the visitor's tab only
   - data-markdown              text that is shown as Markdown; the Markdown becomes elements (never HTML from the text: no injection)
   - data-chatgpt               the sign-in of a ChatGPT account on its profile: OpenAI's code, the countdown, asking until it was confirmed */
(function () {
  'use strict';

  var $$ = function (sel, root) { return Array.prototype.slice.call((root || document).querySelectorAll(sel)); };
  var el = function (tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) { e.className = cls; }
    if (text != null) { e.textContent = text; }
    return e;
  };

  // ------------------------------------------------------------------ bars of a table

  $$('[data-reload]').forEach(function (node) {
    var seconds = Math.max(2, Number(node.getAttribute('data-reload')) || 5);
    setTimeout(function () { if (!document.hidden) { location.reload(); } else { document.addEventListener('visibilitychange', function () { location.reload(); }, { once: true }); } }, seconds * 1000);
  });

  $$('[data-meter]').forEach(function (fill) {
    var v = Math.max(0, Math.min(100, parseFloat(fill.getAttribute('data-meter')) || 0));
    fill.style.setProperty('--mat-meter', v + '%');
  });

  // ------------------------------------------------------------------ a select that applies at once: <select data-autosubmit> (the month of the usage)

  $$('select[data-autosubmit]').forEach(function (select) {
    select.addEventListener('change', function () { if (select.form) { select.form.requestSubmit ? select.form.requestSubmit() : select.form.submit(); } });
  });

  // ------------------------------------------------------------------ Markdown, safely: every text goes in as text, only these elements are made

  function safeUrl(url) {
    return /^(https?:\/\/|mailto:)/i.test(url) ? url : null;
  }

  // Inline: `code`, **bold**, *italic* / _italic_, [text](https://...).
  function inline(text, parent) {
    var re = /(`+)([\s\S]*?)\1|\*\*([\s\S]+?)\*\*|__([\s\S]+?)__|\*([^*\s][^*]*?)\*|_([^_\s][^_]*?)_|\[([^\]]+)\]\(([^)\s]+)\)/;
    while (text.length) {
      var m = re.exec(text);
      if (!m) { parent.appendChild(document.createTextNode(text)); return; }
      if (m.index > 0) { parent.appendChild(document.createTextNode(text.slice(0, m.index))); }
      if (m[1]) { parent.appendChild(el('code', null, m[2])); }
      else if (m[3] || m[4]) { var b = el('strong'); inline(m[3] || m[4], b); parent.appendChild(b); }
      else if (m[5] || m[6]) { var i = el('em'); inline(m[5] || m[6], i); parent.appendChild(i); }
      else if (m[7]) {
        var url = safeUrl(m[8]);
        if (url) { var a = el('a'); a.href = url; a.rel = 'noopener noreferrer nofollow'; a.target = '_blank'; inline(m[7], a); parent.appendChild(a); }
        else { parent.appendChild(document.createTextNode(m[0])); }
      }
      text = text.slice(m.index + m[0].length);
    }
  }

  function lines(parent, rows) {
    rows.forEach(function (row, n) {
      if (n > 0) { parent.appendChild(el('br')); }
      inline(row, parent);
    });
  }

  function cells(row) {
    return row.trim().replace(/^\|/, '').replace(/\|$/, '').split('|').map(function (c) { return c.trim(); });
  }

  // Blocks: fenced code, headings, lists, quotes, tables, paragraphs.
  function markdown(source, target) {
    while (target.firstChild) { target.removeChild(target.firstChild); }
    var all = String(source || '').replace(/\r\n?/g, '\n').split('\n');
    var i = 0;
    while (i < all.length) {
      var line = all[i];
      var fence = /^\s*(```|~~~)\s*([\w+-]*)\s*$/.exec(line);
      if (fence) {
        var code = [];
        i++;
        while (i < all.length && all[i].trim().indexOf(fence[1]) !== 0) { code.push(all[i]); i++; }
        i++;
        // A code block: its language and a copy button above the code (the button works through a click on the document: data-code-copy).
        var pre = el('pre');
        var c = el('code', null, code.join('\n'));
        if (fence[2]) { c.setAttribute('data-lang', fence[2]); }
        pre.appendChild(c);
        var block = el('div', 'ai-code');
        var codeHead = el('div', 'ai-code__head');
        codeHead.appendChild(el('span', 'ai-code__lang', fence[2] || 'code'));
        var copy = iconButton('copy', 'Copy the code');
        copy.setAttribute('data-code-copy', '');
        codeHead.appendChild(copy);
        block.appendChild(codeHead);
        block.appendChild(pre);
        target.appendChild(block);
        continue;
      }
      if (!line.trim()) { i++; continue; }
      var heading = /^(#{1,6})\s+(.*)$/.exec(line);
      if (heading) {
        var h = el(heading[1].length <= 2 ? 'h3' : 'h4');
        inline(heading[2], h);
        target.appendChild(h);
        i++;
        continue;
      }
      if (/^\s*([-*+]|\d+[.)])\s+/.test(line)) {
        var ordered = /^\s*\d+[.)]\s+/.test(line);
        var list = el(ordered ? 'ol' : 'ul');
        while (i < all.length && /^\s*([-*+]|\d+[.)])\s+/.test(all[i])) {
          var li = el('li');
          inline(all[i].replace(/^\s*([-*+]|\d+[.)])\s+/, ''), li);
          list.appendChild(li);
          i++;
        }
        target.appendChild(list);
        continue;
      }
      if (/^\s*>/.test(line)) {
        var quote = [];
        while (i < all.length && /^\s*>/.test(all[i])) { quote.push(all[i].replace(/^\s*>\s?/, '')); i++; }
        var bq = el('blockquote');
        lines(bq, quote);
        target.appendChild(bq);
        continue;
      }
      if (/^\s*\|.*\|\s*$/.test(line) && i + 1 < all.length && /^\s*\|?\s*:?-{2,}/.test(all[i + 1])) {
        var table = el('table');
        var head = el('tr');
        cells(line).forEach(function (t) { var th = el('th'); inline(t, th); head.appendChild(th); });
        var thead = el('thead');
        thead.appendChild(head);
        table.appendChild(thead);
        var tbody = el('tbody');
        i += 2;
        while (i < all.length && /^\s*\|.*\|\s*$/.test(all[i])) {
          var tr = el('tr');
          cells(all[i]).forEach(function (t) { var td = el('td'); inline(t, td); tr.appendChild(td); });
          tbody.appendChild(tr);
          i++;
        }
        table.appendChild(tbody);
        var wrap = el('div', 'mat-table-wrap');
        wrap.appendChild(table);
        target.appendChild(wrap);
        continue;
      }
      var para = [];
      while (i < all.length && all[i].trim() && !/^\s*(```|~~~|#{1,6}\s|[-*+]\s|\d+[.)]\s|>)/.test(all[i])) { para.push(all[i]); i++; }
      if (!para.length) { para.push(all[i]); i++; }
      var p = el('p');
      lines(p, para);
      target.appendChild(p);
    }
  }

  window.MatAiMarkdown = markdown;
  $$('[data-markdown]').forEach(function (node) { node._raw = node.textContent; markdown(node._raw, node); });

  // ------------------------------------------------------------------ the models of a profile: a list to choose from, a field for another name

  // A picker is a <select data-model-pick> (no name: it only helps) beside the <input data-model-name> that is posted. The list comes from
  // /Models/Edit?handler=ProfileModels (JSON: models, suggested, error); with a list the field hides behind it and "Another name …" opens it again,
  // without one (a provider that cannot list) the field is all there is. Each address is asked once per page.
  var OTHER = '\u0001other';
  var modelLists = {};
  function profileModels(url) {
    if (!modelLists[url]) {
      modelLists[url] = fetch(url, { headers: { Accept: 'application/json' }, credentials: 'same-origin' })
        .then(function (r) { if (!r.ok) { throw new Error('HTTP ' + r.status); } return r.json(); })
        .catch(function () { delete modelLists[url]; return { models: [], suggested: false, error: 'the list could not be loaded' }; });
    }
    return modelLists[url];
  }

  // Fills a picker from url (null: no profile chosen). An empty field takes the model the server prefers (only a ChatGPT account's own list has one), else
  // the list says "Choose a model …": the first of an alphabetical list is often no chat model at all. replace: a field that held a model of the list before
  // is emptied the same way (the profile changed, so the old name is most likely not one of the new provider's). A name the list does not have stays in the
  // field with a warning: a request for it fails unless the provider knows that name.
  function fillPicker(wrap, hint, url, replace) {
    var pick = wrap.querySelector('[data-model-pick]');
    var field = wrap.querySelector('[data-model-name]');
    var token = (wrap._token || 0) + 1;
    wrap._token = token;
    wrap._hintEl = hint;
    if (!url) {
      pick.hidden = true;
      pick.replaceChildren();
      field.hidden = false;
      field.placeholder = 'Choose a profile first';
      wrap._list = [];
      if (hint) { hint.textContent = ''; hint.classList.remove('mat-text-warning'); }
      return;
    }
    if (hint) { hint.textContent = 'Loading the models of the profile …'; }
    profileModels(url).then(function (data) {
      if (wrap._token !== token) { return; }
      var models = data.models || [];
      var before = wrap._list || [];
      var current = field.value.trim();
      if (models.length && (!current || (replace && before.indexOf(current) >= 0))) {
        current = data.preferred && models.indexOf(data.preferred) >= 0 ? data.preferred : '';
        field.value = current;
      }
      wrap._list = models;
      pick.replaceChildren();
      var unknown = !!current && models.length > 0 && models.indexOf(current) < 0;
      if (models.length) {
        if (!current) {
          var none = el('option', null, 'Choose a model …');
          none.value = '';
          pick.appendChild(none);
        }
        models.forEach(function (m) { var o = el('option', null, m); o.value = m; pick.appendChild(o); });
        var other = el('option', null, 'Another name …');
        other.value = OTHER;
        pick.appendChild(other);
        pick.value = unknown ? OTHER : current;
        pick.hidden = false;
        field.hidden = !unknown;
      } else {
        pick.hidden = true;
        field.hidden = false;
      }
      field.placeholder = 'The name of the model';
      if (hint) {
        var why = function (text) { return text ? ' (' + text.replace(/\.$/, '') + ')' : ''; };
        var text = data.note ? data.note
          : !models.length ? 'The provider ' + (data.error ? 'gave no list' + why(data.error) : 'lists no models') + ': type the name.'
          : data.suggested ? 'The account lists no models' + why(data.error) + ': these are the models of the Codex CLI, the plan may not offer every one.'
          : '';
        wrap._hint = text;
        if (unknown) {
          text = current + (data.suggested ? ' is not one of the Codex CLI’s models' : ' is not among the models of this profile')
            + ': requests for it fail unless the provider knows this name. Choose one of the list.' + (text ? ' ' + text : '');
        }
        hint.textContent = text;
        hint.classList.toggle('mat-text-warning', unknown);
      }
    });
  }

  document.addEventListener('change', function (e) {
    var pick = e.target.closest && e.target.closest('[data-model-pick]');
    if (!pick) { return; }
    var wrap = pick.parentElement;
    var field = wrap.querySelector('[data-model-name]');
    if (pick.value === OTHER) {
      if ((wrap._list || []).indexOf(field.value.trim()) >= 0) { field.value = ''; }
      field.hidden = false;
      field.focus();
    } else {
      // A model of the list, or "Choose a model …" (empty: the form says so when it is sent).
      field.value = pick.value;
      field.hidden = true;
      var hint = wrap._hintEl;
      if (hint && hint.classList.contains('mat-text-warning')) { hint.textContent = wrap._hint || ''; hint.classList.remove('mat-text-warning'); }
    }
  });

  // The next step on a profile's page: one model of the profile for the models without a route.
  $$('[data-model-picker]').forEach(function (wrap) {
    fillPicker(wrap, wrap.querySelector('[data-model-hint]'), wrap.getAttribute('data-models-url'), false);
  });

  // ------------------------------------------------------------------ the routes of a virtual model

  $$('[data-routes]').forEach(function (root) {
    var list = root.querySelector('.ai-routes');
    var template = root.querySelector('template[data-route-template]');
    var modelsUrl = root.getAttribute('data-models-url');
    var kindSelect = document.getElementById('Input_Kind');
    function kind() { return kindSelect ? kindSelect.value : 'Chat'; }
    function load(row, replace) {
      var profile = row.querySelector('select[name$=".ProfileId"]').value;
      var url = profile && modelsUrl ? modelsUrl + '&profile=' + encodeURIComponent(profile) + '&kind=' + encodeURIComponent(kind()) : null;
      fillPicker(row.querySelector('.ai-route__model'), row.querySelector('[data-model-hint]'), url, replace);
    }
    // A ChatGPT account has no embeddings: an embedding model does not offer it (one already chosen stays, so the server can say why).
    function accounts() {
      var embedding = kind() === 'Embedding';
      $$('option[data-kind="ChatGpt"]', list).forEach(function (o) { o.disabled = embedding && !o.selected; });
    }
    function renumber() {
      $$('.ai-route', list).forEach(function (row, n) {
        row.querySelector('.ai-route__pos').textContent = String(n + 1);
        $$('select[name], input[name]', row).forEach(function (input) {
          input.name = input.name.replace(/Routes\[\d+\]/, 'Routes[' + n + ']');
          if (input.id) { input.id = input.id.replace(/Routes_\d+_/, 'Routes_' + n + '_'); }
        });
      });
      var add = root.querySelector('[data-route-add]');
      if (add) { add.disabled = $$('.ai-route', list).length >= parseInt(root.getAttribute('data-max') || '6', 10); }
    }
    root.addEventListener('click', function (e) {
      var button = e.target.closest('button');
      if (!button || !root.contains(button)) { return; }
      var row = button.closest('.ai-route');
      if (button.hasAttribute('data-route-add')) {
        list.appendChild(template.content.firstElementChild.cloneNode(true));
        renumber();
        accounts();
        var last = list.lastElementChild.querySelector('select');
        if (last) { last.focus(); }
      } else if (button.hasAttribute('data-route-remove') && row) {
        row.remove();
        renumber();
      } else if (button.hasAttribute('data-route-up') && row && row.previousElementSibling) {
        list.insertBefore(row, row.previousElementSibling);
        renumber();
      }
    });
    root.addEventListener('change', function (e) {
      if (e.target.matches('select[name$=".ProfileId"]')) { load(e.target.closest('.ai-route'), true); }
    });
    if (kindSelect) {
      kindSelect.addEventListener('change', function () {
        accounts();
        $$('.ai-route', list).forEach(function (row) { load(row, true); });
      });
    }
    $$('.ai-route', list).forEach(function (row) { load(row, false); });
    accounts();
    renumber();
  });

  // ------------------------------------------------------------------ reading server-sent events from a fetch

  function readEvents(response, onEvent) {
    var reader = response.body.getReader();
    var decoder = new TextDecoder();
    var buffer = '';
    function pump() {
      return reader.read().then(function (part) {
        if (part.done) { return; }
        buffer += decoder.decode(part.value, { stream: true });
        var cut;
        while ((cut = buffer.indexOf('\n\n')) >= 0) {
          var block = buffer.slice(0, cut);
          buffer = buffer.slice(cut + 2);
          var data = block.split('\n').filter(function (l) { return l.indexOf('data:') === 0; }).map(function (l) { return l.slice(5).replace(/^ /, ''); }).join('\n');
          if (data) {
            try { onEvent(JSON.parse(data)); } catch (err) { /* not JSON: ignored */ }
          }
        }
        return pump();
      });
    }
    return pump();
  }

  function antiforgery() {
    var input = document.querySelector('input[name="__RequestVerificationToken"]');
    return input ? input.value : '';
  }

  function copyText(text, button) {
    if (!navigator.clipboard) { return; }
    navigator.clipboard.writeText(text).then(function () {
      var label = button.getAttribute('aria-label');
      button.setAttribute('aria-label', 'Copied');
      button.classList.add('is-active');
      setTimeout(function () { button.setAttribute('aria-label', label); button.classList.remove('is-active'); }, 1200);
    });
  }

  function icon(name) {
    var svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'mat-icon');
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('focusable', 'false');
    var use = document.createElementNS('http://www.w3.org/2000/svg', 'use');
    use.setAttribute('href', '#mat-i-' + name);
    svg.appendChild(use);
    return svg;
  }

  function iconButton(name, label) {
    var b = el('button', 'mat-btn mat-btn--ghost mat-btn--icon mat-btn--sm');
    b.type = 'button';
    b.setAttribute('aria-label', label);
    b.title = label;
    b.appendChild(icon(name));
    return b;
  }

  // A message of the log: who (an answer), the body (Markdown for an answer, plain text for a question), the tools.
  function message(log, role, text, who) {
    var box = el('div', 'ai-msg ai-msg--' + role);
    if (role !== 'user' && who) { box.appendChild(el('div', 'ai-msg__who', who)); }
    var body = el('div', 'ai-msg__body');
    if (role === 'user') { body.textContent = text; } else { markdown(text, body); }
    box.appendChild(body);
    box._raw = text;
    log.appendChild(box);
    return box;
  }

  function autoGrow(textarea) {
    function fit() {
      textarea.style.height = 'auto';
      textarea.style.height = Math.min(textarea.scrollHeight, 224) + 'px';
    }
    textarea.addEventListener('input', fit);
    return fit;
  }

  function scrollDown(scroller) { scroller.scrollTop = scroller.scrollHeight; }

  // The copy button of a code block (Markdown draws it, also while an answer streams): the code of its block.
  document.addEventListener('click', function (e) {
    var button = e.target.closest && e.target.closest('[data-code-copy]');
    if (!button) { return; }
    var code = button.closest('.ai-code').querySelector('pre');
    copyText(code ? code.textContent : '', button);
  });

  function post(url, body) {
    return fetch(url, {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'Accept': 'application/json', 'RequestVerificationToken': antiforgery() },
      body: JSON.stringify(body)
    }).then(function (r) {
      if (r.ok) { return r.status === 204 ? {} : r.json(); }
      return r.json().catch(function () { return {}; }).then(function (d) { throw new Error(d.error || ('The request failed (' + r.status + ').')); });
    });
  }

  function say(text, tone) {
    if (window.MatUi && window.MatUi.toast) { window.MatUi.toast(text, tone ? { tone: tone } : undefined); }
  }

  // ------------------------------------------------------------------ files: how they look (Pages/Chat/_Files and Support/FileView draw the same) and a picture large

  function extensionOf(name) {
    var dot = String(name).lastIndexOf('.');
    return dot < 0 ? '' : name.slice(dot + 1).toLowerCase();
  }

  function fileIcon(name, kind) {
    if (kind === 'image') { return icon('image'); }
    var type = extensionOf(name);
    if (/^(xlsx|ods|csv|tsv)$/.test(type)) { return icon('table'); }
    if (type === 'eml') { return icon('mail'); }
    if (/^(zip|7z|rar|gz|tar)$/.test(type)) { return icon('archive'); }
    return kind === 'other' ? icon('file') : icon('file-text');
  }

  function fileSize(bytes) {
    if (bytes < 1024) { return bytes + ' bytes'; }
    if (bytes < 1024 * 1024) { return Math.floor((bytes + 512) / 1024) + ' KB'; }
    return String(Math.round(bytes / (1024 * 1024) * 10) / 10) + ' MB';
  }

  function fileMeta(name, size) {
    var type = extensionOf(name);
    return (type && type.length <= 5 ? type.toUpperCase() + ', ' : '') + fileSize(size);
  }

  // The files of a message or of a tool call, as the server describes them ({ id, name, kind, size, url, view, thumb, … }).
  function drawFileCards(files) {
    var box = el('div', 'ai-files');
    box.setAttribute('data-files', '');
    var rows = {};
    // The pictures first, then the others: two rows of their own.
    var pictures = files.filter(function (f) { return f.kind === 'image'; });
    pictures.concat(files.filter(function (f) { return f.kind !== 'image'; })).forEach(function (f) {
      var card = el('a', f.kind === 'image' ? 'ai-file-picture' : 'ai-file');
      card.setAttribute('data-file', String(f.id));
      card.title = f.name;
      if (f.kind === 'image') {
        card.href = f.view;
        card.target = '_blank';
        card.rel = 'noopener';
        card.setAttribute('data-file-view', '');
        card.setAttribute('data-name', f.name);
        var img = el('img');
        img.alt = f.name;
        if (f.width && f.height) {
          var scale = Math.min(1, 320 / f.width, 288 / f.height);
          img.width = Math.max(1, Math.round(f.width * scale));
          img.height = Math.max(1, Math.round(f.height * scale));
        }
        img.src = f.thumb;
        card.appendChild(img);
      } else {
        card.href = f.url;
        card.setAttribute('download', '');
        var face = el('span', 'ai-file__face');
        face.appendChild(fileIcon(f.name, f.kind));
        card.appendChild(face);
        var text = el('span', 'ai-file__text');
        text.appendChild(el('span', 'ai-file__name', f.name));
        text.appendChild(el('span', 'ai-file__meta', fileMeta(f.name, f.size)));
        if (f.note) { text.appendChild(el('span', 'ai-file__meta', f.note)); }
        card.appendChild(text);
        card.appendChild(icon('download'));
      }
      var row = f.kind === 'image' ? 'pictures' : 'others';
      if (!rows[row]) { rows[row] = el('div', 'ai-files__row'); box.appendChild(rows[row]); }
      rows[row].appendChild(card);
    });
    return box;
  }

  // The dialog that shows a picture large; the arrows (also of the keyboard) go through the pictures of its message.
  var viewer = null;
  function pictureViewer() {
    if (viewer) { return viewer; }
    var dialog = el('dialog', 'mat-dialog ai-viewer');
    dialog.setAttribute('aria-labelledby', 'file-viewer-name');
    var head = el('div', 'mat-dialog__head');
    var name = el('h2', 'mat-dialog__title ai-viewer__name');
    name.id = 'file-viewer-name';
    var back = iconButton('chevron-left', 'Previous picture');
    var count = el('span', 'mat-hint ai-viewer__count');
    count.setAttribute('aria-live', 'polite');
    var next = iconButton('chevron-right', 'Next picture');
    var save = el('a', 'mat-btn mat-btn--ghost mat-btn--icon');
    save.setAttribute('aria-label', 'Download');
    save.setAttribute('download', '');
    save.title = 'Download';
    save.appendChild(icon('download'));
    var close = iconButton('x', 'Close');
    [back, next, close].forEach(function (b) { b.classList.remove('mat-btn--sm'); });
    close.classList.add('mat-dialog__close');
    close.setAttribute('data-dialog-close', '');
    [name, back, count, next, save, close].forEach(function (n) { head.appendChild(n); });
    var body = el('div', 'mat-dialog__body ai-viewer__body');
    var img = el('img');
    var wait = el('span', 'mat-spinner');
    img.addEventListener('load', function () { wait.hidden = true; });
    img.addEventListener('error', function () { wait.hidden = true; });
    body.appendChild(img);
    body.appendChild(wait);
    dialog.appendChild(head);
    dialog.appendChild(body);
    document.body.appendChild(dialog);
    var pictures = [];
    var at = 0;
    function show(n) {
      at = (n + pictures.length) % pictures.length;
      var link = pictures[at];
      name.textContent = link.getAttribute('data-name');
      name.title = name.textContent;
      img.removeAttribute('src');
      wait.hidden = false;
      img.alt = name.textContent;
      img.src = link.getAttribute('href');
      save.href = '/chat/files/' + link.getAttribute('data-file');
      back.hidden = next.hidden = count.hidden = pictures.length < 2;
      count.textContent = (at + 1) + ' of ' + pictures.length;
    }
    back.addEventListener('click', function () { show(at - 1); });
    next.addEventListener('click', function () { show(at + 1); });
    dialog.addEventListener('keydown', function (e) {
      if (pictures.length < 2 || (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight')) { return; }
      e.preventDefault();
      show(at + (e.key === 'ArrowLeft' ? -1 : 1));
    });
    dialog.addEventListener('close', function () { img.removeAttribute('src'); });
    viewer = {
      open: function (link) {
        pictures = $$('[data-file-view]', link.closest('[data-files]') || link.parentNode);
        show(pictures.indexOf(link));
        window.MatUi.dialog.open(dialog, link);
      }
    };
    return viewer;
  }

  document.addEventListener('click', function (e) {
    var link = e.target.closest && e.target.closest('a[data-file-view]');
    // With a key of the browser (a new tab, a new window) the link is a link.
    if (!link || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey || !window.MatUi || !window.MatUi.dialog) { return; }
    e.preventDefault();
    pictureViewer().open(link);
  });

  // ------------------------------------------------------------------ the files of the composer: uploaded at once, sent with the next question

  var MAX_FILES = 10;
  var MAX_BYTES = 25 * 1024 * 1024;
  var AT_ONCE = 1; // one after the other: the files keep the order of the person (the page and the model get them by their id)

  // What the server cannot open but some browsers can (Safari knows HEIC, all know AVIF): such a picture is sent as a JPEG.
  function foreignPicture(file) {
    return /^image\/(heic|heif|avif|tiff)/.test(file.type) || /^(heic|heif|avif|tiff?)$/.test(extensionOf(file.name));
  }

  function toJpeg(file) {
    if (!window.createImageBitmap) { return Promise.reject(new Error('no createImageBitmap')); }
    return createImageBitmap(file).then(function (bitmap) {
      var scale = Math.min(1, 4096 / Math.max(bitmap.width, bitmap.height)); // a phone has a limit for a canvas
      var canvas = el('canvas');
      canvas.width = Math.round(bitmap.width * scale);
      canvas.height = Math.round(bitmap.height * scale);
      canvas.getContext('2d').drawImage(bitmap, 0, 0, canvas.width, canvas.height);
      bitmap.close();
      return new Promise(function (done, fail) {
        canvas.toBlob(function (blob) {
          canvas.width = canvas.height = 0;
          if (blob) { done(new File([blob], file.name.replace(/\.[^.]*$/, '') + '.jpg', { type: 'image/jpeg' })); } else { fail(new Error('no blob')); }
        }, 'image/jpeg', 0.9);
      });
    });
  }

  /* The files a person attached, drawn as chips in host. An item: { name, size, picture, state: queued | preparing | uploading | done | failed, share, error,
     again (it can be tried once more), blob, file (the server's description once it is done) }. changed(wrong, acted) is called after every change of a state: what went
     wrong, and whether the person did it (removed one, tried it again). */
  function attachments(host, changed) {
    var items = [];

    function of(state) { return items.filter(function (i) { return i.state === state; }); }

    function draw(item) {
      var chip = item.chip;
      if (!chip) {
        chip = item.chip = el('div', 'ai-file ai-attach');
        chip.setAttribute('role', 'group');
        chip.setAttribute('aria-label', item.name);
        chip.title = item.name;
        item.face = el('span', 'ai-file__face');
        item.face.appendChild(fileIcon(item.name, item.picture ? 'image' : ''));
        var text = el('span', 'ai-file__text');
        text.appendChild(el('span', 'ai-file__name', item.name));
        item.meta = el('span', 'ai-file__meta');
        text.appendChild(item.meta);
        item.meter = el('span', 'mat-meter mat-meter--sm ai-attach__meter');
        item.meter.appendChild(el('span', 'mat-meter__fill'));
        text.appendChild(item.meter);
        chip.appendChild(item.face);
        chip.appendChild(text);
        item.retry = iconButton('refresh', 'Try ' + item.name + ' again');
        item.retry.addEventListener('click', function () { item.state = 'queued'; item.error = ''; draw(item); changed('', true); next(); });
        chip.appendChild(item.retry);
        item.off = iconButton('x', 'Remove ' + item.name);
        item.off.addEventListener('click', function () { remove(item, true); });
        chip.appendChild(item.off);
      }
      if (item.preview && !item.shown) {
        item.shown = true;
        var img = el('img');
        img.alt = '';
        img.addEventListener('load', function () { while (item.face.firstChild !== img) { item.face.removeChild(item.face.firstChild); } });
        img.addEventListener('error', function () { img.remove(); });
        item.face.appendChild(img);
        img.src = item.preview;
      }
      var running = item.state === 'uploading' || item.state === 'preparing' || item.state === 'queued';
      chip.classList.toggle('is-error', item.state === 'failed');
      item.retry.hidden = !(item.state === 'failed' && item.again);
      item.meter.hidden = !running;
      item.meter.firstChild.style.width = Math.round((item.share || 0) * 100) + '%';
      item.meta.textContent = item.state === 'failed' ? item.error
        : item.state === 'uploading' ? (item.share < 1 ? Math.round(item.share * 100) + ' % of ' + fileSize(item.size) : 'Reading it …')
          : item.state === 'preparing' ? 'Converting it …'
            : item.state === 'queued' ? 'Waiting …'
              : fileMeta(item.name, item.size) + (item.file && item.file.note ? '. ' + item.file.note : '');
    }

    function fail(item, reason, again) {
      item.state = 'failed';
      item.error = reason;
      item.again = !!again;
      item.xhr = null;
      draw(item);
      changed(item.name + ': ' + reason);
      next();
    }

    function upload(item) {
      item.state = 'uploading';
      item.share = 0;
      draw(item);
      var xhr = item.xhr = new XMLHttpRequest();
      xhr.open('POST', '/chat/api/files');
      xhr.setRequestHeader('RequestVerificationToken', antiforgery());
      xhr.setRequestHeader('Accept', 'application/json');
      xhr.upload.addEventListener('progress', function (e) { if (e.lengthComputable && item.state === 'uploading') { item.share = e.loaded / e.total; draw(item); } });
      xhr.addEventListener('load', function () {
        var answer = {};
        try { answer = JSON.parse(xhr.responseText); } catch (err) { /* a page instead of an answer */ }
        if (xhr.status === 200 && answer.files && answer.files.length) {
          item.xhr = null;
          item.file = answer.files[0];
          item.name = item.file.name;
          item.size = item.file.size;
          item.picture = item.file.kind === 'image';
          item.state = 'done';
          item.blob = null;
          // The server knows what it is: the thumbnail of a picture the browser did not show, else the icon of the kind.
          if (!item.preview && item.picture) { item.preview = item.file.thumb; }
          if (!item.preview) { item.face.replaceChildren(fileIcon(item.name, item.file.kind)); }
          draw(item);
          changed();
          next();
          return;
        }
        var refused = answer.refused && answer.refused[0];
        if (refused) { fail(item, refused.reason); return; }
        fail(item, answer.error || (xhr.status === 401 ? 'You are signed out. Sign in again.' : xhr.status === 413 ? 'The file is too large.'
          : xhr.status === 429 ? 'Too many uploads. Try again in a minute.' : 'The upload failed (' + xhr.status + ').'), xhr.status !== 413 && xhr.status !== 401);
      });
      xhr.addEventListener('error', function () { fail(item, 'The connection broke off.', true); });
      var form = new FormData();
      form.append('files', item.blob, item.name);
      xhr.send(form);
    }

    function next() {
      of('queued').slice(0, Math.max(0, AT_ONCE - of('uploading').length - of('preparing').length)).forEach(function (item) {
        if (!foreignPicture(item.blob)) { upload(item); return; }
        item.state = 'preparing';
        draw(item);
        toJpeg(item.blob).then(function (jpeg) {
          if (items.indexOf(item) < 0) { return; }
          item.blob = jpeg;
          item.name = jpeg.name;
          item.size = jpeg.size;
          item.chip.querySelector('.ai-file__name').textContent = item.name;
          preview(item);
          upload(item);
        }, function () {
          if (items.indexOf(item) >= 0) { fail(item, 'This browser cannot open ' + extensionOf(item.name).toUpperCase() + ' pictures. Save it as JPEG.'); }
        });
      });
    }

    function preview(item) {
      if (/^image\/(png|jpeg|gif|webp|bmp)$/.test(item.blob.type)) { item.preview = URL.createObjectURL(item.blob); }
    }

    function drop(item) {
      if (item.preview) { URL.revokeObjectURL(item.preview); }
      if (item.xhr) { item.xhr.abort(); }
      item.chip.remove();
    }

    // Taken back by the person: also on the server (what is never sent, it deletes by itself a day later).
    function remove(item, focus) {
      var at = items.indexOf(item);
      if (at < 0) { return; }
      items.splice(at, 1);
      drop(item);
      if (item.file) { post('/chat/api/files/delete', { id: item.file.id }).catch(function () { /* the cleanup takes it */ }); }
      host.hidden = items.length === 0;
      changed('', true);
      next();
      if (focus && items.length) { items[Math.min(at, items.length - 1)].off.focus(); }
    }

    return {
      get items() { return items; },
      get running() { return of('queued').length + of('preparing').length + of('uploading').length; },
      get failed() { return of('failed').length; },
      get pictures() { return items.some(function (i) { return i.picture && i.state !== 'failed'; }); },
      get scans() { return items.some(function (i) { return i.file && i.file.scan; }); },
      /* Takes files; returns how many there was no room for. */
      add: function (picked) {
        var room = Math.max(0, MAX_FILES - items.length);
        picked.slice(0, room).forEach(function (file) {
          var item = { name: file.name || 'file', size: file.size, blob: file, state: 'queued', share: 0, picture: /^image\/(?!svg)/.test(file.type) || foreignPicture(file) };
          items.push(item);
          if (!foreignPicture(file)) { preview(item); }
          draw(item);
          host.appendChild(item.chip);
          if (file.size > MAX_BYTES && !foreignPicture(file)) { fail(item, 'Larger than ' + fileSize(MAX_BYTES) + '.'); }
        });
        host.hidden = items.length === 0;
        host.scrollLeft = host.scrollWidth;
        host.scrollTop = host.scrollHeight;
        changed();
        next();
        return Math.max(0, picked.length - room);
      },
      /* The files go with a question: the chips leave the composer. */
      take: function () {
        var taken = items;
        items = [];
        taken.forEach(function (i) { i.chip.remove(); });
        host.hidden = true;
        return taken;
      },
      /* The server did not take the question: they are back, before what was attached since. */
      restore: function (taken) {
        taken.slice().reverse().forEach(function (i) { items.unshift(i); host.insertBefore(i.chip, host.firstChild); });
        host.hidden = items.length === 0;
      },
      sent: function (taken) { taken.forEach(function (i) { if (i.preview) { URL.revokeObjectURL(i.preview); i.preview = null; } }); }
    };
  }

  // ------------------------------------------------------------------ the list of past chats: grouped by day in the browser's time, searched, renamed, pinned, deleted

  // The group of a chat: Pinned, Today, Yesterday, Previous 7 days, Previous 30 days, then its month ("October 2026").
  function groupOf(item, now) {
    if (item.getAttribute('data-pinned') === 'true') { return 'Pinned'; }
    var when = new Date(item.getAttribute('data-when'));
    if (isNaN(when)) { return 'Older'; }
    var day = function (d) { return new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime(); };
    var days = Math.round((day(now) - day(when)) / 86400000);
    if (days <= 0) { return 'Today'; }
    if (days === 1) { return 'Yesterday'; }
    if (days < 7) { return 'Previous 7 days'; }
    if (days < 30) { return 'Previous 30 days'; }
    return when.toLocaleDateString('en', { month: 'long', year: 'numeric' });
  }

  function chatList(root, onDeleted, chat) {
    // The open conversation is the chat's (data-conversation), the list may be outside it (the menu of the shell).
    var open = chat || root;
    var items = root.querySelector('[data-chat-items]');
    var search = root.querySelector('[data-chat-search]');
    var none = root.querySelector('[data-chat-none]');
    var menu = document.getElementById('chat-item-menu');
    var target = null;
    if (!items) { return null; }

    // The chats in their order (pinned first, then the newest), wherever regroup() put them.
    function all() { return $$('li[data-conv]', items); }

    // The groups: per group (Pinned, Today, …) a heading over a list of its own, so a screen reader can jump from group to group; a group whose chats the search
    // hides is hidden with them. Built again each time from the order of the chats: order, when a chat moves; else as they are. The focus stays where it was.
    var groups = 0;
    function regroup(order) {
      var list = order || all();
      var focused = items.contains(document.activeElement) ? document.activeElement : null;
      var query = search ? search.value.trim().toLowerCase() : '';
      var now = new Date();
      var old = $$('.ai-chatnav__section', items);
      var made = [];
      var shown = 0;
      list.forEach(function (item) {
        var title = item.querySelector('.ai-conv__title').textContent.toLowerCase();
        var visible = !query || title.indexOf(query) >= 0;
        item.hidden = !visible;
        var group = groupOf(item, now);
        var current = made[made.length - 1];
        if (!current || current.group !== group) {
          var section = el('li', 'ai-chatnav__section');
          var head = el('h2', 'mat-nav__group', group);
          head.id = 'chat-group-' + (++groups);
          var sub = el('ul', 'mat-nav__list');
          sub.setAttribute('aria-labelledby', head.id);
          section.appendChild(head);
          section.appendChild(sub);
          items.appendChild(section);
          current = { group: group, section: section, sub: sub, shown: 0 };
          made.push(current);
        }
        current.sub.appendChild(item);
        if (visible) { current.shown++; shown++; }
      });
      old.forEach(function (s) { s.remove(); });
      made.forEach(function (g) { g.section.hidden = g.shown === 0; });
      if (none) { none.hidden = !query || shown > 0; }
      if (focused && items.contains(focused) && document.activeElement !== focused) { focused.focus({ preventScroll: true }); }
    }

    // A chat moves to the top of the ones that are not pinned (a new chat, a new message); a pinned one stays where it is.
    function toTop(item) {
      item.setAttribute('data-when', new Date().toISOString());
      var order = all().filter(function (i) { return i !== item; });
      if (item.getAttribute('data-pinned') === 'true' && item.parentNode) {
        regroup();
        return;
      }
      var at = order.filter(function (i) { return i.getAttribute('data-pinned') === 'true'; }).length;
      order.splice(at, 0, item);
      regroup(order);
    }

    function add(id, title) {
      var first = root.querySelector('[data-chat-first]');
      if (first) { first.remove(); }
      all().forEach(function (i) { var a = i.querySelector('a'); if (a) { a.classList.remove('is-active'); a.removeAttribute('aria-current'); } });
      var item = el('li', 'ai-conv');
      item.setAttribute('data-conv', String(id));
      var link = el('a', 'mat-nav__item is-active');
      link.href = '/Chat?c=' + id;
      link.setAttribute('aria-current', 'page');
      link.appendChild(el('span', 'ai-conv__title', title || 'New chat'));
      item.appendChild(link);
      var more = iconButton('more-horizontal', 'More for ' + (title || 'New chat'));
      more.className += ' ai-conv__more';
      more.setAttribute('data-chat-more', '');
      more.setAttribute('data-menu-toggle', 'chat-item-menu');
      more.setAttribute('aria-haspopup', 'menu');
      more.setAttribute('aria-expanded', 'false');
      item.appendChild(more);
      toTop(item);
      return item;
    }

    function find(id) { return items.querySelector('li[data-conv="' + id + '"]'); }

    // The pinned chats keep the order they were pinned in: a new pin goes after the others; unpinned, a chat goes back among the others by its time.
    function pin(item, pinned) {
      var order = all().filter(function (i) { return i !== item; });
      if (pinned) {
        item.setAttribute('data-pinned', 'true');
        order.splice(order.filter(function (i) { return i.getAttribute('data-pinned') === 'true'; }).length, 0, item);
      } else {
        item.removeAttribute('data-pinned');
        var when = item.getAttribute('data-when');
        var later = order.findIndex(function (i) { return i.getAttribute('data-pinned') !== 'true' && i.getAttribute('data-when') < when; });
        order.splice(later < 0 ? order.length : later, 0, item);
      }
      regroup(order);
    }

    function titleOf(item) { return item.querySelector('.ai-conv__title').textContent; }

    function setTitle(item, title) {
      item.querySelector('.ai-conv__title').textContent = title;
      var more = item.querySelector('[data-chat-more]');
      if (more) { more.setAttribute('aria-label', 'More for ' + title); }
    }

    items.addEventListener('click', function (e) {
      var more = e.target.closest('[data-chat-more]');
      if (!more) { return; }
      target = more.closest('li[data-conv]');
      var label = menu && menu.querySelector('[data-chat-pin-label]');
      if (label) { label.textContent = target.getAttribute('data-pinned') === 'true' ? 'Unpin' : 'Pin'; }
    });

    if (menu) {
      menu.addEventListener('click', function (e) {
        var action = e.target.closest('[data-chat-action]');
        if (!action || !target) { return; }
        var item = target;
        var id = Number(item.getAttribute('data-conv'));
        var kind = action.getAttribute('data-chat-action');
        if (kind === 'rename') {
          window.MatUi.prompt('Title', { title: 'Rename the chat', value: titleOf(item), ok: 'Save' }).then(function (value) {
            if (value == null || !value.trim()) { return; }
            post('/chat/api/rename', { conversationId: id, title: value.trim() }).then(function (d) {
              setTitle(item, d.title);
              if (open.getAttribute('data-conversation') === String(id)) {
                var head = document.getElementById('chat-title');
                if (head) { head.textContent = d.title; }
                document.title = d.title + ' · AI Chat';
              }
              regroup();
            }).catch(function (err) { say(err.message, 'danger'); });
          });
        } else if (kind === 'pin') {
          var pinned = item.getAttribute('data-pinned') !== 'true';
          post('/chat/api/pin', { conversationId: id, pinned: pinned }).then(function () {
            pin(item, pinned);
            say(pinned ? 'Pinned to the top.' : 'Unpinned.');
          }).catch(function (err) { say(err.message, 'danger'); });
        } else if (kind === 'delete') {
          window.MatUi.confirm('Delete "' + titleOf(item) + '"? It is gone for good.', { title: 'Delete the chat', ok: 'Delete', danger: true }).then(function (ok) {
            if (!ok) { return; }
            post('/chat/api/delete', { conversationId: id }).then(function () {
              var current = open.getAttribute('data-conversation') === String(id);
              item.remove();
              regroup();
              if (current) { onDeleted(); } else { say('Chat deleted.'); }
            }).catch(function (err) { say(err.message, 'danger'); });
          });
        }
      });
    }

    if (search) {
      search.addEventListener('input', function () { regroup(); });
      search.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && search.value) { e.preventDefault(); e.stopPropagation(); search.value = ''; regroup(); }
        if (e.key === 'Enter') {
          e.preventDefault();
          var first = all().filter(function (i) { return !i.hidden; })[0];
          if (first) { first.querySelector('a').click(); }
        }
      });
    }

    regroup();
    return { add: add, find: find, toTop: toTop, regroup: regroup };
  }

  // ------------------------------------------------------------------ AI Chat: the chat of a signed-in person

  $$('[data-chat]').forEach(function (root) {
    var log = root.querySelector('.ai-chat__inner');
    var scroller = root.querySelector('[data-chat-log]');
    var form = root.querySelector('form[data-composer]');
    var box = form.querySelector('.ai-composer__box');
    var textarea = form.querySelector('textarea');
    var send = form.querySelector('[data-send]');
    var stop = form.querySelector('[data-stop]');
    var model = root.querySelector('[data-model]');
    var agentPick = root.querySelector('[data-agent]');
    var attach = form.querySelector('[data-attach]');
    var fileInput = form.querySelector('input[type=file]');
    var note = form.querySelector('[data-composer-note]');
    var dropZone = root.querySelector('[data-chat-drop]');
    var title = document.getElementById('chat-title');
    var empty = root.querySelector('[data-chat-empty]');
    var status = root.querySelector('[data-chat-status]');
    var jump = root.querySelector('[data-chat-jump]');
    var conversationId = root.getAttribute('data-conversation') || null;
    var agentConversation = root.getAttribute('data-agent-conversation') === 'true';
    var admin = root.getAttribute('data-admin') === 'true';
    var touch = window.matchMedia('(pointer: coarse)').matches;
    var controller = null;
    var waiting = false; // Send was pressed while files were still on their way
    var said = '';       // what the line above the composer's buttons says until the next change
    var files = attachments(form.querySelector('[data-attached]'), filesChanged);
    // The chats are the menu "Chat" of the switcher (_ChatNav), outside the conversation.
    var list = chatList(document.getElementById('chat-nav') || root, function () { location.href = '/Chat'; }, root);
    var fit = autoGrow(textarea);

    // ---- scrolling: the conversation follows a streaming answer while the person is at its end; scrolled up, it stays and "Jump to latest" appears

    // Only the person going up stops the following (the wheel, a key, the scroll bar: the position goes back); a growing answer never does, even when a scroll
    // event arrives after the answer grew again. Back at the end, it follows again.
    var stick = true;
    var lastTop = 0;
    function atEnd() { return scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight < 40; }
    function showJump() { jump.hidden = atEnd(); }
    function follow() { if (stick) { scroller.scrollTop = scroller.scrollHeight; lastTop = scroller.scrollTop; } showJump(); }
    function toEnd() { stick = true; follow(); }
    scroller.addEventListener('scroll', function () {
      var top = scroller.scrollTop;
      if (atEnd()) { stick = true; } else if (top < lastTop - 1) { stick = false; }
      lastTop = top;
      showJump();
    }, { passive: true });
    scroller.addEventListener('wheel', function (e) { if (e.deltaY < 0) { stick = false; } }, { passive: true });
    // The conversation grows (log) or its view shrinks (the keyboard of a phone, a growing composer: scroller): both keep the end in view while following.
    if (window.ResizeObserver) { var watch = new ResizeObserver(follow); watch.observe(log); watch.observe(scroller); }
    jump.addEventListener('click', function () { toEnd(); textarea.focus({ preventScroll: true }); });

    function busy(on) {
      send.hidden = on;
      stop.hidden = !on;
      status.textContent = on ? 'Answering …' : '';
      refreshTools();
    }

    function chosenAgent() { return agentPick && agentPick.value ? Number(agentPick.value) : null; }

    // ---- the files: attached with the paperclip, dropped anywhere on the page or pasted; the line under them says what keeps them from being sent

    // Who answers: whether it takes files at all (an agent may not) and whether it sees pictures.
    function answerer() {
      if (agentConversation) {
        return { agent: root.getAttribute('data-agent-name') || 'The agent', files: root.getAttribute('data-agent-files') !== 'false', sees: root.getAttribute('data-agent-vision') === 'true' };
      }
      var pick = chosenAgent() ? agentPick : model;
      var option = pick && pick.options[pick.selectedIndex];
      return {
        agent: chosenAgent() ? option.textContent : null, model: option && !chosenAgent() ? option.value : '',
        files: !chosenAgent() || option.getAttribute('data-files') !== 'false', sees: !!option && option.getAttribute('data-vision') === 'true'
      };
    }

    // What stands in the way of the files of the composer: { text, choices: the models that see }, or null.
    function obstacle() {
      if (!files.items.length) { return null; }
      var who = answerer();
      if (!who.files) { return { text: who.agent + ' takes no files. Remove them to send.' }; }
      if (files.pictures && !who.sees) {
        if (who.agent) { return { text: who.agent + ' does not see pictures. Remove them to send.' }; }
        var seeing = $$('option[data-vision="true"]', model).map(function (o) { return o.value; });
        return seeing.length ? { text: who.model + ' does not see pictures. Use:', choices: seeing.slice(0, 3) } : { text: who.model + ' does not see pictures. Remove them to send.' };
      }
      // A scan may go to an agent that does not see (it passes files on), and where no model sees it is the person's choice.
      if (files.scans && !who.sees && !who.agent) {
        var readers = $$('option[data-vision="true"]', model).map(function (o) { return o.value; });
        if (readers.length) { return { text: who.model + ' cannot read a scan. Use:', choices: readers.slice(0, 3) }; }
      }
      return null;
    }

    function drawNote() {
      var stops = obstacle();
      while (note.firstChild) { note.removeChild(note.firstChild); }
      note.hidden = !said && !stops;
      if (note.hidden) { return; }
      note.appendChild(icon(waiting ? 'clock' : 'alert'));
      note.appendChild(el('span', null, said || stops.text));
      if (said || !stops.choices) { return; }
      stops.choices.forEach(function (name) {
        var use = el('button', 'mat-btn mat-btn--secondary mat-btn--sm', name);
        use.type = 'button';
        use.addEventListener('click', function () { model.value = name; tell(''); textarea.focus(); });
        note.appendChild(use);
      });
    }

    // Says something at the files, for the eye and for a screen reader; '' takes it away.
    function tell(text) {
      said = text;
      drawNote();
      if (text) { status.textContent = text; }
    }

    function hold(on) {
      waiting = on;
      send.hidden = on || !!controller;
      stop.hidden = !on && !controller;
    }

    // A file was added, removed, arrived or failed (with what went wrong). What was said stays until the person does something about it.
    function filesChanged(wrong, acted) {
      if (acted) { said = ''; }
      if (wrong) { status.textContent = wrong; }
      if (waiting && !files.items.length && !textarea.value.trim()) { hold(false); }
      if (waiting && files.failed) { hold(false); tell('Not sent: a file did not arrive.'); return; }
      if (waiting && !files.running) { hold(false); said = ''; drawNote(); form.requestSubmit(); return; }
      if (waiting) { said = 'Sends as soon as the files have arrived.'; }
      drawNote();
    }

    function updateAttach() {
      said = waiting ? said : '';
      attach.hidden = textarea.disabled || !answerer().files;
      drawNote();
    }

    function addFiles(picked) {
      picked = Array.prototype.slice.call(picked || []);
      if (!picked.length) { return; }
      if (textarea.disabled) { return; }
      said = '';
      var who = answerer();
      if (!who.files) { tell(who.agent + ' takes no files.'); return; }
      var left = files.add(picked);
      if (left) { tell('At most ' + MAX_FILES + ' files with one question: ' + left + (left === 1 ? ' was' : ' were') + ' left out.'); }
    }

    // ---- the tools of the messages: copy each, Answer again on the last answer, Edit on the last question (not with an agent: its tools may have changed things)

    function bar(m) {
      var tools = m.querySelector(':scope > .ai-msg__tools');
      if (!tools) {
        tools = el('div', 'ai-msg__tools');
        var copy = iconButton('copy', m.classList.contains('ai-msg--user') ? 'Copy the question' : 'Copy the answer');
        copy.addEventListener('click', function () { copyText(m._raw || '', copy); });
        tools.appendChild(copy);
        m.appendChild(tools);
      }
      return tools;
    }

    function refreshTools() {
      $$('[data-regenerate], [data-edit]', log).forEach(function (b) { b.remove(); });
      $$('.ai-msg', log).forEach(function (m) {
        if (m.querySelector('.ai-edit') || m.classList.contains('is-streaming')) { return; }
        if (m._raw == null) { var md = m.querySelector('[data-markdown]'); var b = m.querySelector('.ai-msg__body'); m._raw = md ? md._raw : (b ? b.textContent : ''); }
        if (m._raw) { bar(m); }
        m.removeAttribute('data-question');
      });
      var questions = $$('.ai-msg--user', log);
      var question = questions[questions.length - 1];
      if (question) { question.setAttribute('data-question', 'last'); }
      if (agentConversation || controller) { return; }
      var lastAnswer = log.lastElementChild;
      if (lastAnswer && lastAnswer.classList.contains('ai-msg--assistant') && lastAnswer._raw) {
        var again = iconButton('refresh', 'Answer again');
        again.setAttribute('data-regenerate', '');
        again.addEventListener('click', function () { regenerate(lastAnswer); });
        bar(lastAnswer).appendChild(again);
      }
      if (question && conversationId && !question.querySelector('.ai-edit')) {
        var edit = iconButton('edit', 'Edit the question');
        edit.setAttribute('data-edit', '');
        edit.addEventListener('click', function () { editQuestion(question); });
        bar(question).appendChild(edit);
      }
    }

    // A new chat: its address, its title, its row at the top of the list at the side.
    function started(ev) {
      conversationId = String(ev.conversationId);
      root.setAttribute('data-conversation', conversationId);
      history.replaceState(null, '', '/Chat?c=' + conversationId);
      if (title && ev.title) { title.textContent = ev.title; }
      if (ev.title) { document.title = ev.title + ' · AI Chat'; }
      if (list) { list.add(conversationId, ev.title); }
    }

    function moved() {
      if (list && conversationId) {
        var item = list.find(conversationId);
        if (item) { list.toTop(item); }
      }
    }

    // hooks: started() when the server took the question (its start event), refused(text) when it did not begin (edit, answer again), rejected(text) when the server
    // said no or was not reached (a new question: it goes back into the composer); without them that is drawn in the answer. The live region says how it ended: complete, stopped, or the error.
    function stream(url, payload, answer, hooks) {
      controller = new AbortController();
      busy(true);
      answer.classList.add('is-streaming');
      var body = answer.querySelector('.ai-msg__body');
      body.classList.add('ai-typing');
      var text = '';
      var frame = 0;
      var begun = false;
      var refused = false;
      var reached = false;
      var outcome = '';
      function draw() { frame = 0; markdown(text, body); answer._raw = text; follow(); }
      function fail(messageText, answered) {
        outcome = messageText;
        var back = !begun && hooks && (hooks.refused || (answered && hooks.rejected));
        if (back) {
          refused = true;
          answer.remove();
          back(messageText);
          return;
        }
        answer.classList.add('is-error');
        if (!text) { body.textContent = messageText; } else { answer.appendChild(el('div', 'ai-msg__note ai-msg__note--error', messageText)); }
      }
      return fetch(url, {
        method: 'POST', credentials: 'same-origin', signal: controller.signal,
        headers: { 'Content-Type': 'application/json', 'Accept': 'text/event-stream', 'RequestVerificationToken': antiforgery() },
        body: JSON.stringify(payload)
      }).then(function (response) {
        reached = true;
        if (!response.ok) {
          return response.json().catch(function () { return {}; }).then(function (d) { fail(d.error || ('The request failed (' + response.status + ').'), true); });
        }
        return readEvents(response, function (ev) {
          if (ev.type === 'start') {
            begun = true;
            if (hooks && hooks.started) { hooks.started(); }
            if (ev.cut) { answer.insertBefore(el('div', 'ai-msg__note', ev.cut), body); }
            if (!conversationId) { started(ev); } else { moved(); }
          } else if (ev.type === 'delta') {
            text += ev.text;
            if (!frame) { frame = requestAnimationFrame(draw); }
          } else if (ev.type === 'error') {
            draw();
            fail(ev.message);
          } else if (ev.type === 'done') {
            draw();
          }
        });
      }).catch(function (err) {
        if (err && err.name === 'AbortError') {
          if (!begun && hooks && hooks.refused) {
            fail('Stopped before the server answered: nothing was changed.');
          } else {
            outcome = 'Stopped.';
            answer.appendChild(el('div', 'ai-msg__note', 'Stopped.'));
          }
        } else {
          fail(reached ? 'The connection broke off. Try again.' : 'No connection to MatAi. Send it again.', !reached);
        }
      }).then(function () {
        if (frame) { cancelAnimationFrame(frame); draw(); }
        body.classList.remove('ai-typing');
        answer.classList.remove('is-streaming');
        if (!text) { answer._raw = ''; }
        controller = null;
        busy(false);
        // A refused edit says why where the person is (role=alert in the field); everything else is said here.
        status.textContent = refused && hooks.refused ? '' : (outcome || (text ? 'The answer is complete.' : ''));
        follow();
        if (!touch && !refused) { textarea.focus({ preventScroll: true }); }
      });
    }

    // ---- an agent: its turn as events (text, tool, approval, notice), the tool calls drawn like Pages/Chat/_ToolRun and _Approval

    function pill(run) {
      return el('span', 'mat-pill ' + (run.tone || 'mat-pill--plain') + ' ai-tool__state', run.label || run.status);
    }

    function drawRun(run) {
      var card = el('details', 'ai-tool');
      card.setAttribute('data-run', String(run.id));
      var head = el('summary', 'ai-tool__head');
      head.appendChild(icon(run.icon || 'wrench'));
      head.appendChild(el('span', 'ai-tool__name mat-mono', run.tool));
      if (run.credential) { head.appendChild(el('span', 'ai-tool__where mat-mono', run.credential)); }
      head.appendChild(el('span', 'ai-tool__input mat-mono', run.input || ''));
      head.appendChild(pill(run));
      card.appendChild(head);
      var body = el('div', 'ai-tool__body');
      if (run.target) { body.appendChild(el('div', 'mat-hint mat-mono', run.target)); }
      if (run.reason) { body.appendChild(el('div', 'mat-hint', run.reason)); }
      if (run.output) { body.appendChild(el('pre', 'ai-output mat-mono', run.output)); }
      if (run.truncated) { body.appendChild(el('div', 'mat-hint', 'Cut at the agent\'s limit.')); }
      if (admin) {
        var link = el('a', 'mat-hint', 'In the tool log');
        link.href = '/Agents/Run?id=' + run.id;
        body.appendChild(link);
      }
      card.appendChild(body);
      return card;
    }

    function drawApproval(run, agent) {
      var card = el('section', 'ai-approval');
      card.setAttribute('data-run', String(run.id));
      card.setAttribute('aria-labelledby', 'approval-' + run.id);
      var head = el('div', 'ai-approval__head');
      head.appendChild(icon('shield'));
      var heading = el('h2', 'ai-approval__title', (agent || 'The agent') + ' wants to use ' + run.tool + (run.credential ? ' on ' + run.credential : ''));
      heading.id = 'approval-' + run.id;
      head.appendChild(heading);
      card.appendChild(head);
      card.appendChild(el('pre', 'ai-output mat-mono', run.input || ''));
      if (run.target) { card.appendChild(el('div', 'mat-hint mat-mono', run.target)); }
      if (run.reason) { card.appendChild(el('p', 'mat-hint', run.reason)); }
      var row = el('div', 'mat-btn-row mat-btn-row--plain');
      [['approve', 'mat-btn--primary', 'check', 'Approve and run'], ['deny', 'mat-btn--secondary', 'x', 'Deny']].forEach(function (b) {
        var button = el('button', 'mat-btn ' + b[1]);
        button.type = 'button';
        button.setAttribute('data-decide', b[0]);
        button.setAttribute('data-run', String(run.id));
        button.appendChild(icon(b[2]));
        button.appendChild(el('span', null, b[3]));
        row.appendChild(button);
      });
      card.appendChild(row);
      return card;
    }

    // The files a call brought or made stand below its card, not inside it: they are seen while it is closed.
    function runFiles(run) {
      var old = log.querySelector('[data-files-of="' + run.id + '"]');
      if (old) { old.remove(); }
      if (!run.files || !run.files.length) { return; }
      var cards = drawFileCards(run.files);
      cards.setAttribute('data-files-of', String(run.id));
      log.querySelector('[data-run="' + run.id + '"]:not(button)').after(cards);
      follow();
    }

    // rejected(text): the server did not take the question (without it, that is a line of the conversation).
    function agentStream(url, payload, rejected) {
      controller = new AbortController();
      busy(true);
      var agent = null;
      var thinking = el('div', 'ai-msg__note ai-typing', 'The agent is working …');
      log.appendChild(thinking);
      // At once, not with the next frame: the question before it just lost a little height, and the view that moved back with it would look like the person going up.
      follow();
      function place(node) { log.insertBefore(node, thinking); follow(); }
      function swap(run, node) {
        var old = log.querySelector('[data-run="' + run.id + '"]:not(button)');
        if (old) { old.replaceWith(node); } else { place(node); }
      }
      var failed = '';
      var reached = false;
      function note(text, error) {
        if (error) { failed = text; }
        place(el('div', 'ai-msg__note' + (error ? ' ai-msg__note--error' : ''), text));
      }
      return fetch(url, {
        method: 'POST', credentials: 'same-origin', signal: controller.signal,
        headers: { 'Content-Type': 'application/json', 'Accept': 'text/event-stream', 'RequestVerificationToken': antiforgery() },
        body: JSON.stringify(payload)
      }).then(function (response) {
        reached = true;
        if (!response.ok) {
          return response.json().catch(function () { return {}; }).then(function (d) {
            var reason = d.error || ('The request failed (' + response.status + ').');
            if (rejected) { failed = reason; rejected(reason); } else { note(reason, true); }
          });
        }
        return readEvents(response, function (ev) {
          if (ev.type === 'start') {
            agent = ev.agent || agent;
            if (!conversationId && ev.conversationId) { started(ev); } else { moved(); }
            if (!agentConversation) {
              // The page asks about the open conversation's agent from now on.
              var who = answerer();
              root.setAttribute('data-agent-name', agent || who.agent || 'The agent');
              root.setAttribute('data-agent-files', String(who.files));
              root.setAttribute('data-agent-vision', String(who.sees));
              agentConversation = true;
              root.setAttribute('data-agent-conversation', 'true');
              if (agentPick) { agentPick.disabled = true; }
            }
          } else if (ev.type === 'text') {
            place(message(log, 'assistant', ev.text, agent || 'Agent'));
          } else if (ev.type === 'tool') {
            swap(ev.run, drawRun(ev.run));
            runFiles(ev.run);
          } else if (ev.type === 'approval') {
            swap(ev.run, drawApproval(ev.run, agent));
          } else if (ev.type === 'notice') {
            note(ev.text, false);
          } else if (ev.type === 'error') {
            note(ev.message, true);
          }
        });
      }).catch(function (err) {
        var stopped = !!(err && err.name === 'AbortError');
        if (!stopped && !reached && rejected) {
          failed = 'No connection to MatAi. Send it again.';
          rejected(failed);
          return;
        }
        note(stopped ? 'Stopped. What ran is in the log.' : 'The connection broke off. Look at the conversation again.', !stopped);
        if (stopped) { failed = 'Stopped. What ran is in the log.'; }
      }).then(function () {
        thinking.remove();
        controller = null;
        busy(false);
        follow();
        var waiting = log.querySelector('.ai-approval [data-decide="approve"]');
        // The live region says how the turn ended: the error or Stop, a step that waits for the person, or done.
        status.textContent = failed || (waiting ? 'The agent waits for your approval.' : 'The agent is done.');
        if (waiting) { waiting.focus(); } else if (!touch) { textarea.focus({ preventScroll: true }); }
      });
    }

    log.addEventListener('click', function (e) {
      var button = e.target.closest('[data-decide]');
      if (!button || controller) { return; }
      var card = button.closest('.ai-approval');
      $$('[data-decide]', card).forEach(function (b) { b.disabled = true; });
      agentStream('/chat/api/decide', { runId: Number(button.getAttribute('data-run')), approve: button.getAttribute('data-decide') === 'approve' });
    });

    function modelName() { return model ? model.value : null; }

    function regenerate(answerBox) {
      if (!conversationId || controller) { return; }
      answerBox.remove();
      toEnd();
      // Refused (a picture and a model that does not see, a limit), the answer stays: nothing changed on the server.
      stream('/chat/api/regenerate', { conversationId: Number(conversationId), model: modelName() }, message(log, 'assistant', '', modelName() || 'Answer'), {
        refused: function (reason) { log.appendChild(answerBox); say(reason, 'danger'); }
      });
    }

    // Edit and resend: the last question becomes a field in its place; Send asks it instead (the answer and what came after it go), Cancel puts it back.
    function editQuestion(question) {
      if (controller || question.querySelector('.ai-edit')) { return; }
      var parts = $$(':scope > *', question);
      parts.forEach(function (p) { p.hidden = true; });
      var editor = el('form', 'ai-edit');
      var field = el('textarea', 'mat-textarea');
      field.value = question._raw || '';
      field.setAttribute('aria-label', 'The question');
      field.maxLength = 32000;
      var row = el('div', 'mat-btn-row mat-btn-row--plain');
      var cancel = el('button', 'mat-btn mat-btn--secondary mat-btn--sm', 'Cancel');
      cancel.type = 'button';
      var resend = el('button', 'mat-btn mat-btn--primary mat-btn--sm', 'Send');
      resend.type = 'submit';
      row.appendChild(cancel);
      row.appendChild(resend);
      editor.appendChild(field);
      editor.appendChild(row);
      question.appendChild(editor);
      field.focus();
      field.setSelectionRange(field.value.length, field.value.length);
      function close() { editor.remove(); parts.forEach(function (p) { p.hidden = false; }); refreshTools(); }
      cancel.addEventListener('click', close);
      field.addEventListener('keydown', function (e) {
        if (e.key === 'Escape') { e.preventDefault(); close(); }
        if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && !touch) { e.preventDefault(); editor.requestSubmit(); }
      });
      editor.addEventListener('submit', function (e) {
        e.preventDefault();
        var content = field.value.trim();
        var hasFiles = !!question.querySelector('.ai-files, .ai-msg__images'); // they stay with the question
        if ((!content && !hasFiles) || controller) { return; }
        // Nothing changes on the screen until the server took the change: a refusal (a model that reads no images, a model of another role, too long, an old
        // page) leaves the conversation as it is on the server, and the field stays open with the reason.
        var before = editor.querySelector('.ai-msg__note--error');
        if (before) { before.remove(); }
        $$('textarea, button', editor).forEach(function (c) { c.disabled = true; });
        var answer = message(log, 'assistant', '', modelName() || 'Answer');
        answer.hidden = true;
        stream('/chat/api/edit', { conversationId: Number(conversationId), model: modelName(), content: content }, answer, {
          started: function () {
            while (question.nextSibling && question.nextSibling !== answer) { question.parentNode.removeChild(question.nextSibling); }
            editor.remove();
            parts.forEach(function (p) { p.hidden = false; });
            var body = question.querySelector(':scope > .ai-msg__body');
            if (!body) { body = el('div', 'ai-msg__body'); question.insertBefore(body, question.querySelector(':scope > .ai-msg__tools')); }
            body.textContent = content;
            body.hidden = !content;
            question._raw = content;
            answer.hidden = false;
            toEnd();
          },
          refused: function (reason) {
            $$('textarea, button', editor).forEach(function (c) { c.disabled = false; });
            var why = el('p', 'ai-msg__note ai-msg__note--error', reason);
            why.setAttribute('role', 'alert');
            editor.insertBefore(why, editor.lastChild);
            field.focus();
          }
        });
      });
      refreshTools();
    }

    form.addEventListener('submit', function (e) {
      e.preventDefault();
      var content = textarea.value.trim();
      var agentId = agentConversation ? null : chosenAgent();
      if ((!content && !files.items.length) || controller || waiting || (!model && !agentConversation && !agentId)) { return; }
      if (obstacle()) {
        tell('');
        status.textContent = note.textContent;
        var choice = note.querySelector('button');
        if (choice) { choice.focus(); }
        return;
      }
      if (files.failed) { tell('Remove the file that did not arrive, or try it again.'); return; }
      if (files.running) { hold(true); tell('Sends as soon as the files have arrived.'); return; }
      tell('');
      if (empty) { empty.remove(); }
      var question = message(log, 'user', content, null);
      var taken = files.take();
      if (taken.length) { question.insertBefore(drawFileCards(taken.map(function (i) { return i.file; }).sort(function (a, b) { return a.id - b.id; })), question.firstChild); }
      if (!content) { question.querySelector('.ai-msg__body').hidden = true; }
      var payload = { conversationId: conversationId ? Number(conversationId) : null, model: agentConversation || agentId ? null : modelName(), content: content, files: taken.map(function (i) { return i.file.id; }) };
      if (agentId) { payload.agentId = agentId; }
      textarea.value = '';
      fit();
      toEnd();
      // The server did not take it (a limit, a file that is gone, no connection): the question and its files are back in the composer with the reason, nothing is lost.
      var rejected = function (reason) {
        question.remove();
        if (empty && !log.querySelector('.ai-msg')) { log.insertBefore(empty, log.firstChild); }
        files.restore(taken);
        textarea.value = content + (textarea.value ? '\n' + textarea.value : '');
        fit();
        tell(reason);
      };
      var answered = agentConversation || agentId ? agentStream('/chat/api/send', payload, rejected)
        : stream('/chat/api/send', payload, message(log, 'assistant', '', modelName()), { rejected: rejected });
      answered.then(function () { if (question.parentNode) { files.sent(taken); } });
    });

    // Enter sends, Shift+Enter is a new line; on a touch screen Enter is a new line and the button sends.
    textarea.addEventListener('keydown', function (e) {
      if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && !touch) { e.preventDefault(); form.requestSubmit(); }
    });
    stop.addEventListener('click', function () {
      if (controller) { controller.abort(); } else if (waiting) { hold(false); tell(''); textarea.focus(); }
    });
    if (model) { model.addEventListener('change', updateAttach); }
    if (agentPick) {
      agentPick.addEventListener('change', function () {
        var agent = chosenAgent();
        if (model) { model.hidden = !!agent; }
        textarea.placeholder = agent ? 'Tell the agent what to do' : 'Ask anything';
        var starters = root.querySelector('[data-chat-starters]');
        if (starters) { starters.hidden = !!agent; }
        history.replaceState(null, '', agent ? '/Chat?agent=' + agent : '/Chat');
        updateAttach();
        textarea.focus();
      });
    }
    attach.addEventListener('click', function () { fileInput.click(); });
    fileInput.addEventListener('change', function () { addFiles(fileInput.files); fileInput.value = ''; if (!touch) { textarea.focus(); } });
    textarea.addEventListener('paste', function (e) {
      var data = e.clipboardData;
      // A table or a text copied in an office app comes with a picture of itself: the text is meant.
      if (!data || !data.files || !data.files.length || Array.prototype.indexOf.call(data.types || [], 'text/plain') >= 0) { return; }
      e.preventDefault();
      addFiles(data.files);
    });

    // Files may be dropped anywhere on the page: beside the composer the browser would open them and the chat would be gone.
    function draggedFiles(e) { return !!e.dataTransfer && Array.prototype.indexOf.call(e.dataTransfer.types || [], 'Files') >= 0; }
    document.addEventListener('dragover', function (e) {
      if (!draggedFiles(e)) { return; }
      e.preventDefault();
      var takes = !textarea.disabled && answerer().files;
      e.dataTransfer.dropEffect = takes ? 'copy' : 'none';
      dropZone.hidden = !takes;
    });
    document.addEventListener('dragleave', function (e) { if (!e.relatedTarget) { dropZone.hidden = true; } });
    document.addEventListener('drop', function (e) {
      if (!draggedFiles(e)) { return; }
      e.preventDefault();
      dropZone.hidden = true;
      var dropped = Array.prototype.slice.call(e.dataTransfer.files);
      var folders = Array.prototype.filter.call(e.dataTransfer.items || [], function (i) { return i.webkitGetAsEntry && (i.webkitGetAsEntry() || {}).isDirectory; })
        .map(function (i) { return i.webkitGetAsEntry().name; });
      addFiles(dropped.filter(function (f) { return folders.indexOf(f.name) < 0; }));
      if (folders.length) { tell('A folder cannot be attached, only its files.'); }
    });

    // The starters of an empty chat: a click writes the beginning of the question, the person finishes it.
    root.addEventListener('click', function (e) {
      var starter = e.target.closest('[data-starter]');
      if (!starter) { return; }
      textarea.value = starter.getAttribute('data-starter');
      fit();
      textarea.focus();
      textarea.setSelectionRange(textarea.value.length, textarea.value.length);
    });

    // A new chat from anywhere: Ctrl+Shift+O (as in ChatGPT).
    document.addEventListener('keydown', function (e) {
      if ((e.ctrlKey || e.metaKey) && e.shiftKey && (e.key === 'o' || e.key === 'O')) { e.preventDefault(); location.href = '/Chat'; }
    });

    updateAttach();
    refreshTools();
    toEnd();
    if (!touch && !textarea.disabled) { textarea.focus({ preventScroll: true }); }
  });

  // ------------------------------------------------------------------ the chat of a public assistant

  $$('[data-assistant-chat]').forEach(function (root) {
    var slug = root.getAttribute('data-assistant-chat');
    var key = 'matai.assistant.' + slug;
    var passKey = key + '.pass';
    var log = root.querySelector('.ai-chat__inner');
    var scroller = root.querySelector('.ai-chat__log');
    var form = root.querySelector('form[data-composer]');
    var textarea = form.querySelector('textarea');
    var send = form.querySelector('[data-send]');
    var stop = form.querySelector('[data-stop]');
    var challenge = root.querySelector('[data-challenge]');
    var reset = root.querySelector('[data-reset]');
    var welcome = root.getAttribute('data-welcome');
    var name = root.getAttribute('data-name') || 'Assistant';
    var history = [];
    var controller = null;
    try { history = JSON.parse(sessionStorage.getItem(key) || '[]'); } catch (err) { history = []; }

    function save() { try { sessionStorage.setItem(key, JSON.stringify(history.slice(-40))); } catch (err) { /* private mode */ } }

    function draw() {
      while (log.firstChild) { log.removeChild(log.firstChild); }
      if (welcome) { message(log, 'assistant', welcome, name); }
      history.forEach(function (m) { message(log, m.role, m.content, m.role === 'user' ? 'You' : name); });
      scrollDown(scroller);
    }

    function busy(on) { send.hidden = on; stop.hidden = !on; textarea.disabled = on; }

    function askChallenge(then) {
      fetch('/a/' + slug + '/api/challenge', { credentials: 'same-origin' }).then(function (r) { return r.json(); }).then(function (d) {
        challenge.hidden = false;
        challenge.querySelector('[data-question]').textContent = d.question;
        var input = challenge.querySelector('input');
        input.value = '';
        input.focus();
        challenge.onsubmit = function (e) {
          e.preventDefault();
          fetch('/a/' + slug + '/api/solve', {
            method: 'POST', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ token: d.token, answer: input.value })
          }).then(function (r) { return r.json().then(function (j) { return { ok: r.ok, body: j }; }); }).then(function (res) {
            if (res.ok && res.body.pass) {
              try { sessionStorage.setItem(passKey, res.body.pass); } catch (err) { /* private mode */ }
              challenge.hidden = true;
              then();
            } else {
              askChallenge(then);
            }
          });
        };
      });
    }

    function ask() {
      var answer = message(log, 'assistant', '', name);
      var body = answer.querySelector('.ai-msg__body');
      body.classList.add('ai-typing');
      busy(true);
      controller = new AbortController();
      var text = '';
      var headers = { 'Content-Type': 'application/json', 'Accept': 'text/event-stream' };
      var pass = null;
      try { pass = sessionStorage.getItem(passKey); } catch (err) { pass = null; }
      if (pass) { headers['X-MatAi-Pass'] = pass; }
      function fail(t) { answer.classList.add('is-error'); body.textContent = t; }
      fetch('/a/' + slug + '/api/chat', {
        method: 'POST', credentials: 'same-origin', signal: controller.signal, headers: headers,
        body: JSON.stringify({ messages: history })
      }).then(function (response) {
        if (!response.ok) {
          return response.json().catch(function () { return {}; }).then(function (d) {
            if (d.challenge) { answer.remove(); askChallenge(ask); return; }
            fail(d.error || 'The assistant is not available right now.');
          });
        }
        return readEvents(response, function (ev) {
          if (ev.type === 'delta') { text += ev.text; markdown(text, body); scrollDown(scroller); }
          else if (ev.type === 'error') { fail(ev.message); }
        });
      }).catch(function (err) {
        if (!(err && err.name === 'AbortError')) { fail('The connection broke off. Try again.'); }
      }).then(function () {
        body.classList.remove('ai-typing');
        if (text) { history.push({ role: 'assistant', content: text }); save(); }
        controller = null;
        busy(false);
        textarea.focus();
      });
    }

    form.addEventListener('submit', function (e) {
      e.preventDefault();
      var content = textarea.value.trim();
      if (!content || controller) { return; }
      history.push({ role: 'user', content: content });
      save();
      message(log, 'user', content, 'You');
      textarea.value = '';
      textarea.style.height = '';
      scrollDown(scroller);
      ask();
    });
    textarea.addEventListener('keydown', function (e) {
      if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); form.requestSubmit(); }
    });
    stop.addEventListener('click', function () { if (controller) { controller.abort(); } });
    if (reset) { reset.addEventListener('click', function () { history = []; save(); draw(); textarea.focus(); }); }
    autoGrow(textarea);
    draw();
  });

  // ------------------------------------------------------------------ the sign-in of a ChatGPT account (a profile of that kind)
  // Connect asks the page for OpenAI's code and shows it; then the page is asked for the state (it asks OpenAI at most once per interval) until the person
  // confirmed the code (the page loads again), the code expired or OpenAI refused. A reload in the middle shows the code that is still valid.

  $$('[data-chatgpt]').forEach(function (root) {
    var connect = root.querySelector('[data-chatgpt-connect]');
    if (!connect) { return; } // connected: nothing to drive
    var idle = root.querySelector('[data-chatgpt-idle]');
    var pending = root.querySelector('[data-chatgpt-pending]');
    var code = root.querySelector('[data-chatgpt-code]');
    var link = root.querySelector('[data-chatgpt-link]');
    var left = root.querySelector('[data-chatgpt-left]');
    var error = root.querySelector('[data-chatgpt-error]');
    var errorText = root.querySelector('[data-chatgpt-error-text]');
    var timer = null;
    var ticker = null;
    var expires = 0;

    function stop() { clearTimeout(timer); clearInterval(ticker); timer = null; ticker = null; }

    function fail(text) {
      stop();
      pending.hidden = true;
      idle.hidden = false;
      connect.disabled = false;
      errorText.textContent = text || '';
      error.hidden = !text;
    }

    function tick() {
      var s = Math.max(0, Math.round((expires - Date.now()) / 1000));
      left.textContent = Math.floor(s / 60) + ':' + ('0' + (s % 60)).slice(-2);
      if (s === 0) { fail(root.getAttribute('data-expired')); }
    }

    function show(p) {
      code.textContent = p.userCode;
      link.href = p.verificationUrl;
      expires = Date.parse(p.expiresAt);
      idle.hidden = true;
      pending.hidden = false;
      error.hidden = true;
      tick();
      if (!ticker) { ticker = setInterval(tick, 1000); }
    }

    function poll(seconds) {
      timer = setTimeout(function () {
        fetch(root.getAttribute('data-status-url'), { credentials: 'same-origin', headers: { 'Accept': 'application/json' } })
          .then(function (r) { if (!r.ok) { throw new Error('HTTP ' + r.status); } return r.json(); })
          .then(function (s) {
            if (s.connected) { stop(); location.reload(); return; }
            if (s.pending) { show(s.pending); poll(Math.max(3, s.pending.intervalSeconds || 5)); return; }
            fail(s.loginError || s.error || root.getAttribute('data-expired'));
          })
          .catch(function () { poll(5); }); // a hiccup between the browser and MatAi does not end a sign-in that is still valid
      }, seconds * 1000);
    }

    if (root.getAttribute('data-pending-code')) {
      show({ userCode: root.getAttribute('data-pending-code'), verificationUrl: root.getAttribute('data-pending-url'), expiresAt: root.getAttribute('data-pending-expires') });
      poll(Math.max(3, Number(root.getAttribute('data-pending-interval')) || 5));
    }

    connect.addEventListener('click', function () {
      stop();
      error.hidden = true;
      connect.disabled = true;
      fetch(root.getAttribute('data-connect-url'), {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Accept': 'application/json', 'RequestVerificationToken': antiforgery() }
      })
        .then(function (r) { if (!r.ok) { throw new Error('HTTP ' + r.status); } return r.json(); })
        .then(function (j) {
          if (!j.ok || !j.status || !j.status.pending) { fail(j.error || root.getAttribute('data-failed')); return; }
          show(j.status.pending);
          poll(Math.max(3, j.status.pending.intervalSeconds || 5));
        })
        .catch(function () { fail(root.getAttribute('data-failed')); });
    });
  });
})();
