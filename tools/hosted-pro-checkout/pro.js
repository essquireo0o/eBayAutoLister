// Shared by the hosted dashboard and the standalone Pro checkout page.
(async function () {
  const standalone = document.querySelector('[data-pro-checkout-page]');
  const top = document.querySelector('[data-pro-button]');
  if (!standalone && !top) return;

  const checkoutPath = '/pro';
  let sending = false;
  let checkoutButtons = [];

  function create(tag, options = {}) {
    const el = document.createElement(tag);
    if (options.text) el.textContent = options.text;
    if (options.className) el.className = options.className;
    return el;
  }

  function clearIntent() {
    try { sessionStorage.removeItem('ing-pro-signup'); } catch {}
  }

  function shouldResume() {
    try {
      const recorded = Number(sessionStorage.getItem('ing-pro-signup'));
      return recorded > 0 && Date.now() - recorded < 30 * 60 * 1000;
    } catch {
      return false;
    }
  }

  async function request(path, options) {
    const res = await fetch(path, { credentials: 'same-origin', cache: 'no-store', ...options });
    const body = await res.json().catch(() => ({}));
    return { res, body };
  }

  function approvalLink(value) {
    if (typeof value !== 'string') return '';
    try {
      const url = new URL(value);
      return url.protocol === 'https:' && ['www.paypal.com', 'www.sandbox.paypal.com'].includes(url.hostname)
        && !url.username && !url.password && !url.port ? url.href : '';
    } catch {
      return '';
    }
  }

  function money(value) {
    const price = Number(value);
    return Number.isFinite(price) && price > 0
      ? new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD', maximumFractionDigits: price % 1 ? 2 : 0 }).format(price)
      : '';
  }

  function placeInlineStatus(after) {
    const line = create('p');
    line.setAttribute('role', 'status');
    line.hidden = true;
    after.insertAdjacentElement('afterend', line);
    return line;
  }

  function setMessage(el, message) {
    if (!el) return;
    el.textContent = message;
    el.hidden = !message;
  }

  async function goToPayPal(button, line) {
    if (sending) return;
    sending = true;
    checkoutButtons.forEach(btn => { btn.disabled = true; });
    const original = button.textContent;
    button.textContent = 'Opening PayPal…';
    setMessage(line, 'Starting your secure checkout…');
    let redirecting = false;
    try {
      const token = await request('/api/auth/csrf');
      if (!token.res.ok || !token.body.token) throw new Error('Checkout could not start. Refresh the page and try again.');
      const { res, body } = await request('/api/pro/checkout', {
        method: 'POST',
        headers: { 'X-CSRF-Token': token.body.token, 'Accept': 'application/json' },
      });
      if (res.status === 401) {
        redirecting = true;
        location.assign('/signin.html?next=%2Fpro');
        return;
      }
      const next = approvalLink(body.url);
      if (!res.ok || !next) throw new Error('We could not open PayPal. Try again in a moment.');
      clearIntent();
      redirecting = true;
      location.assign(next);
    } catch (error) {
      setMessage(line, error.message || 'PayPal could not be opened.');
    } finally {
      if (!redirecting) {
        sending = false;
        checkoutButtons.forEach(btn => { btn.disabled = false; });
        button.textContent = original;
      }
    }
  }

  function attach(button, line, price) {
    button.hidden = false;
    button.disabled = false;
    button.textContent = price ? 'Continue to PayPal · ' + price : 'Continue to PayPal';
    checkoutButtons.push(button);
    button.addEventListener('click', () => void goToPayPal(button, line));
  }

  function licenseCard(status, price) {
    const license = document.getElementById('license-section');
    if (!license) return;
    const card = create('div', { className: 'lp-card' });
    card.id = 'lp-web-pro-checkout';
    card.append(create('h3', { className: 'lp-card-title', text: 'ING Listing Pro' }));
    const intro = create('p', {
      text: status.pro
        ? 'Pro is active on this ING Listing account.'
        : 'A single payment covers one year of unlimited AI listings on this account.',
    });
    card.append(intro);
    if (status.enabled && !status.pro) {
      const button = create('button', { className: 'btn btn-primary' });
      button.type = 'button';
      card.append(button);
      const line = placeInlineStatus(button);
      attach(button, line, price);
    }
    const anchor = document.getElementById('lp-status-banner');
    if (anchor) anchor.insertAdjacentElement('afterend', card);
    else license.prepend(card);
  }

  function showStandalone(status, price) {
    const button = standalone.querySelector('[data-checkout-submit]');
    const line = standalone.querySelector('[data-checkout-status]');
    const signIn = standalone.querySelector('[data-checkout-auth]');
    if (price) standalone.querySelector('[data-checkout-price]').textContent = price;
    if (!status) {
      setMessage(line, 'Sign in with the ING Listing account that should receive Pro.');
      signIn.hidden = false;
      const signup = standalone.querySelector('[data-checkout-signup]');
      signup.addEventListener('click', () => {
        try { sessionStorage.setItem('ing-pro-signup', String(Date.now())); } catch {}
      });
      return;
    }
    if (status.pro) {
      const expiry = new Date(status.expiresAt);
      const pretty = Number.isNaN(expiry.getTime()) ? '' : ' until ' + expiry.toLocaleDateString();
      setMessage(line, 'Pro is active on your account' + pretty + '.');
      return;
    }
    if (status.enabled) {
      setMessage(line, 'PayPal opens for review before you pay.');
      attach(button, line, price);
    } else setMessage(line, 'Online checkout is currently unavailable.');
  }

  let status;
  try {
    const result = await request('/api/pro/status');
    if (result.res.status !== 401 && !result.res.ok) throw new Error();
    status = result.res.status === 401 ? null : result.body;
  } catch {
    if (standalone) setMessage(standalone.querySelector('[data-checkout-status]'), 'Could not load checkout. Refresh and try again.');
    return;
  }

  const price = money(status?.price);
  if (standalone) {
    if (status) clearIntent();
    showStandalone(status, price);
    return;
  }
  if (!status) return;
  if (shouldResume()) {
    clearIntent();
    location.replace(checkoutPath);
    return;
  }

  const line = placeInlineStatus(top);
  const url = new URL(location.href);
  const flash = url.searchParams.get('pro');
  if (flash) {
    url.searchParams.delete('pro');
    history.replaceState(null, '', url.pathname + url.search + url.hash);
    const notices = {
      thanks: 'Thank you. Pro is active on your account.',
      cancelled: 'You cancelled the PayPal checkout.',
      error: 'We could not confirm your payment. If your PayPal receipt shows a charge, contact ns@ingmining.com.',
    };
    if (Object.hasOwn(notices, flash)) setMessage(line, notices[flash]);
  }

  if (status.pro) {
    const expiry = new Date(status.expiresAt);
    const until = Number.isNaN(expiry.getTime()) ? '' : ' until ' + expiry.toLocaleDateString();
    top.textContent = 'Pro active' + until;
    top.disabled = true;
    top.hidden = false;
  } else if (status.enabled) {
    attach(top, line, price);
    top.textContent = price ? 'Go Pro · ' + price + '/year' : 'Go Pro';
  }

  if (status.enabled || status.pro) licenseCard(status, price);
})();
