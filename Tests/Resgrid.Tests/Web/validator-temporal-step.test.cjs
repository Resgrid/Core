// jQuery Validation 1.19.0 throws "Step attribute on input type <type> is not supported."
// for temporal inputs (time, datetime-local, date, month, week) inside any validated form,
// even when empty or step="any" (Sentry: /User/RecurringCalls/New).
const assert = require('node:assert/strict');
const path = require('node:path');
const { playwright, launchOptions } = require('./browser-launch.cjs');

const root = path.resolve(__dirname, '../../..');
const wwwroot = rel => path.join(root, 'Web/Resgrid.Web/wwwroot', rel);

async function loadValidationStack(page, { reloadValidationPartial = false } = {}) {
    await page.addScriptTag({ path: wwwroot('lib/jquery/dist/jquery.min.js') });
    await page.addScriptTag({ path: wwwroot('lib/jquery-validate/dist/jquery.validate.min.js') });
    await page.addScriptTag({ path: wwwroot('lib/jquery-validation-unobtrusive/dist/jquery.validate.unobtrusive.min.js') });
    await page.addScriptTag({ path: wwwroot('js/app/resgrid.js') });
    if (reloadValidationPartial) {
        // Mirrors User views that render <partial name="_ValidationScriptsPartial" /> inside @section Scripts,
        // replacing $.validator after resgrid.js loaded and before _UserLayout calls resgrid.init().
        await page.addScriptTag({ path: wwwroot('lib/jquery-validate/dist/jquery.validate.min.js') });
        await page.addScriptTag({ path: wwwroot('lib/jquery-validation-unobtrusive/dist/jquery.validate.unobtrusive.min.js') });
    }
    await page.evaluate(() => {
        resgrid.init();
        $.validator.unobtrusive.parse(document);
    });
}

