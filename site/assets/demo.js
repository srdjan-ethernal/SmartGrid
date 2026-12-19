// Demo request: the site has no server, so the request is written into an e-mail the visitor sends.
(function () {
  const to = 'srdjan@ethernal.tech';
  const form = document.getElementById('request');
  const errors = document.getElementById('errors');
  const sent = document.getElementById('sent');
  const preview = document.getElementById('preview');

  if (new URLSearchParams(location.search).get('from') === 'login') {
    document.getElementById('login-note').hidden = false;
  }

  const value = id => form.elements[id].value.trim();

  function problems() {
    const list = [];
    if (!value('name')) list.push(['name', 'Please enter your name.']);
    if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(value('email'))) list.push(['email', 'Please enter a valid e-mail address.']);
    if (!value('org')) list.push(['org', 'Please enter your organisation.']);
    if (!value('country')) list.push(['country', 'Please enter your country.']);
    return list;
  }

  function text() {
    const interests = [...form.querySelectorAll('input[name=interest]:checked')].map(c => c.value);
    const lines = [
      'Demo request for Ethernal Smart Grid',
      '',
      'Name: ' + value('name'),
      'E-mail: ' + value('email'),
      'Organisation: ' + value('org'),
      'Role: ' + (value('role') || '-'),
      'Country: ' + value('country'),
      'Network size: ' + (value('size') || '-'),
      'Most interested in: ' + (interests.length ? interests.join(', ') : '-'),
    ];
    if (value('message')) lines.push('', value('message'));
    return lines.join('\n');
  }

  form.addEventListener('submit', e => {
    e.preventDefault();
    form.querySelectorAll('[aria-invalid]').forEach(f => f.removeAttribute('aria-invalid'));
    const found = problems();
    errors.innerHTML = '';
    if (found.length) {
      found.forEach(([id, message]) => {
        form.elements[id].setAttribute('aria-invalid', 'true');
        const p = document.createElement('p'); p.className = 'error'; p.textContent = message; errors.appendChild(p);
      });
      form.elements[found[0][0]].focus();
      return;
    }
    const body = text();
    const subject = 'Demo request: ' + value('org');
    preview.textContent = 'To: ' + to + '\nSubject: ' + subject + '\n\n' + body;
    sent.hidden = false;
    sent.focus();
    const mail = document.createElement('a');
    mail.href = 'mailto:' + to + '?subject=' + encodeURIComponent(subject) + '&body=' + encodeURIComponent(body);
    mail.click();
  });

  document.getElementById('copy').addEventListener('click', async () => {
    const status = document.getElementById('copied');
    try { await navigator.clipboard.writeText(preview.textContent); status.textContent = 'Copied.'; }
    catch { status.textContent = 'Select the text and copy it.'; }
  });
})();
