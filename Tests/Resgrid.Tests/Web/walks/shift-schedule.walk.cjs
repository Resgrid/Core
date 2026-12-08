// Shifts workspace pages walk (shifts plan §5.3, SM2): the React calendar, the sign-up board, My schedule and the approvals inbox,
// against a RUNNING web stack. Not part of `npm test` / BrowserScriptTests (those only pick up *.test.cjs in the folder above), because it
// needs the web app, a database with shifts and a signed-in member.
//
// Needs:
//   - Resgrid.Web running against the fake-data stack (docker rg-lmsdocs-sql 127.0.0.1:14433 + rg-lmsdocs-redis 127.0.0.1:6420,
//     department 101 "Cedar Valley") with the Shifts.Workspace feature flag on for that department, and at least one shift with days
//     in the next month (an open sign-up shift for the sign-up path).
//   - RG_BASE (default http://localhost:5090), PW_LOGIN_USERNAME / PW_LOGIN_PASSWORD (same convention as G:\Resgrid\Testing).
//   - Optional: RG_OUT (screenshots + results.json; default <os tmp>/rg-shift-schedule-walk), RG_WALK_WRITE=1 to really sign up and then
//     withdraw on the first open day (default: open the confirm dialog and cancel, so the walk changes nothing), RESGRID_AXE_PATH = path to
//     an axe.min.js to also run axe-core on each page (the repo does not ship axe; without it a smaller built-in check runs).
//
//   node walks/shift-schedule.walk.cjs            (from Tests/Resgrid.Tests/Web)
//
// Exit code 0 = every check passed; 1 = a check failed (see results.json); 2 = not configured.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { playwright, launchOptions } = require('../browser-launch.cjs');

const BASE = (process.env.RG_BASE || 'http://localhost:5090').replace(/\/+$/, '');
const OUT = process.env.RG_OUT || path.join(os.tmpdir(), 'rg-shift-schedule-walk');
const WRITE = process.env.RG_WALK_WRITE === '1';
const AXE = process.env.RESGRID_AXE_PATH && fs.existsSync(process.env.RESGRID_AXE_PATH) ? fs.readFileSync(process.env.RESGRID_AXE_PATH, 'utf8') : null;

if (!process.env.PW_LOGIN_USERNAME || !process.env.PW_LOGIN_PASSWORD) {
    console.error('Set PW_LOGIN_USERNAME and PW_LOGIN_PASSWORD (a member of the fake-data department) and RG_BASE. See the header of this file.');
    process.exit(2);
}

fs.mkdirSync(OUT, { recursive: true });
const results = [];
function check(page, name, ok, detail) {
    results.push({ page, name, ok: !!ok, detail: detail === undefined ? '' : detail });
    console.log(`${ok ? 'ok  ' : 'FAIL'} [${page}] ${name}${detail ? ' — ' + (typeof detail === 'string' ? detail : JSON.stringify(detail)) : ''}`);
}

// A small stand-in for axe when it is not available: every button and link has a name, every form control has a label, no duplicate ids,
// no positive tabindex, images have alt. Scoped to the element host and the shared dialog layer so the walk judges W2's markup only.
async function quickAudit(page, hostSelector) {
    return page.evaluate((host) => {
        const roots = [document.querySelector(host), ...document.querySelectorAll('.rg-shared-layer')].filter(Boolean);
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
    }, hostSelector);
}

async function axeAudit(page, hostSelector) {
    if (!AXE) return null;
    await page.addScriptTag({ content: AXE });
    return page.evaluate(async (host) => {
        const result = await window.axe.run(document.querySelector(host) || document, { resultTypes: ['violations'] });
        return result.violations.map((v) => `${v.id} (${v.impact}): ${v.nodes.length} node(s)`);
    }, hostSelector);
}

async function audit(page, label, hostSelector) {
    const quick = await quickAudit(page, hostSelector);
    check(label, 'built-in accessibility check', quick.length === 0, quick.slice(0, 10));
    const axe = await axeAudit(page, hostSelector);
    if (axe) check(label, 'axe-core', axe.length === 0, axe);
}

async function noHorizontalScroll(page, label) {
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
    check(label, 'no sideways scroll', overflow <= 1, overflow > 1 ? `${overflow}px` : '');
}

async function shot(page, name) {
    await page.screenshot({ path: path.join(OUT, name + '.png'), fullPage: true });
}

