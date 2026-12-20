// Every top-level page and its main sub-tabs, in this project's size and theme (UI-1, UI-2, UI-14).
const {test, expect, signIn, expectNoHorizontalScroll, expectTouchTargets, expectContrast, expectNoErrors, openSidebar, captureScreenshot} = require('./fixtures');

// Sub-tab buttons per page, by the data attribute the app switches on.
const SUBTABS = {sources: 'data-source-subtab', settings: 'data-settings-subtab', 'manual-actions': 'data-manual-action-subtab'};

async function closeSidebarIfOpen(page) {
  if (await page.evaluate(() => document.documentElement.classList.contains('riSidebarOpen'))) await page.locator('#riMenuToggle').click();
}

/** Only the open sidebar group lists its pages: opens the group that holds this entry (0.6.0 navigation). */
async function showNavEntry(entry) {
  const toggle = entry.locator('xpath=ancestor::div[@data-nav-group]/button[@data-nav-toggle]');
  if (await toggle.count() && await toggle.getAttribute('aria-expanded') !== 'true') await toggle.click();
}

async function checkLayout(page, problems, where) {
  await page.waitForLoadState('networkidle', {timeout: 5_000}).catch(() => {});
  await expectNoHorizontalScroll(page, where);
  await expectTouchTargets(page, where);
  await expectContrast(page, where);
  expectNoErrors(problems, where);
  await captureScreenshot(page, where);
}

test('sidebar is reachable', async ({page, sizeName, theme}) => {
  await signIn(page, theme);
  const toggle = page.locator('#riMenuToggle');
  if (sizeName === 'phone') await expect(toggle, 'phone layout uses the menu button').toBeVisible();
  await openSidebar(page);
  const nav = page.locator('#riSidebar button[data-tab]');
  expect(await nav.count(), 'sidebar lists the pages').toBeGreaterThan(5);
  for (const button of await nav.all()) {
    await showNavEntry(button);
    await button.scrollIntoViewIfNeeded();
    await expect(button).toBeVisible();
  }
  const box = await page.locator('#riSidebar').boundingBox();
  expect(box && box.x >= -1 && box.x + Math.min(box.width, 200) <= page.viewportSize().width + 1, 'sidebar is inside the viewport').toBe(true);
  // One group lists its pages at a time, and the version line never covers an entry.
  expect(await page.locator('#riSidebar [data-nav-toggle][aria-expanded="true"]').count(), 'one sidebar group is open').toBe(1);
  const last = page.locator('#riSidebar .riNavGroupItems:not([hidden]) button').last();
  await last.scrollIntoViewIfNeeded();
  const entry = await last.boundingBox(), foot = await page.locator('.riSidebarFoot').boundingBox();
  expect(entry && foot && entry.y + entry.height <= foot.y + 1, 'the version line does not overlap a sidebar entry').toBe(true);
});

test('a sidebar group opens by keyboard and the choice survives a reload', async ({page, theme}) => {
  await signIn(page, theme);
  await openSidebar(page);
  const toggle = page.locator('#riSidebar [data-nav-toggle="system"]');
  await toggle.focus();
  await page.keyboard.press('Enter');
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await expect(page.locator('#riSidebar button[data-route="/statistics"]')).toBeVisible();
  await expect(page.locator('#riSidebar [data-nav-toggle="library"]'), 'the other groups close').toHaveAttribute('aria-expanded', 'false');
  await page.reload();
  await page.locator('#riSidebar').waitFor({state: 'attached'});
  await expect(page.locator('#riSidebar [data-nav-toggle="system"]'), 'the open group is kept').toHaveAttribute('aria-expanded', 'true');
  // Leave the default state for the tests that follow in this browser profile.
  await page.evaluate(() => localStorage.removeItem('autosourcarr.reimagined.navGroup'));
});

test('every page and sub-tab keeps the layout', async ({page, problems, theme}) => {
  test.slow();
  await signIn(page, theme);
  await checkLayout(page, problems, 'start page');
  await openSidebar(page);
  const routes = await page.locator('#riSidebar button[data-tab][data-route]').evaluateAll(buttons =>
    buttons.map(button => ({tab: button.dataset.tab, route: button.dataset.route})));
  await closeSidebarIfOpen(page);
  expect(routes.length).toBeGreaterThan(5);
  const visited = new Set();
  for (const {tab, route} of routes) {
    await openSidebar(page);
    await showNavEntry(page.locator(`#riSidebar button[data-route="${route}"]`));
    await page.locator(`#riSidebar button[data-route="${route}"]`).click();
    await closeSidebarIfOpen(page);
    await expect(page.locator(`section.tab#${CSS_ID(tab)}`), `${route} shows its page`).toHaveClass(/\bactive\b/);
    await checkLayout(page, problems, route);
    if (visited.has(tab) || !SUBTABS[tab]) { visited.add(tab); continue; }
    visited.add(tab);
    const attribute = SUBTABS[tab];
    const names = await page.locator(`section.tab#${CSS_ID(tab)} [${attribute}]`).evaluateAll((buttons, name) =>
      [...new Set(buttons.filter(b => b.getClientRects().length).map(b => b.getAttribute(name)))], attribute);
    for (const name of names) {
      const button = page.locator(`section.tab#${CSS_ID(tab)} [${attribute}="${name}"]:visible`).first();
      await button.click();
      await checkLayout(page, problems, `${route} > ${name}`);
    }
  }
});

// Tab ids are plain words with hyphens; keep the selector honest if that ever changes.
function CSS_ID(id) {
  if (!/^[a-z][a-z0-9-]*$/.test(id)) throw new Error('Unexpected tab id ' + id);
  return id;
}
