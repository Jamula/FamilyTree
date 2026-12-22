const { test, expect } = require('@playwright/test');

test('landing page supports keyboard navigation to fictional explorer', async ({ page }) => {
  await page.goto('/');
  await expect(page.getByRole('heading', { level: 1, name: /FamilyTree/ })).toBeVisible();
  await page.keyboard.press('Tab');
  await expect(page.getByRole('link', { name: 'Skip to main content' })).toBeFocused();
  await expect(page.getByRole('link', { name: 'Skip to main content' })).toBeVisible();
  await page.getByRole('link', { name: 'Explore the fictional 32-person demo' }).click();
  await expect(page.getByRole('heading', { level: 1, name: /Fictional family explorer/ })).toBeVisible();
  await expect(page.getByText('Demonstration data only.')).toBeVisible();
});

test('explorer preserves tree settings when recentering and reloading', async ({ page }) => {
  await page.goto('/demo');
  await page.getByLabel('Generations above').fill('8');
  await page.getByLabel('Generations below').fill('0');
  await page.getByLabel('Include partners/spouses').selectOption('no');
  await page.getByLabel('Include sibling branches').selectOption('no');
  await page.getByLabel('Include social connections').selectOption('yes');
  await page.getByRole('button', { name: 'Explore family' }).click();
  const people = page.getByRole('table', { name: 'Keyboard-accessible generation list' });
  const next = people.locator('tbody tr:not([aria-current]) a').first();
  const nextName = (await next.textContent()).replace('Center on ', '');
  await next.click();
  await expect(people.locator('tr[aria-current="true"]')).toContainText(nextName);
  await page.reload();
  await expect(people.locator('tr[aria-current="true"]')).toContainText(nextName);
  await expect(page.getByLabel('Generations above')).toHaveValue('8');
  await expect(page.getByLabel('Generations below')).toHaveValue('0');
  await expect(page.getByLabel('Include partners/spouses')).toHaveValue('no');
  await expect(page.getByLabel('Include sibling branches')).toHaveValue('no');
  await expect(page.getByLabel('Include social connections')).toHaveValue('yes');
  await expect(page.getByRole('region', { name: 'Scrollable fictional family diagram' })).toBeVisible();
  await expect(page.getByRole('table', { name: /Relationships among visible fictional people/ })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth)).toBe(true);
});

test('explorer keyboard skip and recenter survive reload', async ({ page }) => {
  await page.goto('/demo');
  const skip = page.getByRole('link', { name: 'Skip to visible people' });
  const heading = page.getByRole('heading', { name: 'Visible fictional people' });
  const people = page.getByRole('table', { name: 'Keyboard-accessible generation list' });
  const personLinks = people.getByRole('link', { name: /^Center on / });
  const firstPerson = personLinks.first();
  const firstPersonLabel = await firstPerson.textContent();
  const centeredPerson = people.locator('tr[aria-current="true"]').getByRole('link', {
    name: firstPersonLabel,
    exact: true,
  });

  await page.keyboard.press('Tab');
  await expect(skip).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(heading).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(firstPerson).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(personLinks.nth(1)).toBeFocused();
  await page.keyboard.press('Shift+Tab');
  await expect(firstPerson).toBeFocused();
  await expect(centeredPerson).toHaveCount(0);
  await page.keyboard.press('Enter');
  await expect(centeredPerson).toBeVisible();
  await page.reload();
  await expect(centeredPerson).toBeVisible();
});

test('fictional review requires a proposal before rejection', async ({ page }) => {
  await page.goto('/demo/workbench');
  const propose = page.getByRole('button', { name: '1. Propose invented person' });
  const reject = page.getByRole('button', { name: 'Reject pending change' });
  await expect(reject).toBeDisabled();
  await propose.click();
  await expect(propose).toBeDisabled();
  await expect(reject).toBeEnabled();
  await reject.click();
  await expect(reject).toBeDisabled();
  await expect(page.getByRole('table').last()).toContainText('Rejected');
});
