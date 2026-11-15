// Exercise the archived Console and Studio without injected sessions or mock routes.
import { chromium, expect } from '@playwright/test';

let browser;
try {
  let input = '';
  for await (const chunk of process.stdin) input += chunk;
  const { password } = JSON.parse(input);
  if (typeof password !== 'string' || password.length < 32) throw new Error('Missing password');
  browser = await chromium.launch();
  // The shipped quickstart generates a local self-signed TLS certificate.
  const context = await browser.newContext({ ignoreHTTPSErrors: true });
  const page = await context.newPage();
  page.setDefaultTimeout(90000);
  await page.goto('https://localhost:18083/console/auth/signin');
  await page.getByLabel('Password', { exact: true }).fill(password);
  await page.getByRole('button', { name: 'Continue', exact: true }).click();
  await expect.poll(async () => page.evaluate(async () => {
    const response = await fetch('/api/v1/admin/auth/session', { credentials: 'same-origin' });
    return response.ok && (await response.json()).isAuthenticated === true;
  }), { timeout: 90000 }).toBe(true);
  const workspace = page.waitForResponse(response =>
    new URL(response.url()).pathname === '/api/agent-workspace/session' && response.status() === 200);
  await page.goto('https://localhost:18083/console/studio');
  await workspace;
  await expect(page.locator('[data-studio-mount] honua-studio-app')).toBeVisible();
  process.stdout.write('authenticated-console-studio\n');
} catch {
  // No traces, screenshots, DOM dumps or exception payloads containing credentials.
  process.stderr.write('Archived Console/Studio authentication failed; details withheld\n');
  process.exitCode = 1;
} finally {
  if (browser) await browser.close();
}
