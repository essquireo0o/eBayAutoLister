// ING Listing Engine Pro: one price, one year, paid through PayPal. Hidden until the server says
// payments are switched on (hosted build only); desktop never shows it.
(async function () {
  const btn = document.querySelector('[data-pro-button]');
  if (!btn) return;

  const params = new URLSearchParams(location.search);
  const flash = params.get('pro');
  if (flash) {
    history.replaceState(null, '', location.pathname);
    const msg = {
      thanks: 'Thank you - Pro is active. Your daily AI limit is gone.',
      cancelled: 'Payment cancelled. Nothing was charged.',
      error: 'We could not confirm that payment. If PayPal charged you, email ns@ingmining.com and we will fix it.',
    }[flash];
    if (msg) setTimeout(() => alert(msg), 300);
  }

  let s;
  try { s = await (await fetch('/api/pro/status', { cache: 'no-store', credentials: 'same-origin' })).json(); }
  catch { return; }

  if (s.pro) {
    btn.textContent = 'Pro until ' + new Date(s.expiresAt).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
    btn.disabled = true;
    btn.hidden = false;
    return;
  }
  if (!s.enabled) return;

  btn.textContent = 'Go Pro - $' + Number(s.price).toFixed(0) + '/year';
  btn.hidden = false;
  btn.addEventListener('click', async () => {
    btn.disabled = true;
    try {
      const res = await fetch('/api/pro/checkout', { method: 'POST', credentials: 'same-origin' });
      const body = await res.json();
      if (body.url) { location.href = body.url; return; }
      alert(body.error || 'Could not start the payment.');
    } catch { alert('Could not reach PayPal. Nothing was charged.'); }
    btn.disabled = false;
  });
})();
