// Fork: the "a game opens" rule in Settings > Rules: its preset goes to the user's own Games page, once.
const { test, expect } = require('@playwright/test');

async function open(page, language, rules = []) {
  await page.goto('/panel/style.css');
  await page.evaluate(({ language, rules }) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ display: { language }, rules,
      pages: [{ id: 'home', title: 'Home', widgets: [] }, { id: 'new-page', title: 'Games', widgets: [] }, { id: 'games', title: 'Games', widgets: [] }] }));
  }, { language, rules });
  await page.goto('/settings/#rules');
}

test('the preset adds a rule that goes to the Games page once', async ({ page }) => {
  await open(page, 'es');
  const preset = page.locator('#rulePresets button', { hasText: 'Se abre un juego' });
  await expect(preset.locator('.new-pill.fork')).toHaveCount(1);
  await preset.click();
  const card = page.locator('#ruleList > .rule').first();
  await expect(card.locator('select').first()).toHaveValue('game-opened');
  await expect(card.locator('select').nth(2)).toHaveValue('new-page');
  await expect(card.locator(':scope > .rsentence')).toHaveText(/^Cuando se abre un juego, .*Games.*\.$/);
  await expect(card.locator('.rnot')).toHaveCount(0);
  await expect(card.locator(':scope > label.check')).toHaveCount(0); // no "only while it lasts"
});

test('choosing the condition in a rule drops what an event cannot use', async ({ page }) => {
  await open(page, 'en', [{ id: 'm', name: 'M', enabled: true, when: 'media-playing', forSec: 30, then: 'goto', page: 'home', whileActive: true }]);
  const card = page.locator('#ruleList > .rule').first();
  await card.locator('select').first().selectOption('game-opened');
  await expect(page.getByPlaceholder('any game (or: Hades|Celeste)')).toBeVisible();
  await expect(card.locator(':scope > .rsentence')).toHaveText('When a game opens, switch the phone to “Home”.');
});
