export const RESEARCH_URL = 'https://www.ebay.com/sh/research?marketplace=EBAY-US&tabName=SOLD';
export const JOB_KEY = 'automatic-research-job';
export const JOB_TIMEOUT_MS = 75_000;
export const MAX_CAPTURE_PAGES = 3;
export const MAX_CAPTURE_ROWS = 150;

export function readRequest(message) {
  const keyword = typeof message.keyword === 'string' ? message.keyword.trim().replace(/\s+/g, ' ') : '';
  if (keyword.length < 2 || keyword.length > 180) throw new Error('Enter an item, model, UPC, or keyword (2–180 characters).');
  if (message.format !== 'csv' && message.format !== 'json') throw new Error('Choose CSV or JSON.');
  return { keyword, format: message.format };
}

export function sameKeyword(left, right) {
  const normalize = value => String(value ?? '').normalize('NFKC').trim().replace(/\s+/g, ' ').toLowerCase();
  return normalize(left) === normalize(right);
}

// Injected into the opened eBay tab. It fills only the visible Product Research form.
export function submitProductResearch(keyword) {
  if (!['www.ebay.com', 'ebay.com'].includes(location.hostname) ||
      location.protocol !== 'https:' || !/^\/sh\/research(?:\/|$)/i.test(location.pathname)) return 'blocked';

  const visible = element => !!element.getClientRects().length &&
    !element.closest('[hidden], [aria-hidden="true"]') && getComputedStyle(element).visibility === 'visible';
  const main = document.querySelector('main, [role="main"], #mainContent') || document.body;
  const challenge = [...document.querySelectorAll('input[type="password"], iframe[title*="captcha" i], h1, h2')]
    .filter(visible).some(element => element.matches('input, iframe') ||
      /^(security (check|measure)|verify (your identity|you are human)|access denied|sign in to ebay)\b/i.test(element.innerText.trim()));
  if (challenge) return 'blocked';

  const field = [...main.querySelectorAll('input[placeholder*="Enter keywords" i], input[placeholder*="MPN" i], input[name="keywords"], input[aria-label*="keywords" i]')]
    .find(element => visible(element) && !element.disabled && !element.readOnly);
  if (!field) return 'waiting';

  if (field.value !== keyword) {
    const nativeValue = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set;
    nativeValue.call(field, keyword);
    field.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: keyword }));
    field.dispatchEvent(new Event('change', { bubbles: true }));
    return 'filled';
  }

  let region = field.parentElement;
  while (region) {
    const buttons = [...region.querySelectorAll('button, input[type="submit"]')]
      .filter(element => visible(element) &&
        /^research$/i.test((element.innerText || element.value || element.getAttribute('aria-label') || '').trim()));
    if (buttons.length) {
      // Prefer the button beside the keywords field, even if it is temporarily disabled.
      if (buttons.length > 1 && region === document.body) return 'waiting';
      const button = buttons[0];
      if (button.disabled || button.getAttribute('aria-disabled') === 'true') return 'waiting';
      button.click();
      return 'submitted';
    }
    if (region === main || region === document.body) break;
    region = region.parentElement;
  }
  return 'waiting';
}
