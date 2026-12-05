// Preflight for `factory verify`: fails when no Chromium browser is found, so proof screenshots are possible.
import { findBrowser } from './browser.mjs';

const exe = findBrowser();
if (!exe) {
  console.error('No Chromium browser found. Set BROWSER_PATH or install Playwright Chromium (~/.cache/ms-playwright).');
  process.exit(1);
}
console.log(`browser: ${exe}`);
