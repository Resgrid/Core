// Shifts workspace walk, W1 pages (shifts plan §5.2–5.3, SM2): the workspace tabs on every Shifts page, the settings hub, and "build a month":
// a supervisor creates a shift in the one-page editor with every day of next month, opens it on the roster board in the 4-week view, puts a
// member on a day with the KEYBOARD only (pick up, arrow, place, "This day only"), takes it back with Undo, then opens the day page, the
// static crews page and the templates page. Runs against a RUNNING web stack; not part of `npm test` / BrowserScriptTests.
//
// Needs:
//   - Resgrid.Web + Resgrid.Web.Services running against a database with a department whose Shifts.Workspace flag is on, at least one
//     department group with members, and the signed-in user a department admin (or a supervisor who may create shifts).
//     The fake-data stack W2 documents works: docker rg-lmsdocs-sql 127.0.0.1:14433 + rg-lmsdocs-redis 127.0.0.1:6420, department 101.
//   - RG_BASE (default http://localhost:5090), PW_LOGIN_USERNAME / PW_LOGIN_PASSWORD (same convention as G:\Resgrid\Testing).
//   - Optional: RG_OUT (screenshots + results.json; default <os tmp>/rg-shift-workspace-walk); RG_WALK_WRITE=1 to really create the shift
//     "Walk month <time>" and place / undo a member (default: open the editor, fill it, do NOT save; pick a member up and cancel with Escape,
//     so the walk changes nothing); RESGRID_AXE_PATH = path to an axe.min.js to also run axe-core on each page (the repo does not ship axe;
//     without it a smaller built-in check runs).
//   - A shift created with RG_WALK_WRITE=1 stays; delete it from Shifts → the shift's row afterwards.
//
//   node walks/shift-workspace.walk.cjs            (from Tests/Resgrid.Tests/Web)
//
// Exit code 0 = every check passed; 1 = a check failed (see results.json); 2 = not configured.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { playwright, launchOptions } = require('../browser-launch.cjs');

const BASE = (process.env.RG_BASE || 'http://localhost:5090').replace(/\/+$/, '');
const OUT = process.env.RG_OUT || path.join(os.tmpdir(), 'rg-shift-workspace-walk');
const WRITE = process.env.RG_WALK_WRITE === '1';
const AXE = process.env.RESGRID_AXE_PATH && fs.existsSync(process.env.RESGRID_AXE_PATH) ? fs.readFileSync(process.env.RESGRID_AXE_PATH, 'utf8') : null;

if (!process.env.PW_LOGIN_USERNAME || !process.env.PW_LOGIN_PASSWORD) {
    console.error('Set PW_LOGIN_USERNAME and PW_LOGIN_PASSWORD (a department admin of a department with Shifts.Workspace on) and RG_BASE. See the header of this file.');
    process.exit(2);
}

fs.mkdirSync(OUT, { recursive: true });
const results = [];
function check(page, name, ok, detail) {
    results.push({ page, name, ok: !!ok, detail: detail === undefined ? '' : detail });
    console.log(`${ok ? 'ok  ' : 'FAIL'} [${page}] ${name}${detail ? ' — ' + (typeof detail === 'string' ? detail : JSON.stringify(detail)) : ''}`);
}

