// The Ask-the-assistant callback panel (resgrid.shifts.scheduleassistant.js, PR #602 review fix D1): the fill form belongs to one draft.
// It is hidden and its member list emptied as soon as a new draft is asked for, and only a successful callback draft shows it again: a
// refused draft (ok: false), an HTTP error and a network failure each replace the old draft with the reason and leave the form hidden, so
// the previous draft's candidates cannot be submitted. The server is stubbed (window.fetch).
//   node Tests/Resgrid.Tests/Web/schedule-assistant-pr602d1.test.cjs   (or through BrowserScriptTests / npm test)
// See browser-launch.cjs for RESGRID_PLAYWRIGHT_PATH and RESGRID_PLAYWRIGHT_CHANNEL.
const assert = require('node:assert/strict');
const path = require('node:path');
const launch = require('./browser-launch.cjs');
const { chromium } = launch.playwright();
const root = path.resolve(__dirname, '../../..');
const script = path.join(root, 'Web/Resgrid.Web/wwwroot/js/app/internal/shifts/resgrid.shifts.scheduleassistant.js');

const texts = JSON.stringify({ working: 'Working', failed: 'The assistant could not be reached.', colRank: '#', colMember: 'Member', colChecks: 'Checks', colReason: 'Reason',
    messageHeading: 'Offer', messageNote: 'Edit before sending.' });

// The partial's callback markup (_Panel.cshtml).
const panel = `
<div class="ibox rgw-schedule-assistant" id="schedule-assistant-callback" data-assistant-kind="callback" data-url="/User/ScheduleAssistant/Callback"
     data-text='${texts}'>
  <form data-role="assistant-form" novalidate>
    <input name="__RequestVerificationToken" type="hidden" value="af-token"><input type="hidden" name="id" value="55" />
    <button type="submit" id="draft">Draft</button>
    <span data-role="assistant-status" role="status"></span>
  </form>
  <div data-role="assistant-result" hidden></div>
  <form method="post" action="/User/ShiftCallbacks/Fill/55" data-role="assistant-fill" hidden>
    <select id="member" name="memberUserId" required="required" data-role="assistant-fill-member"></select>
    <button type="submit" id="fill">Fill</button>
  </form>
</div>`;

const drafted = (name, member) => ({
    ok: true, ai: true, label: 'Drafted', message: 'An open seat needs cover.',
    candidates: [{ rank: 1, name: name, member: member, facts: ['available'], reason: 'Available for the whole window.' }]
});

async function harness(browser) {
    const context = await browser.newContext();
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    await page.setContent(panel);
    await page.evaluate(() => {
        window.calls = [];
        window.fetch = function (url, options) {
            return new Promise(function (resolve, reject) { window.calls.push({ url: url, options: options, resolve: resolve, reject: reject }); });
        };
    });
    await page.addScriptTag({ path: script });
    return { context, page, errors };
}

// Answers request i with a JSON body and status.
async function respond(page, i, body, status) {
    await page.waitForFunction((n) => window.calls.length > n, i);
    await page.evaluate(([n, b, s]) => {
        window.calls[n].resolve({ ok: s >= 200 && s < 300, status: s, json: function () { return Promise.resolve(b); } });
    }, [i, body, status || 200]);
    await page.waitForFunction(() => !document.getElementById('draft').disabled);
}

async function fail(page, i) {
    await page.waitForFunction((n) => window.calls.length > n, i);
    await page.evaluate((n) => window.calls[n].reject(new TypeError('Failed to fetch')), i);
    await page.waitForFunction(() => !document.getElementById('draft').disabled);
}

const fillHidden = (page) => page.evaluate(() => document.querySelector('[data-role="assistant-fill"]').hidden);
const options = (page) => page.evaluate(() => document.getElementById('member').options.length);
const result = (page) => page.evaluate(() => document.querySelector('[data-role="assistant-result"]').textContent);
const status = (page) => page.evaluate(() => document.querySelector('[data-role="assistant-status"]').textContent);

(async () => {
    const browser = await chromium.launch(launch.launchOptions());
    try {
        const { context, page, errors } = await harness(browser);

        // A successful draft shows the fill form with its candidates.
        await page.click('#draft');
        assert.equal((await page.evaluate(() => window.calls[0].url)), '/User/ScheduleAssistant/Callback');
        await respond(page, 0, drafted('Alex Smith', 'u-1'));
        assert.equal(await fillHidden(page), false);
        assert.equal(await page.inputValue('#member'), 'u-1');
        assert.match(await result(page), /Alex Smith/);

        // Asking again hides the form at once, while the request is still out.
        await page.click('#draft');
        await page.waitForFunction(() => window.calls.length === 2);
        assert.equal(await fillHidden(page), true, 'hidden while the new draft is drafted');
        assert.equal(await options(page), 0, 'the old candidates are gone');
        assert.equal(await status(page), 'Working');

        // A refused draft replaces the old one with its reason; the form stays hidden.
        await respond(page, 1, { ok: false, error: 'The vacancy is no longer open.' });
        assert.equal(await fillHidden(page), true);
        assert.equal(await result(page), 'The vacancy is no longer open.');
        assert.equal(await status(page), '');

        // A new success shows it again with the new candidates.
        await page.click('#draft');
        await respond(page, 2, drafted('Blair Jones', 'u-2'));
        assert.equal(await fillHidden(page), false);
        assert.equal(await page.inputValue('#member'), 'u-2');

        // An HTTP error: the old draft and its form are gone, the failure is shown.
        await page.click('#draft');
        await respond(page, 3, {}, 500);
        assert.equal(await fillHidden(page), true);
        assert.equal(await options(page), 0);
        assert.equal(await result(page), 'The assistant could not be reached.');
        assert.doesNotMatch(await result(page), /Blair Jones/);

        // Another success, then a network failure: same.
        await page.click('#draft');
        await respond(page, 4, drafted('Casey Lee', 'u-3'));
        assert.equal(await fillHidden(page), false);
        await page.click('#draft');
        await fail(page, 5);
        assert.equal(await fillHidden(page), true);
        assert.equal(await options(page), 0);
        assert.equal(await result(page), 'The assistant could not be reached.');
        assert.equal(await status(page), '');
        assert.equal(await page.evaluate(() => document.querySelector('[data-role="assistant-result"]').hidden), false);

        // A successful draft with no candidate to fill with keeps the form hidden; the offer message is shown without any AI footer.
        await page.click('#draft');
        await respond(page, 6, { ok: true, ai: false, label: 'Order only', empty: 'Nobody can be called.', candidates: [], message: null, messageAi: true });
        assert.equal(await fillHidden(page), true);
        assert.equal(await page.evaluate(() => document.querySelectorAll('[data-role="assistant-result"] footer').length), 0);

        assert.deepEqual(errors, []);
        await context.close();
    } finally {
        await browser.close();
    }
    console.log('schedule-assistant-pr602d1: ok');
})().catch((error) => {
    console.error(error);
    process.exit(1);
});
