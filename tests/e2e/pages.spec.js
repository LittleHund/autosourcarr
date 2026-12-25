// Every top-level page and its main sub-tabs, in this project's size and theme (UI-1, UI-2, UI-14).
const {test, expect, signIn, expectNoHorizontalScroll, expectTouchTargets, expectContrast, expectNoErrors, openSidebar, captureScreenshot} = require('./fixtures');

// Sub-tab buttons per page, by the data attribute the app switches on.
// 0.6.2: the Settings sections are sidebar pages with their own addresses, so the sidebar loop below covers them.
const SUBTABS = {sources: 'data-source-subtab', 'manual-actions': 'data-manual-action-subtab'};

async function closeSidebarIfOpen(page) {
  if (await page.evaluate(() => document.documentElement.classList.contains('riSidebarOpen'))) await page.locator('#riMenuToggle').click();
}

/** A group lists its pages only while its own page or one of them is shown (0.6.2): opens the group's page first.
 *  On a phone that first tap leaves the drawer open; on wider screens the sidebar is always there. */
async function showNavEntry(entry) {
  const parent = entry.locator('xpath=ancestor::div[@data-nav-group]/button[@data-nav-parent]');
  if (!await parent.count() || await parent.getAttribute('aria-expanded') === 'true') return;
  await parent.click();
  await expect(parent, 'the group opens with its page').toHaveAttribute('aria-expanded', 'true');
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
  expect(await page.locator('#riSidebar [data-nav-parent][aria-expanded="true"]').count(), 'one sidebar group is open').toBe(1);
  const last = page.locator('#riSidebar .riNavGroupItems:not([hidden]) button').last();
  await last.scrollIntoViewIfNeeded();
  const entry = await last.boundingBox(), foot = await page.locator('.riSidebarFoot').boundingBox();
  expect(entry && foot && entry.y + entry.height <= foot.y + 1, 'the version line does not overlap a sidebar entry').toBe(true);
});

test('a sidebar group is a page, opens by keyboard and follows the address', async ({page, theme}) => {
  await signIn(page, theme);
  await openSidebar(page);
  const system = page.locator('#riSidebar [data-nav-parent="system"]');
  await system.focus();
  await page.keyboard.press('Enter');
  await expect(page.locator('section.tab#about'), 'the heading opens its own page').toHaveClass(/\bactive\b/);
  await expect(system).toHaveAttribute('aria-expanded', 'true');
  await expect(system).toHaveAttribute('aria-current', 'page');
  await openSidebar(page);
  await expect(page.locator('#riSidebar button[data-route="/statistics"]')).toBeVisible();
  await expect(page.locator('#riSidebar [data-nav-parent="library"]'), 'the other groups close').toHaveAttribute('aria-expanded', 'false');
  await page.reload();
  await page.locator('#riSidebar').waitFor({state: 'attached'});
  await expect(page.locator('#riSidebar [data-nav-parent="system"]'), 'a reload shows the same group').toHaveAttribute('aria-expanded', 'true');
  // A direct address opens its group; a page outside every group (Sources) closes them all.
  await page.evaluate(() => { location.hash = '#/settings/security'; });
  await expect(page.locator('#riSidebar [data-nav-parent="settings"]')).toHaveAttribute('aria-expanded', 'true');
  await expect(page.locator('#riSidebar button[data-route="/settings/security"]')).toHaveAttribute('aria-current', 'page');
  await expect(page.locator('#settingsHeading')).toHaveText('Security');
  await page.evaluate(() => { location.hash = '#/sources'; });
  await expect(page.locator('#riSidebar [data-nav-parent][aria-expanded="true"]')).toHaveCount(0);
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
