/* MatAi: the widget of a public assistant for another site.
     <script src="https://ai.example.com/widget.js" data-assistant="support" defer></script>
   Optional: data-label="Ask us" (the button's text), data-position="left", data-color="#a21caf" (the button's colour).
   It adds a round button at the bottom; a click opens the assistant's page (https://ai.example.com/a/support?embed=1) in a frame. The frame is MatAi's own page:
   the site's scripts cannot read it, and MatAi lets only the origins of the assistant's settings show it (frame-ancestors). Nothing is loaded from elsewhere,
   no cookie of the site is read. Styles are set on the elements themselves, so the site's styles do not change them (and no style element is needed). */
(function () {
  'use strict';

  var script = document.currentScript;
  if (!script || window.__mataiWidget) { return; }
  var slug = script.getAttribute('data-assistant');
  if (!slug || !/^[a-z0-9][a-z0-9-]{0,63}$/.test(slug)) { return; }
  window.__mataiWidget = true;

  var origin = new URL(script.src, document.baseURI).origin;
  var label = script.getAttribute('data-label') || 'Chat';
  var left = script.getAttribute('data-position') === 'left';
  var color = /^#[0-9a-fA-F]{6}$/.test(script.getAttribute('data-color') || '') ? script.getAttribute('data-color') : '#a21caf';
  var side = left ? 'left' : 'right';

  function css(node, styles) { Object.keys(styles).forEach(function (k) { node.style[k] = styles[k]; }); }

  var button = document.createElement('button');
  button.type = 'button';
  button.setAttribute('aria-expanded', 'false');
  button.setAttribute('aria-label', label);
  button.title = label;
  css(button, {
    position: 'fixed', bottom: '20px', zIndex: '2147483000', width: '56px', height: '56px', border: '0', borderRadius: '50%',
    background: color, color: '#fff', cursor: 'pointer', boxShadow: '0 6px 20px rgba(0,0,0,.25)', display: 'grid', placeItems: 'center', padding: '0'
  });
  button.style[side] = '20px';
  // The glyph of MatAi: a bubble with a spark (drawn, so the site needs no icon font).
  var ns = 'http://www.w3.org/2000/svg';
  var svg = document.createElementNS(ns, 'svg');
  svg.setAttribute('viewBox', '0 0 128 128');
  svg.setAttribute('width', '30');
  svg.setAttribute('height', '30');
  svg.setAttribute('aria-hidden', 'true');
  var bubble = document.createElementNS(ns, 'path');
  bubble.setAttribute('d', 'M44 26h40a20 20 0 0 1 20 20v20a20 20 0 0 1-20 20H59l-17.5 14.5a2 2 0 0 1-3.3-1.5V85.2A20 20 0 0 1 24 66V46a20 20 0 0 1 20-20z');
  bubble.setAttribute('fill', '#fff');
  var spark = document.createElementNS(ns, 'path');
  spark.setAttribute('d', 'M58 37c1.6 11.2 5.8 15.4 17 17-11.2 1.6-15.4 5.8-17 17-1.6-11.2-5.8-15.4-17-17 11.2-1.6 15.4-5.8 17-17z');
  spark.setAttribute('fill', color);
  svg.appendChild(bubble);
  svg.appendChild(spark);
  button.appendChild(svg);

  var panel = document.createElement('div');
  panel.setAttribute('role', 'dialog');
  panel.setAttribute('aria-label', label);
  css(panel, {
    position: 'fixed', bottom: '88px', zIndex: '2147483000', width: '380px', maxWidth: 'calc(100vw - 24px)', height: '560px',
    maxHeight: 'calc(100vh - 112px)', borderRadius: '16px', overflow: 'hidden', boxShadow: '0 12px 40px rgba(0,0,0,.3)', display: 'none', background: '#fff'
  });
  panel.style[side] = '20px';

  var frame = null;
  function open() {
    if (!frame) {
      frame = document.createElement('iframe');
      frame.src = origin + '/a/' + encodeURIComponent(slug) + '?embed=1';
      frame.title = label;
      frame.setAttribute('allow', 'clipboard-write');
      css(frame, { width: '100%', height: '100%', border: '0', display: 'block' });
      panel.appendChild(frame);
    }
    panel.style.display = 'block';
    button.setAttribute('aria-expanded', 'true');
    if (window.matchMedia('(max-width: 480px)').matches) {
      css(panel, { width: '100vw', maxWidth: '100vw', height: '100dvh', maxHeight: '100dvh', bottom: '0', borderRadius: '0' });
      panel.style[side] = '0';
      button.style.bottom = 'auto';
      button.style.top = '12px';
      button.style.width = '40px';
      button.style.height = '40px';
    }
  }

  function close() {
    panel.style.display = 'none';
    button.setAttribute('aria-expanded', 'false');
    css(button, { top: 'auto', bottom: '20px', width: '56px', height: '56px' });
    button.focus();
  }

  button.addEventListener('click', function () { if (panel.style.display === 'none') { open(); } else { close(); } });
  document.addEventListener('keydown', function (e) { if (e.key === 'Escape' && panel.style.display !== 'none') { close(); } });

  function mount() { document.body.appendChild(panel); document.body.appendChild(button); }
  if (document.body) { mount(); } else { document.addEventListener('DOMContentLoaded', mount); }
})();
