// The case flow builder in the protocol editor (resgrid.protocols.caseflow.js): a saved draft can hold any step key, since keys are
// checked only when the draft is submitted, so a key must never become markup when a colleague opens the draft.
//   node Tests/Resgrid.Tests/Web/caseflow-builder.test.cjs   (or through BrowserScriptTests / npm test)
// See browser-launch.cjs for RESGRID_PLAYWRIGHT_PATH and RESGRID_PLAYWRIGHT_CHANNEL.
const assert = require('node:assert/strict');
const path = require('node:path');
const launch = require('./browser-launch.cjs');
const { chromium } = launch.playwright();
const root = path.resolve(__dirname, '../../..');
const web = path.join(root, 'Web/Resgrid.Web/wwwroot');

(async () => {
    const browser = await chromium.launch(launch.launchOptions());
    try {
        const page = await browser.newPage();
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));
        await page.setContent('<script type="application/json" id="caseFlowData">{}</script><input type="hidden" id="DecisionGraphJson">' +
            '<div id="caseFlowSteps"></div><p id="caseFlowEmpty"></p><div id="caseFlowProblems"></div>');
        const key = 'x"><img class="injected" src="x" onerror="window.injected=true">';
        const next = null;
        await page.evaluate(graph => { document.getElementById('DecisionGraphJson').value = JSON.stringify(graph); }, { nodes: [
            { key: 'q1', kind: 1, root: true, stage: 1, questionType: 1, text: 'Breathing?', answers: [{ key: 'yes', next }, { key: 'no', next }] },
            { key, kind: 1, stage: 1, questionType: 3, text: 'Age?', answers: [{ key: 'a1', label: 'Adult', next }, { key: 'a2', label: 'Child', next }] },
            { key: key + '2', kind: 1, stage: 1, questionType: 4, text: 'Where?', next },
            { key: key + '3', kind: 2, text: 'Stay on the line', next },
            { key: key + '4', kind: 3, determinant: '6-D-1' }
        ] });
        await page.addScriptTag({ path: path.join(web, 'lib/jquery/dist/jquery.min.js') });
        await page.addScriptTag({ path: path.join(web, 'js/app/resgrid.js') });
        await page.addScriptTag({ path: path.join(web, 'js/app/internal/protocols/resgrid.protocols.caseflow.js') });

        await page.waitForFunction(() => document.querySelectorAll('.caseflow-step').length === 5);
        await page.waitForTimeout(200); // an injected image would report its failed load by now
        assert.equal(await page.locator('.injected').count(), 0, 'a step key never becomes an element');
        assert.equal(await page.evaluate(() => window.injected), undefined, 'and never runs a script');
        assert.equal(await page.evaluate(k => !!document.getElementById('cf-' + k + '-a0-label'), key), true, 'the key is kept as plain text in the ids');
        assert.equal(await page.evaluate(() => [...document.querySelectorAll('#caseFlowSteps label[for]')].every(l => l.control)), true, 'every label still names its field');
        assert.deepEqual(errors, []);

        console.log('caseflow-builder: all checks passed');
    } finally {
        await browser.close();
    }
})().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
