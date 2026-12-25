// UI-5: popups close on Escape and on a click outside them.
const {test, expect, signIn, expectNoErrors, openSidebar} = require('./fixtures');

/** A point outside the given box, inside the viewport (the backdrop of a modal). */
async function outside(page, locator) {
  const box = await locator.boundingBox(), {width, height} = page.viewportSize();
  // Middle of the right and bottom edges first: the corners can be the fixed header, which is not the backdrop.
  const candidates = [[width - 4, Math.round(height / 2)], [Math.round(width / 2), height - 4], [width - 4, height - 4], [4, height - 4], [width - 4, 4], [4, 4]];
  const free = candidates.find(([x, y]) => !box || x < box.x || x > box.x + box.width || y < box.y || y > box.y + box.height);
  return free || null;
}

/** Clicks outside the popup; a full-screen sheet has no outside, which is recorded instead. */
async function clickOutside(page, locator, what) {
  const point = await outside(page, locator);
  if (!point) { test.info().annotations.push({type: 'full-screen', description: `${what} covers the viewport; outside click not applicable`}); return false; }
  await page.mouse.click(point[0], point[1]);
  return true;
}

async function openSearch(page) {
  const button = page.locator('#riSearchOpen');
  if (await button.isVisible()) await button.click();
  else await page.keyboard.press('/');
  await expect(page.locator('#riSearchDialog')).toHaveAttribute('open', '');
}

test('search dialog closes on Escape and outside click', async ({page, problems, theme}) => {
  await signIn(page, theme);
  const dialog = page.locator('#riSearchDialog');
  await openSearch(page);
  await page.keyboard.press('Escape');
  await expect(dialog).not.toHaveAttribute('open', '');
  await openSearch(page);
  const form = dialog.locator('.riCommandHead');
  if (await clickOutside(page, dialog, 'search dialog')) {
    await expect(dialog, 'a click on the backdrop closes the search').not.toHaveAttribute('open', '');
    await expect(form).toBeHidden();
  }
  expectNoErrors(problems, 'search dialog');
});

test('Run setup again opens the full-page setup, which works with the keyboard and can be left', async ({page, problems, theme}) => {
  await signIn(page, theme);
  await openSidebar(page);
  // 0.6.2: the setup is a card of Settings → Backup & tools; the Settings heading opens its group first.
  const settingsGroup = page.locator('#riSidebar [data-nav-parent="settings"]');
  if (await settingsGroup.getAttribute('aria-expanded') !== 'true') await settingsGroup.click();
  await openSidebar(page);
  await page.locator('#riSidebar button[data-route="/settings/tools"]').click();
  if (await page.evaluate(() => document.documentElement.classList.contains('riSidebarOpen'))) await page.locator('#riMenuToggle').click();
  await page.locator('#runSetup').click();
  await page.waitForURL(url => url.pathname === '/setup');
  const title = page.locator('#setupTitle'), next = page.locator('#setupNext');
  await expect(title).toHaveText('Welcome');
  await expect(title, 'focus moves to the step title').toBeFocused();
  await expect(page.locator('#setupProgressText')).toHaveText('Step 1 of 9');
  await expect(page.locator('#setupBack')).toBeHidden();
  await expect(page.locator('#setupSkip'), 'Welcome cannot be skipped').toBeHidden();
  await expect(next).toHaveText('Start setup');
  // The step list shows beside the step on a wide screen and collapses to the progress line on a phone.
  if (page.viewportSize().width <= 720) await expect(page.locator('#setupSteps')).toBeHidden();
  else await expect(page.locator('#setupSteps li')).toHaveCount(9);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1), 'the setup page does not scroll sideways').toBe(true);
  // Keyboard only: Enter on the main button goes on, and focus is on the new step's title, never trapped.
  await next.focus();
  await page.keyboard.press('Enter');
  await expect(title).toHaveText('Owner account');
  await expect(title).toBeFocused();
  await expect(page.locator('[data-testid="setup-already"]'), 'an existing owner shows as already set').toContainText('The owner account');
  await expect(next, 'a step that is already set simply continues').toHaveText('Continue');
  await expect(page.locator('#setupSkip'), 'the owner step has no Skip').toBeHidden();
  await next.focus();
  await page.keyboard.press('Enter');
  await expect(title).toHaveText('How you reach the app');
  await expect(page.locator('#setupProgressText')).toHaveText('Step 3 of 9');
  await expect(next).toHaveText('Save address');
  await page.locator('#setupSkip').click();
  await expect(title).toHaveText('Sources');
  await page.locator('#setupBack').click();
  await expect(title).toHaveText('How you reach the app');
  // Tab leaves the last button of the step instead of cycling inside it.
  await next.focus();
  await page.keyboard.press('Tab');
  expect(await page.evaluate(() => document.activeElement && document.activeElement.id), 'focus is not trapped in the step').not.toBe('setupNext');
  // Setup was finished before, so it can be left.
  await page.locator('#setupLeave').click();
  await page.waitForURL(url => url.pathname === '/');
  await page.locator('#riSidebar').waitFor({state: 'attached'});
  expectNoErrors(problems, 'setup page');
});

test('navigation drawer closes on Escape and outside click', async ({page, problems, theme}) => {
  await signIn(page, theme);
  const toggle = page.locator('#riMenuToggle');
  test.skip(!(await toggle.isVisible()), 'The sidebar is always shown at this size; there is no drawer.');
  const open = () => page.evaluate(() => document.documentElement.classList.contains('riSidebarOpen'));
  await toggle.click();
  expect(await open()).toBe(true);
  await page.keyboard.press('Escape');
  await expect.poll(open).toBe(false);
  await toggle.click();
  expect(await open()).toBe(true);
  if (await clickOutside(page, page.locator('#riSidebar'), 'navigation drawer'))
    await expect.poll(open, 'a click on the scrim closes the drawer').toBe(false);
  expectNoErrors(problems, 'navigation drawer');
});