// A small stand-in for axe: named buttons and links, labelled fields, unique ids, no positive tabindex, images with alt. Scoped to the
// selector (the page body under the heading, or an element host) and the shared dialog layer.
async function quickAudit(page, scope) {
    return page.evaluate((selector) => {
        const roots = [...document.querySelectorAll(selector), ...document.querySelectorAll('.rg-shared-layer')].filter(Boolean);
        const issues = [];
        const text = (el) => (el.textContent || '').replace(/\s+/g, ' ').trim();
        const labelled = (el) => {
            if (el.getAttribute('aria-label')) return true;
            const by = el.getAttribute('aria-labelledby');
            if (by && by.split(/\s+/).some((id) => document.getElementById(id) && text(document.getElementById(id)))) return true;
            if (el.id && document.querySelector(`label[for="${CSS.escape(el.id)}"]`)) return true;
            if (el.closest('label')) return true;
            return !!el.getAttribute('title');
        };
        for (const root of roots) {
            for (const el of root.querySelectorAll('button, a[href], [role="button"]')) {
                if (!text(el) && !el.getAttribute('aria-label') && !el.getAttribute('aria-labelledby') && !el.getAttribute('title')) issues.push('unnamed control: ' + el.outerHTML.slice(0, 120));
            }
            for (const el of root.querySelectorAll('input:not([type="hidden"]), select, textarea')) {
                if (!labelled(el)) issues.push('unlabelled field: ' + el.outerHTML.slice(0, 120));
            }
            for (const el of root.querySelectorAll('img')) {
                if (!el.hasAttribute('alt')) issues.push('img without alt: ' + el.outerHTML.slice(0, 120));
            }
            for (const el of root.querySelectorAll('[tabindex]')) {
                if (Number(el.getAttribute('tabindex')) > 0) issues.push('positive tabindex: ' + el.outerHTML.slice(0, 120));
            }
        }
        const ids = new Map();
        for (const el of document.querySelectorAll('[id]')) ids.set(el.id, (ids.get(el.id) || 0) + 1);
        for (const [id, count] of ids) if (count > 1 && roots.some((r) => r.querySelector(`#${CSS.escape(id)}`))) issues.push(`duplicate id "${id}" x${count}`);
        return issues;
    }, scope);
}

async function audit(page, label, scope) {
    const quick = await quickAudit(page, scope);
    check(label, 'built-in accessibility check', quick.length === 0, quick.slice(0, 10));
    if (AXE) {
        await page.addScriptTag({ content: AXE });
        const violations = await page.evaluate(async (selector) => {
            const result = await window.axe.run(document.querySelector(selector) || document, { resultTypes: ['violations'] });
            return result.violations.map((v) => `${v.id} (${v.impact}): ${v.nodes.length} node(s)`);
        }, scope);
        check(label, 'axe-core', violations.length === 0, violations);
    }
}

// Layout guard (mirrors the view tests): one heading, the workspace strip in the heading's navigation slot with exactly one active pill,
// no icon inside a heading button, no colored button row beside the title.
async function layout(page, label) {
    const facts = await page.evaluate(() => {
        const heading = document.querySelectorAll('.page-heading.rgw-page-heading');
        const strip = document.querySelector('.rgw-page-heading .rgw-module-navigation .rgw-shift-workspace-tabs .rgw-module-tabs');
        return {
            headings: heading.length,
            strip: !!strip,
            stripLabel: strip ? strip.getAttribute('aria-label') : null,
            active: strip ? strip.querySelectorAll('li.active').length : 0,
            currentPage: strip ? strip.querySelectorAll('[aria-current="page"]').length : 0,
            headingIcons: [...document.querySelectorAll('.page-heading .btn i.fa, .page-heading .btn i.glyphicon')].length,
            coloredHeadingButtons: [...document.querySelectorAll('.page-heading .rgw-header-actions .btn')]
                .filter((b) => /btn-(success|info|warning|white)\b/.test(b.className)).map((b) => b.textContent.trim()),
            overflow: document.documentElement.scrollWidth - document.documentElement.clientWidth
        };
    });
    check(label, 'one page heading', facts.headings === 1, facts.headings);
    check(label, 'workspace strip in the heading navigation slot', facts.strip && !!facts.stripLabel, facts);
    check(label, 'exactly one active workspace tab', facts.active === 1 && facts.currentPage === 1, `${facts.active} active, ${facts.currentPage} aria-current`);
    check(label, 'heading buttons are text only', facts.headingIcons === 0, facts.headingIcons);
    check(label, 'no colored heading buttons', facts.coloredHeadingButtons.length === 0, facts.coloredHeadingButtons);
    check(label, 'no sideways scroll', facts.overflow <= 1, facts.overflow > 1 ? `${facts.overflow}px` : '');
}

