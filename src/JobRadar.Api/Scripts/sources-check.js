// /sources: the filter check without a page reload (#307). Inlined by Pages/_SourceEditor.cshtml; framework-free.
// The click posts the editor's own fields (with its antiforgery token) to the same Check handler, with the header
// JobRadar-Fragment: check, and swaps only the #check-region with the reply. Without this script the button posts
// the form and the server returns the full page.
(function () {
  var form = document.getElementById('editor');
  if (!form) { return; }
  var button = form.querySelector('button[data-check]');
  var region = document.getElementById('check-region');
  var filter = form.querySelector('[name="Filter"]');
  if (!button || !region || !filter) { return; }

  var pending = null;
  var svgNs = 'http://www.w3.org/2000/svg';
  var icons = {
    failed: 'M8 4.5V9M8 11.4v.1',
    timeout: 'M8 4.5V8l2.5 1.5',
    changed: 'M3 13l.6-2.6L10.8 3.2l2 2-7.2 7.2z'
  };

  function icon(kind) {
    var svg = document.createElementNS(svgNs, 'svg');
    svg.setAttribute('viewBox', '0 0 16 16');
    svg.setAttribute('aria-hidden', 'true');
    svg.setAttribute('focusable', 'false');
    if (kind !== 'changed') {
      var circle = document.createElementNS(svgNs, 'circle');
      circle.setAttribute('cx', '8'); circle.setAttribute('cy', '8'); circle.setAttribute('r', '6.5');
      circle.setAttribute('fill', 'none'); circle.setAttribute('stroke', 'currentColor'); circle.setAttribute('stroke-width', '1.25');
      svg.appendChild(circle);
    }
    var path = document.createElementNS(svgNs, 'path');
    path.setAttribute('d', icons[kind]);
    path.setAttribute('fill', 'none');
    path.setAttribute('stroke', 'currentColor');
    path.setAttribute('stroke-width', kind === 'changed' ? '1.25' : '1.5');
    path.setAttribute('stroke-linecap', 'round');
    path.setAttribute('stroke-linejoin', 'round');
    svg.appendChild(path);
    return svg;
  }

  // One status strip (checking, failed, timeout or changed) built from the form's localized data-msg-* texts.
  function strip(kind) {
    var css = { checking: 'check-checking', failed: 'check-failed', timeout: 'check-timeout', changed: 'check-stale' }[kind];
    var box = document.createElement('div');
    box.className = 'check-status ' + css;
    box.setAttribute('role', kind === 'failed' || kind === 'timeout' ? 'alert' : 'status');
    var mark = document.createElement('span');
    mark.className = 'check-status-icon';
    if (kind === 'checking') {
      var sweep = document.createElement('span');
      sweep.className = 'sweep';
      sweep.setAttribute('aria-hidden', 'true');
      mark.appendChild(sweep);
    } else {
      mark.appendChild(icon(kind));
    }
    box.appendChild(mark);
    var title = document.createElement('p');
    title.className = 'check-status-title';
    title.textContent = form.getAttribute('data-msg-' + kind) || '';
    box.appendChild(title);
    var detailText = form.getAttribute('data-msg-' + kind + '-detail');
    if (detailText) {
      var detail = document.createElement('p');
      detail.className = 'check-status-detail';
      detail.textContent = detailText;
      box.appendChild(detail);
    }
    if (kind === 'checking') {
      var scan = document.createElement('span');
      scan.className = 'check-scan';
      scan.setAttribute('aria-hidden', 'true');
      box.appendChild(scan);
    }
    return box;
  }

  function show(kind) {
    region.replaceChildren(strip(kind));
  }

  // The region of a reply, or null when the reply is not the check fragment (e.g. a sign-in page after a redirect).
  function fragmentOf(html) {
    var template = document.createElement('template');
    template.innerHTML = html;
    var root = template.content.firstElementChild;
    return root && root.id === 'check-region' && template.content.childElementCount === 1 ? root : null;
  }

  function finish(check) {
    clearTimeout(check.timer);
    if (pending !== check) { return; }
    pending = null;
    button.disabled = false;
    button.removeAttribute('aria-busy');
    if (check.focusedButton && (document.activeElement === null || document.activeElement === document.body)) {
      button.focus({ preventScroll: true });
    }
  }

  function check() {
    if (pending) { return; }
    var body = new FormData(form);
    body.delete('CheckedFilter');
    body.delete('Criteria');
    var controller = new AbortController();
    var current = {
      text: filter.value,
      stale: false,
      timedOut: false,
      focusedButton: document.activeElement === button,
      timer: 0
    };
    pending = current;
    button.disabled = true;
    button.setAttribute('aria-busy', 'true');
    show('checking');
    var timeout = parseInt(form.getAttribute('data-timeout-ms'), 10);
    current.timer = setTimeout(function () { current.timedOut = true; controller.abort(); }, timeout > 0 ? timeout : 30000);

    fetch(button.getAttribute('formaction') || '/sources?handler=Check', {
      method: 'POST',
      body: body,
      headers: { 'JobRadar-Fragment': 'check' },
      credentials: 'same-origin',
      signal: controller.signal
    })
      .then(function (response) {
        if (!response.ok || response.redirected) { throw new Error('not a fragment'); }
        return response.text();
      })
      .then(function (html) {
        var reply = fragmentOf(html);
        if (!reply) { throw new Error('not a fragment'); }
        if (current.stale || filter.value !== current.text || (newChoice && !newChoice.checked)) {
          // The text changed while the check ran: its criteria are not for this text.
          show('changed');
        } else {
          region.replaceChildren.apply(region, Array.prototype.slice.call(reply.childNodes));
        }
        finish(current);
      })
      .catch(function () {
        show(current.timedOut ? 'timeout' : 'failed');
        finish(current);
      });
  }

  // The check is only for a new filter (#293): with a saved filter or none picked, the button is hidden and unused.
  var newChoice = document.getElementById('choice-new');

  form.addEventListener('submit', function (event) {
    if (event.submitter !== button) { return; }
    // A job board by address (#266) is set up and test-read by a full post: its preview is the whole editor.
    if (form.querySelector('input[name="Website"][value="Board"]:checked')) { return; }
    if (newChoice && !newChoice.checked) { return; }
    event.preventDefault();
    check();
  });

  // The filter name is proposed from the source's name until the owner types one of their own.
  var sourceName = form.querySelector('[name="Name"]');
  var filterName = form.querySelector('[name="FilterName"]');
  if (sourceName && filterName) {
    var proposed = filterName.value === '' || filterName.value === sourceName.value;
    filterName.addEventListener('input', function () { proposed = filterName.value === ''; });
    sourceName.addEventListener('input', function () { if (proposed) { filterName.value = sourceName.value; } });
  }

  // Another choice after a check: the checked criteria no longer go with what will be saved.
  Array.prototype.forEach.call(form.querySelectorAll('input[name="FilterChoice"]'), function (choice) {
    choice.addEventListener('change', function () {
      if (pending) {
        pending.stale = true;
        return;
      }
      if (region.querySelector('input[name="Criteria"], input[name="CheckedFilter"], .reading')) {
        show('changed');
      }
    });
  });

  filter.addEventListener('input', function () {
    if (pending) {
      pending.stale = true;
      return;
    }
    if (region.querySelector('input[name="Criteria"], input[name="CheckedFilter"], .reading')) {
      show('changed');
    }
  });
})();
