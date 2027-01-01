// The manga details view (Add new and Library): one layout with a cover column and tabs, plain-text content,
// and the browser's Back button returning to the list. The test instance has an empty catalogue, so the list and
// the entry are answered here (page.route); every other request goes to the test host as usual.
const {test, expect, signIn, expectNoHorizontalScroll, expectTouchTargets, expectContrast, expectNoErrors, captureScreenshot} = require('./fixtures');

const PIXEL = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==', 'base64');
const SUMMARY = 'A hunter wakes in a world that forgot her name.\n\nShe keeps a ledger of every promise made to her, and the ledger is long. '
  + 'Each volume follows one entry of that ledger to its end, through the border towns, the drowned archive and the court of the patient king. '.repeat(4)
  + '\n\n___\n**Additional Links:**\n- [Official site](https://example.invalid/official)\n- [Raw](https://example.invalid/raw)';

function entry(id) {
  return {
    id, canonical_id: id, preferred_title: 'The Ledger of Promises ' + id, status_label: 'Ongoing', match_count: 1,
    author: 'Crystal Blitz', artist: 'Mothman', description: SUMMARY, manual_preferred_title: null,
    titles: [
      {title: 'The Ledger of Promises ' + id, title_type: 'matched-alias'}, {title: 'Yakusoku no Daichou', title_type: 'description-alias'},
      {title: 'yakusoku no  daichou', title_type: 'matched-alias'}, {title: 'Promise Ledger', title_type: 'manual'}, {title: 'Yakusoku no Daichou', title_type: 'source'},
    ],
    matches: [{source_id: '11', source_name: 'Example Source', source_lang: 'en', source_title: 'The Ledger of Promises', source_manga_id: 7, confidence: 0.97, locked: 0,
      real_url: 'https://example.invalid/manga/7', chapter_count: 12, latest_chapter: 12, description: '**Bold** start. See [the site](https://example.invalid/site).'}],
    source_variants: [{source_id: '11', source_name: 'Example Source', source_lang: 'en', source_title: 'The Ledger of Promises (colour)', source_manga_id: 8, confidence: 0.95,
      real_url: 'https://example.invalid/manga/8', description: ''}],
    identities: [{provider: 'anilist', provider_name: 'AniList', external_id: '50066', external_url: 'https://example.invalid/anilist/50066', confidence: 0.98, identity_scope: 'work'}],
  };
}
const listItem = id => ({id, preferred_title: 'The Ledger of Promises ' + id, status_label: 'Ongoing', match_count: 1, description: SUMMARY, sources: ['Example Source'], cover_cached: true, thumbnail_url: '/api/v1/covers/' + id});
const IDS = Array.from({length: 40}, (_, index) => 101 + index);

async function answerCatalogue(page) {
  const json = body => ({status: 200, contentType: 'application/json', body: JSON.stringify(body)});
  await page.route(/\/api\/v1\/covers\/\d+/, route => route.fulfill({status: 200, contentType: 'image/png', body: PIXEL}));
  await page.route(/\/api\/v1\/catalogue\/browse\?/, route => route.fulfill(json({items: IDS.map(listItem), page_size: 50, has_next_page: false, persistent_cache: true})));
  await page.route(/\/api\/v1\/library\?/, route => route.fulfill(json({entries: IDS.map(id => ({...listItem(id), source_count: 1, library_stats: {}, observation: {}})), sources: [], matches: [], total: IDS.length, next_cursor: '', subscription: {ok: true}})));
  await page.route(/\/api\/v1\/catalogue\/entries\/(\d+)$/, route => route.fulfill(json(entry(Number(/(\d+)$/.exec(new URL(route.request().url()).pathname)[1])))));
  await page.route(/\/api\/v1\/entries\/\d+\/tags$/, route => route.fulfill(json({metadata_basis: 'saved', gallery: [], tags: [
    {id: 1, namespace: 'tag', name: 'Action'}, {id: 2, namespace: 'general', name: 'Mystery'}, {id: 3, namespace: 'artist', name: 'Mothman'}, {id: 4, namespace: 'author', name: 'Crystal Blitz'}]})));
  await page.route(/\/api\/v1\/entries\/\d+\/chapters$/, route => route.fulfill(json({items: [{id: 900, display_name: 'Chapter 12', serving_source_name: 'Example Source', candidate_count: 1, serving_source_entry_title: 'The Ledger of Promises'}]})));
  await page.route(/\/api\/v1\/entries\/\d+\/history$/, route => route.fulfill(json({history: []})));
}

