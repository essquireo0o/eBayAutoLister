// HeyCatch analytics - https://heycatch.ai/agents.md (no-build install, pinned `latest` version).
import { analytics } from 'https://esm.sh/@heycatch/sdk@0.8.6';

// The desktop build embeds these same pages and serves them from the seller's own computer.
// Only the web app is tracked.
if (location.hostname === 'app.inglisting.com') {
  analytics.init({
    projectKey: 'hck_pk_rAb4YfNcriywNZ_M1Op0QXH3KQ2EcNNR', // publishable
    requestBatching: false, // sign-in, sign-up and the app are separate full page loads
    install: { framework: 'web', agent: 'claude-code' },
  });
  window.heycatch = analytics; // app.js resets identity on sign-out

  // Identity: whoever the session cookie says is signed in. 401 on the public pages.
  if (!/^\/(signin|signup)\.html$/.test(location.pathname)) {
    fetch('/api/auth/me')
      .then(r => (r.ok ? r.json() : null))
      .then(me => {
        if (me && me.userId) {
          analytics.setIdentity(String(me.userId), { email: me.email, name: me.name || undefined });
        }
      })
      .catch(() => {});
  }
}