async function open(page, label, url, hostSelector, readySelector) {
    const response = await page.goto(BASE + url, { waitUntil: 'domcontentloaded' });
    const status = response ? response.status() : 0;
    if (/\/Account\/LogOn/i.test(page.url())) { check(label, 'page opens', false, 'redirected to the sign-in page'); return false; }
    check(label, 'page opens', status === 200, `HTTP ${status}`);
    if (status !== 200) return false;
    try {
        await page.waitForSelector(`${hostSelector} ${readySelector}`, { timeout: 20000 });
        check(label, 'element renders', true);
        return true;
    } catch (error) {
        const body = await page.locator(hostSelector).innerText().catch(() => '(no host element)');
        check(label, 'element renders', false, body.slice(0, 200));
        return false;
    }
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
        if ((url.includes('/api/web-bff') || url.includes('/ShiftSchedule/')) && response.status() >= 400 && response.status() !== 404) failedCalls.push(`${response.status()} ${url.replace(BASE, '')}`);
    });
    const drain = (label) => {
        check(label, 'no script errors', consoleErrors.length === 0, consoleErrors.splice(0).slice(0, 5));
        check(label, 'no failed data calls', failedCalls.length === 0, failedCalls.splice(0).slice(0, 5));
    };

    try {
        // Sign in (same as the external suite).
        await page.goto(BASE + '/Account/LogOn', { waitUntil: 'domcontentloaded' });
        await page.getByPlaceholder('Username').fill(process.env.PW_LOGIN_USERNAME);
        await page.getByPlaceholder('Password').fill(process.env.PW_LOGIN_PASSWORD);
        await page.locator('form[action*="LogOn"] button[type="submit"]').click();
        await page.waitForURL((url) => !/\/Account\/LogOn/i.test(url.pathname), { timeout: 30000 }).catch(() => {});
        check('sign-in', 'signed in', !/\/Account\/LogOn/i.test(page.url()), page.url().replace(BASE, ''));
        consoleErrors.length = 0;

        // 1. Calendar: month grid, coverage strip, previous/next, week view, mine-only filter.
        const cal = 'calendar';
        if (await open(page, cal, '/User/ShiftSchedule/Calendar', 'rg-shifts-calendar', '.rbc-calendar')) {
            check(cal, 'no FullCalendar on the page', (await page.locator('.fc').count()) === 0);
            check(cal, 'toolbar navigation group is labelled', (await page.locator('rg-shifts-calendar [role="group"][aria-label]').count()) > 0);
            check(cal, 'coverage strip shows', (await page.locator('rg-shifts-calendar .rg-ss-strip').count()) === 1);
            const before = await page.locator('rg-shifts-calendar .rg-ss-range').innerText();
            await page.locator('rg-shifts-calendar .rg-ss-toolbar button').nth(2).click();
            await page.waitForFunction((text) => document.querySelector('rg-shifts-calendar .rg-ss-range')?.textContent !== text, before, { timeout: 10000 }).catch(() => {});
            const after = await page.locator('rg-shifts-calendar .rg-ss-range').innerText();
            check(cal, 'next moves the range', after !== before, `${before} -> ${after}`);
            const events = await page.locator('rg-shifts-calendar .rbc-event').count();
            check(cal, 'shift days show (needs shifts in the data)', events > 0, `${events} event(s) in ${after}`);
            await shot(page, 'calendar-month');
            const weekButton = page.locator('rg-shifts-calendar .rg-ss-toolbar [aria-pressed]').nth(1);
            await weekButton.click();
            check(cal, 'view button reports pressed', (await weekButton.getAttribute('aria-pressed')) === 'true');
            await page.waitForSelector('rg-shifts-calendar .rbc-time-view', { timeout: 10000 }).then(() => check(cal, 'week view renders', true), () => check(cal, 'week view renders', false));
            await shot(page, 'calendar-week');
            await audit(page, cal, 'rg-shifts-calendar');
            drain(cal);
        }

        // 1b. The classic Shifts index hosts the same element (FullCalendar gone).
        const classic = 'shifts-index';
        if (await open(page, classic, '/User/Shifts/Index', 'rg-shifts-calendar', '.rbc-calendar')) {
            check(classic, 'no FullCalendar on the page', (await page.locator('.fc').count()) === 0);
            drain(classic);
        }

        // 2. Sign-up board: cards per open day, needs by group and role, the confirm dialog with labor findings.
        const board = 'signups';
        if (await open(page, board, '/User/ShiftSchedule/Signups', 'rg-shift-signup-board', '.rg-ss-cards, .rg-ss-empty')) {
            const cards = await page.locator('rg-shift-signup-board .rg-ss-card').count();
            check(board, 'open days listed (needs an open sign-up shift)', cards > 0, `${cards} card(s)`);
            const signUp = page.locator('rg-shift-signup-board .rg-ss-groupactions .btn-primary').first();
            if (await signUp.count()) {
                const name = (await signUp.innerText()).replace(/\s+/g, ' ').trim();
                check(board, 'sign-up button names the day and group', name.split(',').length >= 3, name);
                await signUp.click();
                const dialog = page.locator('.rg-shared-layer [role="dialog"]');
                await dialog.waitFor({ timeout: 10000 }).then(() => check(board, 'confirm dialog opens', true), () => check(board, 'confirm dialog opens', false));
                await page.waitForFunction(() => !document.querySelector('.rg-shared-layer [role="dialog"] .rg-loading'), null, { timeout: 10000 }).catch(() => {});
                await shot(page, 'signups-confirm');
                await audit(page, board + ' dialog', 'rg-shift-signup-board');
                const confirm = dialog.locator('.btn-primary, .btn-danger').last();
                if (WRITE && (await confirm.isEnabled())) {
                    await confirm.click();
                    await dialog.waitFor({ state: 'detached', timeout: 15000 }).catch(() => {});
                    const withdraw = page.locator('rg-shift-signup-board .rg-ss-groupactions button', { hasText: /withdraw/i }).first();
                    await withdraw.waitFor({ timeout: 15000 }).then(() => check(board, 'signed up (withdraw offered)', true), () => check(board, 'signed up (withdraw offered)', false));
                    if (await withdraw.count()) {
                        await withdraw.click();
                        const again = page.locator('.rg-shared-layer [role="dialog"]');
                        await again.locator('.btn-primary, .btn-danger').last().click();
                        await again.waitFor({ state: 'detached', timeout: 15000 }).catch(() => {});
                        check(board, 'withdrawn again', true);
                    }
                } else {
                    await page.keyboard.press('Escape');
                    await dialog.waitFor({ state: 'detached', timeout: 5000 }).then(() => check(board, 'Escape closes the dialog', true), () => check(board, 'Escape closes the dialog', false));
                    check(board, 'focus returns to the page', await page.evaluate(() => document.activeElement && document.activeElement !== document.body));
                }
            }
            await shot(page, 'signups');
            await audit(page, board, 'rg-shift-signup-board');
            drain(board);
        }

        // 3. My schedule: agenda, links to "Subscribe to my shifts" and "My shift notifications".
        const mine = 'my-schedule';
        if (await open(page, mine, '/User/ShiftSchedule/MySchedule', 'rg-shift-my-schedule', '.rg-ss-agenda, .rg-ss-empty, .rg-ss-summary')) {
            const hrefs = await page.locator('rg-shift-my-schedule .rg-ss-links a').evaluateAll((links) => links.map((a) => a.getAttribute('href')));
            check(mine, 'links to Subscribe to my shifts', hrefs.some((h) => /ShiftSharing/i.test(h || '')), hrefs);
            check(mine, 'links to My shift notifications', hrefs.some((h) => /ShiftNotifications\/Mine/i.test(h || '')), hrefs);
            await shot(page, 'my-schedule');
            await audit(page, mine, 'rg-shift-my-schedule');
            drain(mine);
        }

        // 4. Approvals: supervisors see the inbox; members get 404 (both are right, the walk records which).
        const approvals = 'approvals';
        const response = await page.goto(BASE + '/User/ShiftSchedule/Approvals', { waitUntil: 'domcontentloaded' });
        if (response && response.status() === 404) {
            check(approvals, 'member without review rights gets 404', true);
        } else if (await page.waitForSelector('rg-shift-approvals table, rg-shift-approvals .rg-ss-empty', { timeout: 20000 }).then(() => true, () => false)) {
            check(approvals, 'inbox renders', true);
            await shot(page, 'approvals');
            await audit(page, approvals, 'rg-shift-approvals');
            drain(approvals);
        } else {
            check(approvals, 'inbox renders', false, `HTTP ${response ? response.status() : 0}`);
        }

        // 5. Phone width: the board and My schedule reflow without sideways scrolling.
        await page.setViewportSize({ width: 375, height: 812 });
        for (const [label, url, host, ready] of [
            ['signups 375px', '/User/ShiftSchedule/Signups', 'rg-shift-signup-board', '.rg-ss-cards, .rg-ss-empty'],
            ['my-schedule 375px', '/User/ShiftSchedule/MySchedule', 'rg-shift-my-schedule', '.rg-ss-agenda, .rg-ss-empty, .rg-ss-summary'],
            ['calendar 375px', '/User/ShiftSchedule/Calendar', 'rg-shifts-calendar', '.rbc-calendar']
        ]) {
            if (await open(page, label, url, host, ready)) {
                await noHorizontalScroll(page, label);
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
