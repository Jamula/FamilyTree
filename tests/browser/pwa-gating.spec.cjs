const { test, expect } = require('@playwright/test');

test('public shell stays unregistered and fails closed offline', async ({ page, context }) => {
  await page.goto('/');
  await expect(page.locator('link[rel="manifest"]')).toHaveAttribute('href', '/manifest.webmanifest');

  const manifest = await page.evaluate(async () => {
    const response = await fetch('/manifest.webmanifest', { cache: 'no-store' });
    return response.status;
  });
  expect(manifest).toBe(404);

  await page.goto('/demo');
  await expect(page.getByText('Demonstration data only.')).toBeVisible();
  expect(await page.evaluate(async () => (await navigator.serviceWorker.getRegistrations()).length)).toBe(0);
  expect(await page.evaluate(() => caches.keys())).toEqual([]);

  await context.setOffline(true);
  for (const path of ['/', '/demo', '/private', '/manifest.webmanifest']) {
    const result = await page.evaluate(async (url) => {
      try {
        const response = await fetch(url, { cache: 'no-store' });
        return `HTTP ${response.status}`;
      } catch {
        return 'network error';
      }
    }, path);
    expect(result, `${path} must not produce an offline response`).toBe('network error');
  }
  expect(await page.evaluate(() => caches.keys())).toEqual([]);
});