async function expectDetails(page, root, title) {
  await expect(root.locator('[data-entry-title]'), 'the details show the entry').toHaveText(title);
  await expect(root.locator('h2'), 'the title is shown once').toHaveCount(1);
  await expect(root.getByRole('button', {name: 'Back to results'})).toBeVisible();
  const tabs = root.getByRole('tab');
  await expect(tabs).toHaveText(['Overview', 'Chapters', 'Sources', 'Titles', 'History']);
  await expect(root.getByRole('tab', {selected: true})).toHaveText('Overview');
  await expect(root.getByRole('tabpanel')).toHaveCount(1);
  // One primary action, Refresh and a More menu; facts without raw counters.
  await expect(root.locator('.entryActions > button.primaryAction')).toHaveText('Library & serving profile');
  await expect(root.locator('.entryActions > button')).toHaveCount(2);
  await expect(root.locator('.entryFacts')).toContainText('1 source · 1 additional record');
  await expect(root.locator('.entryFacts')).toContainText('Crystal Blitz');
  await expect(root.locator('.entryId')).toHaveText(/^ID \d+$/);
  // Plain text: no Markdown marks, no link addresses, no raw tag prefixes; creators are facts, not tags.
  const description = root.locator('[data-inspector-description]');
  await expect(description).toContainText('Additional Links:');
  await expect(description).toContainText('Official site');
  for (const raw of ['**', '___', 'example.invalid', '](']) await expect(description, 'no raw Markdown: ' + raw).not.toContainText(raw);
  await expect(root.locator('.entryTagMetadata .titleChip')).toHaveText(['Action', 'Mystery']);
  await expect(root.locator('.metadataIdentity')).toContainText('AniList 98% confidence');
  // The long description is clamped and can be opened.
  const more = root.locator('[data-description-toggle]');
  await expect(more).toHaveText('Show more');
  const clamped = (await description.boundingBox()).height;
  await more.click();
  await expect(more).toHaveText('Show less');
  expect((await description.boundingBox()).height, 'Show more opens the whole description').toBeGreaterThan(clamped);
  await more.click();
}

test('Add new: details are their own view with tabs, and Back returns to the list', async ({page, theme, problems, sizeName}) => {
  await answerCatalogue(page);
  await signIn(page, theme);
  await page.goto('/#/add');
  const cards = page.locator('#browseGrid .browseCard');
  await expect(cards).toHaveCount(IDS.length);
  await page.locator('#browseSearch').fill('ledger');
  const card = page.locator('#browseGrid .browseCard[data-entry-id="130"]');
  await card.scrollIntoViewIfNeeded();
  const listScroll = await page.evaluate(() => Math.round(scrollY));
  const entriesBefore = await page.evaluate(() => history.length);
  await card.click();

  const root = page.locator('#browseInspectorBody');
  await expectDetails(page, root, 'The Ledger of Promises 130');
  // The list's own controls are gone while the details are open.
  for (const id of ['browseSearch', 'runBrowse', 'browsePageSize', 'browsePrev', 'browseNext', 'browseGrid']) await expect(page.locator('#' + id), id + ' is hidden behind the details').toBeHidden();
  expect(await page.evaluate(() => history.length), 'opening details adds one history entry').toBe(entriesBefore + 1);

  // Tabs: click, then arrow keys; chapters load when their tab opens; each distinct title once.
  await root.getByRole('tab', {name: 'Chapters'}).click();
  await expect(root.getByRole('tabpanel')).toContainText('Chapter 12');
  await page.keyboard.press('ArrowRight');
  await expect(root.getByRole('tab', {selected: true})).toHaveText('Sources');
  await expect(root.getByRole('tab', {name: 'Sources'})).toBeFocused();
  await expect(root.getByRole('tabpanel')).toContainText('Bold start. See the site.');
  await page.keyboard.press('ArrowRight');
  await expect(root.locator('.entryTitleList li')).toHaveText(['The Ledger of Promises 130 main', 'Promise Ledger manual', 'Yakusoku no Daichou']);
  await root.locator('#browseMainTitle').fill('A draft title');
  // The More menu holds the remaining actions.
  await root.locator('.entryMoreMenu > summary').click();
  await expect(root.locator('.entryMoreMenu .menuContent button')).toHaveText(['Open in WebView', 'Open in matrix']);
  await page.keyboard.press('Escape');
  await expect(root.locator('.entryMoreMenu')).not.toHaveAttribute('open', '');
  await expect(root, 'Escape closed the menu, not the details').toBeVisible();

  await expectNoHorizontalScroll(page, 'Add new details');
  await expectTouchTargets(page, 'Add new details');
  await expectContrast(page, 'Add new details');
  await captureScreenshot(page, 'details-add-new-' + sizeName);

  // Back: the list at the same place, its search text intact. Forward: the details on the tab that was open.
  await page.goBack();
  await expect(page.locator('#browseInspectorBackdrop')).toBeHidden();
  await expect(cards).toHaveCount(IDS.length);
  await expect(page.locator('#browseSearch')).toHaveValue('ledger');
  expect(new URL(page.url()).hash).toBe('#/add');
  await expect.poll(() => page.evaluate(() => Math.round(scrollY)), {message: 'the list is where it was'}).toBeGreaterThanOrEqual(Math.max(0, listScroll - 4));
  expect(Math.abs(await page.evaluate(() => Math.round(scrollY)) - listScroll), 'the list is where it was').toBeLessThanOrEqual(4);
  await page.goForward();
  await expect(root.locator('[data-entry-title]')).toHaveText('The Ledger of Promises 130');
  await expect(root.getByRole('tab', {selected: true})).toHaveText('Titles');

  // "Back to results" and Escape are the same step back: history does not grow when details are opened again.
  await root.getByRole('button', {name: 'Back to results'}).click();
  await expect(page.locator('#browseInspectorBackdrop')).toBeHidden();
  await page.locator('#browseGrid .browseCard[data-entry-id="131"]').click();
  await expect(root.locator('[data-entry-title]')).toHaveText('The Ledger of Promises 131');
  expect(await page.evaluate(() => history.length), 'closing and reopening does not pile up history entries').toBe(entriesBefore + 1);
  await page.keyboard.press('Escape');
  await expect(page.locator('#browseInspectorBackdrop')).toBeHidden();
  await expect(cards.first()).toBeVisible();

  // A reload on the details entry reopens it, and Back still returns to the list.
  await page.locator('#browseGrid .browseCard[data-entry-id="131"]').click();
  await expect(root.locator('[data-entry-title]')).toHaveText('The Ledger of Promises 131');
  await page.reload();
  await expect(root.locator('[data-entry-title]'), 'the entry is open again after a reload').toHaveText('The Ledger of Promises 131');
  await page.goBack();
  await expect(page.locator('#browseInspectorBackdrop')).toBeHidden();
  await expect(cards).toHaveCount(IDS.length);
  expectNoErrors(problems, 'Add new details');
});