(async () => {
    const browser = await playwright().chromium.launch(launchOptions());
    try {
        // 1. RecurringCalls form: time input with step="60", dynamically added time row, and post-Times required validation.
        {
            const page = await browser.newPage();
            const errors = [];
            page.on('pageerror', err => errors.push(err.message));

            await page.setContent(`
                <form id="recurringCallForm" method="post" action="javascript:void(0)">
                    <input type="hidden" name="RecurringCallId" value="0" data-val="true" data-val-required="Required" />
                    <div class="form-group">
                        <input type="text" id="Name" name="Name" value="IFT Mercy to Regional" required />
                    </div>
                    <select id="Frequency" name="Frequency"><option value="1" selected>Daily</option></select>
                    <input type="number" id="RepeatInterval" name="RepeatInterval" value="1" min="1" max="52" />
                    <div id="recurringTimes">
                        <div class="recurring-time-row">
                            <input type="time" name="Times" value="08:00" step="60" />
                            <button type="button" class="recurring-remove-time">x</button>
                        </div>
                    </div>
                    <button type="button" id="recurringAddTime">Add</button>
                    <div class="form-group">
                        <input type="date" id="StartsOn" name="StartsOn" value="2026-12-12" required />
                    </div>
                    <button type="submit" id="saveRecurringCall">Save</button>
                </form>
                <template id="recurringTimeTemplate">
                    <div class="recurring-time-row">
                        <input type="time" name="Times" value="" step="60" />
                        <button type="button" class="recurring-remove-time">x</button>
                    </div>
                </template>
            `);

            await loadValidationStack(page);
            await page.evaluate(() => {
                window.resgrid.common = { analytics: { track: () => {} } };
                window.submitted = 0;
                const validator = $('#recurringCallForm').data('validator');
                validator.settings.submitHandler = () => { window.submitted++; };
            });
            await page.addScriptTag({ path: wwwroot('js/app/internal/dispatch/resgrid.dispatch.recurringcalls.js') });

            // Add a second time row and leave it blank (optional) while the first has 08:00.
            await page.click('#recurringAddTime');
            assert.equal(await page.locator('#recurringTimes .recurring-time-row').count(), 2);

            await page.click('#saveRecurringCall');
            assert.deepEqual(errors, [], 'RecurringCalls submit must not throw on time step="60"');
            assert.equal(await page.evaluate(() => window.submitted), 1, 'valid form must reach submitHandler');
            assert.equal(await page.evaluate(() => $('#recurringCallForm').valid()), true);

            // Clearing StartsOn (which follows Times in the DOM) must still be caught by validation.
            await page.fill('#StartsOn', '');
            await page.click('#saveRecurringCall');
            assert.equal(await page.evaluate(() => window.submitted), 1, 'invalid StartsOn must block submit');
            assert.equal(await page.evaluate(() => $('#recurringCallForm').valid()), false);
            assert.deepEqual(errors, [], 'Invalid StartsOn after Times must validate without throwing');
            await page.close();
        }

        // 2. All temporal input types with step attributes (time, datetime-local, date, month, week),
        //    empty optional fields, step="any", and programmatic rules('add', { step: ... }).
        for (const reloadValidationPartial of [false, true]) {
            const page = await browser.newPage();
            const errors = [];
            page.on('pageerror', err => errors.push(err.message));

            await page.setContent(`
                <form id="temporalForm" method="post" action="javascript:void(0)">
                    <input type="hidden" name="Revision" value="0" data-val="true" data-val-required="Required" />
                    <input type="time" id="t1" name="t1" value="08:00" step="60" />
                    <input type="time" id="tProgrammatic" name="tProgrammatic" value="09:15" />
                    <input type="datetime-local" id="dtEmpty" name="dtEmpty" value="" step="0.001" />
                    <input type="datetime-local" id="dtMs" name="dtMs" value="2026-12-12T08:00:15.123" step="0.001" />
                    <input type="datetime-local" id="dtSec" name="dtSec" value="2026-12-12T08:00:15" step="1" required />
                    <input type="datetime-local" id="dtAny" name="dtAny" value="2026-12-12T08:00" step="any" />
                    <input type="date" id="d1" name="d1" value="2026-12-12" step="1" />
                    <input type="month" id="m1" name="m1" value="2026-12" step="1" />
                    <input type="week" id="w1" name="w1" value="2026-W50" step="1" />
                    <button type="submit" id="submitTemporal">Save</button>
                </form>
            `);

            await loadValidationStack(page, { reloadValidationPartial });
            await page.evaluate(() => {
                $('#temporalForm').on('submit', e => e.preventDefault());
                $('#tProgrammatic').rules('add', { step: 60 });
            });

            await page.click('#submitTemporal');
            assert.deepEqual(errors, [], `reload=${reloadValidationPartial}: temporal step inputs must not throw`);
            assert.equal(await page.evaluate(() => $('#temporalForm').valid()), true, `reload=${reloadValidationPartial}: temporal form should be valid`);
            await page.close();
        }

        // 3. Control: numeric, range, and text step validation continues to enforce step rules.
        {
            const page = await browser.newPage();
            const errors = [];
            page.on('pageerror', err => errors.push(err.message));

            await page.setContent(`
                <form id="numericForm" method="post" action="javascript:void(0)">
                    <input type="hidden" name="Id" value="1" data-val="true" data-val-required="Required" />
                    <input type="number" id="hours" name="hours" step="0.25" value="1.30" />
                    <input type="range" id="slider" name="slider" min="0" max="100" step="5" value="10" />
                    <input type="text" id="mult" name="mult" step="5" value="7" />
                    <button type="submit" id="submitNumeric">Save</button>
                </form>
            `);

            await loadValidationStack(page);
            await page.evaluate(() => {
                $('#numericForm').on('submit', e => e.preventDefault());
            });

            assert.equal(await page.evaluate(() => $('#hours').valid()), false, 'number step="0.25" must reject 1.30');
            await page.fill('#hours', '1.25');
            assert.equal(await page.evaluate(() => $('#hours').valid()), true, 'number step="0.25" must accept 1.25');

            assert.equal(await page.evaluate(() => $('#slider').valid()), true, 'range step="5" must accept 10');

            assert.equal(await page.evaluate(() => $('#mult').valid()), false, 'text step="5" must reject 7');
            await page.fill('#mult', '10');
            assert.equal(await page.evaluate(() => $('#mult').valid()), true, 'text step="5" must accept 10');

            assert.equal(await page.evaluate(() => $('#numericForm').valid()), true);
            assert.deepEqual(errors, []);
            await page.close();
        }

        console.log('validator-temporal-step: ok');
    } finally {
        await browser.close();
    }
})().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