async function shot(page, name) {
    await page.screenshot({ path: path.join(OUT, name + '.png'), fullPage: true });
}

async function open(page, label, url, readySelector) {
    const response = await page.goto(BASE + url, { waitUntil: 'domcontentloaded' });
    const status = response ? response.status() : 0;
    if (/\/Account\/LogOn/i.test(page.url())) { check(label, 'page opens', false, 'redirected to the sign-in page'); return false; }
    check(label, 'page opens', status === 200, `HTTP ${status} ${page.url().replace(BASE, '')}`);
    if (status !== 200) return false;
    if (!readySelector) return true;
    try {
        await page.waitForSelector(readySelector, { timeout: 20000 });
        check(label, 'content renders', true);
        return true;
    } catch (error) {
        check(label, 'content renders', false, (await page.locator('.wrapper-content').first().innerText().catch(() => '')).slice(0, 200));
        return false;
    }
}

function nextMonth() {
    const now = new Date();
    const first = new Date(now.getFullYear(), now.getMonth() + 1, 1);
    const days = new Date(first.getFullYear(), first.getMonth() + 1, 0).getDate();
    const pad = (n) => String(n).padStart(2, '0');
    return Array.from({ length: days }, (_, i) => `${first.getFullYear()}-${pad(first.getMonth() + 1)}-${pad(i + 1)}`);
}