test('Library: the same details layout, with its own actions, and Back returns to the list', async ({page, theme, problems, sizeName}) => {
  await answerCatalogue(page);
  await signIn(page, theme);
  await page.goto('/#/series');
  const entries = page.locator('#subbed [data-library-entry]');
  await expect(entries.first()).toBeVisible();
  await page.locator('#subbed [data-library-entry="105"]').first().click();

  const root = page.locator('#subbedInspector');
  await expectDetails(page, root, 'The Ledger of Promises 105');
  for (const id of ['subbedSearch', 'riLibraryGrid', 'riLibraryNext', 'riLibraryPageSize']) await expect(page.locator('#' + id), id + ' is hidden behind the details').toBeHidden();
  // Every action of the old toolbar is still there: danger items last in the More menu, title tools on the Titles tab.
  await root.locator('.entryMoreMenu > summary').click();
  await expect(root.locator('.entryMoreMenu .menuContent button')).toHaveText(['Open in WebView', 'Find missing + extra source records', 'Redo automation', 'Delete entry']);
  await root.locator('.entryMoreMenu > summary').click();
  await root.getByRole('tab', {name: 'Sources'}).click();
  for (const name of ['Check chapters', 'Open in WebView', 'Edit matches', 'Clear primary', 'Use as primary', 'Remove']) await expect(root.getByRole('tabpanel').getByRole('button', {name, exact: true}).first()).toBeVisible();
  await root.getByRole('tab', {name: 'Titles'}).click();
  for (const name of ['Set main title', 'Add title', 'Remove manual titles']) await expect(root.getByRole('tabpanel').getByRole('button', {name, exact: true})).toBeVisible();
  await root.getByRole('tab', {name: 'History'}).click();
  await expect(root.getByRole('tabpanel')).toContainText('No chapter has been served yet.');

  await expectNoHorizontalScroll(page, 'Library details');
  await expectTouchTargets(page, 'Library details');
  await expectContrast(page, 'Library details');
  await captureScreenshot(page, 'details-library-' + sizeName);

  await page.goBack();
  await expect(root).toBeHidden();
  await expect(entries.first()).toBeVisible();
  expect(new URL(page.url()).hash).toBe('#/series');
  await page.goForward();
  await expect(root.locator('[data-entry-title]')).toHaveText('The Ledger of Promises 105');
  await expect(root.getByRole('tab', {selected: true})).toHaveText('History');
  expectNoErrors(problems, 'Library details');
});
