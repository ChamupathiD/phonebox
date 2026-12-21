// AMOLED pure-black disconnect/lock blackout, tap-to-peek, reconnect, and Hold-to-Exit.
const { test, expect } = require('@playwright/test');

async function openPanel(page, displayOverrides = {}, bridge = null) {
  await page.clock.install({ time: new Date('2026-06-01T12:00:00Z') });
  if (bridge) {
    await page.addInitScript((b) => {
      window.__calls = [];
      window.Android = {
        setBrightness: (_k, v) => window.__calls.push(['setBrightness', v]),
        setAmoledBlackout: (_k, on) => window.__calls.push(['setAmoledBlackout', on]),
        reconnectNow: () => window.__calls.push(['reconnectNow']),
        exitApp: () => window.__calls.push(['exitApp']),
        pcs: () => JSON.stringify([{ id: 'abc', name: 'Studio Mac', active: true }]),
        canWake: () => !!b.canWake,
        wakePc: () => { window.__calls.push(['wakePc']); return true; },
        haptic: () => {},
        connectionSettings: () => {},
        minimizePanel: () => {},
        canMinimize: () => true,
      };
    }, bridge);
  }
  await page.goto('/panel/style.css');
  await page.evaluate((display) => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false },
      rules: [],
      shortcuts: [],
      display: { idleReturnSec: 0, ...display },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 'n1', type: 'note', x: 0, y: 0, w: 6, h: 6, options: { text: 'Live stats' } }] }],
    }));
  }, displayOverrides);
  await page.goto('/panel/');
  await expect(page.locator('.w-note').first()).toBeVisible();
}

test('enters pure-black AMOLED blackout after disconnect delay and restores immediately on reconnect', async ({ page }) => {
  await openPanel(page, { blackoutWhenUnreachable: true, blackoutDelaySec: 5 }, { canWake: true });

  // Simulate loss of connection
  await page.route('**/agent/api/state*', (route) => route.abort('failed'));
  await page.clock.runFor(3_000);
  await expect(page.locator('body')).toHaveClass(/(^|\s)offline($|\s)/);
  await expect(page.locator('body')).not.toHaveClass(/(^|\s)amoled-blackout($|\s)/);

  // After 5 seconds disconnected, pure-black AMOLED blackout activates with peek hidden
  await page.clock.runFor(6_000);
  await expect(page.locator('body')).toHaveClass(/(^|\s)amoled-blackout($|\s)/);
  await expect(page.locator('#amoledBlackout')).toBeVisible();
  await expect(page.locator('#amoledPeek')).toBeHidden();

  // Tapping reveals subtle peek pill with Reconnect, Wake, and Hold to exit
  await page.locator('#amoledBlackout').click({ position: { x: 100, y: 100 } });
  await expect(page.locator('#amoledPeek')).toBeVisible();
  await expect(page.locator('#amoledStatus')).toContainText('Studio Mac');
  await expect(page.locator('#amoledReconnect')).toBeVisible();
  await expect(page.locator('#amoledExit')).toBeVisible();

  // Clicking Reconnect calls native bridge.reconnectNow()
  await page.locator('#amoledReconnect').click();
  const calls = await page.evaluate(() => window.__calls);
  expect(calls.some((c) => c[0] === 'reconnectNow')).toBe(true);
  expect(calls.some((c) => c[0] === 'setAmoledBlackout' && c[1] === true)).toBe(true);

  // Peek auto-hides back to 100% pure black after 5 seconds
  await page.clock.runFor(5_500);
  await expect(page.locator('#amoledPeek')).toBeHidden();

  // Host comes back online -> blackout clears immediately
  await page.unroute('**/agent/api/state*');
  await page.clock.runFor(11_000);
  await expect(page.locator('body')).not.toHaveClass(/(^|\s)amoled-blackout($|\s)/);
  await expect(page.locator('#amoledBlackout')).toBeHidden();
});

test('hold-to-exit requires holding and ignores accidental short taps', async ({ page }) => {
  await openPanel(page, { blackoutWhenUnreachable: true, blackoutDelaySec: 3 }, {});

  await page.route('**/agent/api/state*', (route) => route.abort('failed'));
  await page.clock.runFor(7_000);
  await expect(page.locator('body')).toHaveClass(/(^|\s)amoled-blackout($|\s)/);

  await page.locator('#amoledBlackout').click({ position: { x: 100, y: 100 } });
  await expect(page.locator('#amoledExit')).toBeVisible();

  // Short tap must NOT exit
  await page.locator('#amoledExit').dispatchEvent('pointerdown', { button: 0 });
  await page.clock.runFor(400);
  await page.locator('#amoledExit').dispatchEvent('pointerup', { button: 0 });
  let exits = await page.evaluate(() => window.__calls.filter((c) => c[0] === 'exitApp').length);
  expect(exits).toBe(0);

  // Holding 1.5s confirms exit
  await page.locator('#amoledExit').dispatchEvent('pointerdown', { button: 0 });
  await page.clock.runFor(1_500);
  exits = await page.evaluate(() => window.__calls.filter((c) => c[0] === 'exitApp').length);
  expect(exits).toBe(1);
});

test('blacks out immediately when computer reports sessionLocked and restores on unlock', async ({ page }) => {
  await openPanel(page, { blackoutWhenLocked: true }, {});

  // Deliver a locked state frame via onAgentStream
  await page.evaluate(() => {
    window.onAgentStream('open', '{"route":"wifi"}');
    window.onAgentStream('state', JSON.stringify({ ts: Date.now(), sessionLocked: true, rules: [] }));
  });
  await expect(page.locator('body')).toHaveClass(/(^|\s)amoled-blackout($|\s)/);

  // Unlocking clears blackout immediately
  await page.evaluate(() => {
    window.onAgentStream('state', JSON.stringify({ ts: Date.now() + 1000, sessionLocked: false, rules: [] }));
  });
  await expect(page.locator('body')).not.toHaveClass(/(^|\s)amoled-blackout($|\s)/);
});