(async () => {
    const { chromium } = playwright();
    const browser = await chromium.launch(launchOptions());
    const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
    const page = await context.newPage();
    const consoleErrors = [];
    const failedCalls = [];
    page.on('console', (message) => { if (message.type() === 'error') consoleErrors.push(message.text()); });
    page.on('pageerror', (error) => consoleErrors.push(String(error)));
    page.on('response', (response) => {
        const url = response.url();
        if ((url.includes('/api/web-bff') || url.includes('/ShiftWorkspace/')) && response.status() >= 400 && response.status() !== 404) failedCalls.push(`${response.status()} ${url.replace(BASE, '')}`);
    });
    const drain = (label) => {
        check(label, 'no script errors', consoleErrors.length === 0, consoleErrors.splice(0).slice(0, 5));
        check(label, 'no failed data calls', failedCalls.length === 0, failedCalls.splice(0).slice(0, 5));
    };

    try {
        await page.goto(BASE + '/Account/LogOn', { waitUntil: 'domcontentloaded' });
        await page.getByPlaceholder('Username').fill(process.env.PW_LOGIN_USERNAME);
        await page.getByPlaceholder('Password').fill(process.env.PW_LOGIN_PASSWORD);
        await page.locator('form[action*="LogOn"] button[type="submit"]').click();
        await page.waitForURL((url) => !/\/Account\/LogOn/i.test(url.pathname), { timeout: 30000 }).catch(() => {});
        check('sign-in', 'signed in', !/\/Account\/LogOn/i.test(page.url()), page.url().replace(BASE, ''));
        consoleErrors.length = 0;

        // 1. The left navigation's Shifts entry opens the workspace (the board for a supervisor).
        await page.goto(BASE + '/User/ShiftWorkspace/Index', { waitUntil: 'domcontentloaded' });
        check('entry', 'supervisor lands on the board', /\/ShiftWorkspace\/Board/i.test(page.url()), page.url().replace(BASE, ''));
        const navLabel = await page.locator('#shifts-module-menu, nav.module-navigation').first().evaluate(() =>
            [...document.querySelectorAll('nav.module-navigation [data-i18n]')].filter((x) => x.getAttribute('data-i18n') === 'nav.shifts').length).catch(() => 0);
        check('entry', 'the Shifts entry is labelled nav.shifts', navLabel >= 1, navLabel);

        // 2. Every Shifts page shows the one workspace strip.
        for (const [label, url] of [
            ['shifts', '/User/Shifts/Index'],
            ['settings hub', '/User/ShiftWorkspace/Settings'],
            ['templates', '/User/ShiftWorkspace/Templates'],
            ['crews', '/User/ShiftWorkspace/Crews'],
            ['rotations', '/User/ShiftRotations/Index'],
            ['my notifications', '/User/ShiftNotifications/Mine'],
            ['sharing', '/User/ShiftSharing/Index'],
            ['calendar', '/User/ShiftSchedule/Calendar']
        ]) {
            if (await open(page, label, url, '.rgw-shift-workspace-tabs')) {
                await layout(page, label);
                await audit(page, label, '.wrapper-content');
                await shot(page, 'tabs-' + label.replace(/\s+/g, '-'));
                drain(label);
            }
        }
        const hubCards = await page.goto(BASE + '/User/ShiftWorkspace/Settings').then(() => page.locator('.rgw-shift-settings-card').count());
        check('settings hub', 'an admin sees the department and personal cards', hubCards >= 8, `${hubCards} card(s)`);

        // 3. Build a month: the editor with a name, times, a group and every day of next month.
        const name = `Walk month ${new Date().toISOString().slice(0, 16).replace('T', ' ')}`;
        let newShiftId = null;
        if (await open(page, 'editor', '/User/ShiftWorkspace/Editor', 'rg-shift-editor form')) {
            await layout(page, 'editor');
            const editor = page.locator('rg-shift-editor');
            await editor.locator('input[id$="-name"]').fill(name);
            await editor.locator('input[type="time"]').fill('07:00');
            await editor.locator('input[id$="-hours"]').fill('24');
            const groupSelect = editor.locator('select').filter({ has: page.locator('option') }).first();
            const groupOptions = await groupSelect.locator('option').count();
            if (groupOptions > 1) await groupSelect.selectOption({ index: 1 });
            const addGroup = editor.getByRole('button', { name: /add group/i });
            if (await addGroup.count()) await addGroup.first().click();

            await editor.getByRole('button', { name: /next month/i }).click();
            const days = nextMonth();
            let pressed = 0;
            for (const day of days) {
                const button = editor.locator(`button[data-day="${day}"]`);
                if (await button.count()) { await button.click(); pressed++; }
            }
            const selected = await editor.locator('button[data-day][aria-pressed="true"]').count();
            check('editor', 'every day of next month is selected', selected === days.length, `${selected} of ${days.length} (${pressed} clicked)`);
            await audit(page, 'editor', 'rg-shift-editor');
            await shot(page, 'editor-month');

            if (WRITE) {
                const saved = page.waitForResponse((r) => /api\/web-bff\/api\/v4\/Shifts\/CreateShift/i.test(r.url()), { timeout: 30000 });
                await editor.getByRole('button', { name: /save shift/i }).click();
                const response = await saved.catch(() => null);
                const body = response ? await response.json().catch(() => null) : null;
                newShiftId = body && body.Data && (body.Data.ShiftId || body.Data.Id) ? Number(body.Data.ShiftId || body.Data.Id) : null;
                check('editor', 'the shift saves with its days', response && response.status() === 200 && !!newShiftId, body ? JSON.stringify(body).slice(0, 200) : 'no response');
                await page.waitForTimeout(1500);
                await shot(page, 'editor-saved');
            }
            drain('editor');
        }

        // 4. The board, 4-week view on next month (the new shift when one was made), keyboard only.
        const first = nextMonth()[0];
        const boardUrl = `/User/ShiftWorkspace/Board?view=4weeks&date=${first}${newShiftId ? `&shiftId=${newShiftId}` : ''}`;
        if (await open(page, 'board', boardUrl, 'rg-shift-roster-board [role="grid"], rg-shift-roster-board .rg-sb-empty')) {
            await layout(page, 'board');
            await audit(page, 'board', 'rg-shift-roster-board');
            await shot(page, 'board-4weeks');

            const poolItem = page.locator('rg-shift-roster-board .rg-sb-pool-item').first();
            if (await poolItem.count()) {
                await poolItem.focus();
                await page.keyboard.press('Enter');
                const live = page.locator('rg-shift-roster-board [aria-live]');
                const pickedText = await live.allInnerTexts().then((x) => x.join(' ')).catch(() => '');
                check('board', 'picking up announces the member', pickedText.trim().length > 0, pickedText.slice(0, 120));
                if (WRITE && newShiftId) {
                    await page.keyboard.press('ArrowRight');
                    await page.keyboard.press('Enter');
                    const dialog = page.locator('.rg-shared-layer [role="dialog"], [role="dialog"]').first();
                    await dialog.waitFor({ timeout: 10000 }).catch(() => {});
                    check('board', 'placing asks This day only / From this day on', await dialog.isVisible().catch(() => false));
                    const assigned = page.waitForResponse((r) => /ShiftBoard\/(AssignMember|MoveMember)/i.test(r.url()), { timeout: 20000 });
                    await dialog.getByRole('button', { name: /apply/i }).click();
                    const response = await assigned.catch(() => null);
                    const body = response ? await response.json().catch(() => null) : null;
                    check('board', 'the member is placed for this day only', response && response.status() === 200 && body && !body.ErrorCode, body ? JSON.stringify({ ErrorCode: body.ErrorCode, RequiresReason: body.RequiresReason }) : 'no response');
                    await shot(page, 'board-placed');
                    const undone = page.waitForResponse((r) => /ShiftBoard\/RemoveMember/i.test(r.url()), { timeout: 20000 });
                    await page.keyboard.press('Control+z');
                    const undo = await undone.catch(() => null);
                    check('board', 'Undo takes the change back', undo && undo.status() === 200, undo ? `HTTP ${undo.status()}` : 'no request');
                } else {
                    await page.keyboard.press('Escape');
                    check('board', 'Escape puts the member back', (await page.locator('rg-shift-roster-board .rg-sb-chip-picked').count()) === 0);
                }
            } else {
                check('board', 'the member pool lists people (needs members in the data)', false, 'no pool item');
            }

            // The day page from the board's first day header link, when there is one.
            const dayLink = page.locator('rg-shift-roster-board a[href*="ShiftWorkspace/Day"]').first();
            if (await dayLink.count()) {
                const href = await dayLink.getAttribute('href');
                if (await open(page, 'day', href.replace(BASE, ''), 'rg-shift-day-view .rg-sb-main, rg-shift-day-view [role="table"], rg-shift-day-view section')) {
                    await layout(page, 'day');
                    await audit(page, 'day', 'rg-shift-day-view');
                    await shot(page, 'day');
                    drain('day');
                }
            }
            drain('board');
        }

        // 5. Phone width: the board and the settings hub reflow.
        await page.setViewportSize({ width: 375, height: 812 });
        for (const [label, url, ready] of [
            ['board 375px', boardUrl, 'rg-shift-roster-board [role="grid"], rg-shift-roster-board .rg-sb-empty'],
            ['settings 375px', '/User/ShiftWorkspace/Settings', '.rgw-shift-settings']
        ]) {
            if (await open(page, label, url, ready)) {
                const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
                check(label, 'no sideways scroll', overflow <= 1, overflow > 1 ? `${overflow}px` : '');
                await shot(page, label.replace(/\s+/g, '-'));
            }
        }
    } catch (error) {
        check('walk', 'walk finished', false, String(error && error.stack ? error.stack : error));
    } finally {
        await browser.close();
    }

    fs.writeFileSync(path.join(OUT, 'results.json'), JSON.stringify(results, null, 2));
    const failed = results.filter((r) => !r.ok);
    console.log(`\n${results.length - failed.length} of ${results.length} checks passed. Screenshots and results.json in ${OUT}`);
    process.exit(failed.length === 0 ? 0 : 1);
})();
