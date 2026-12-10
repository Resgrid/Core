const assert = require('node:assert/strict');
const path = require('node:path');
const { playwright, launchOptions } = require('./browser-launch.cjs');

(async () => {
    const browser = await playwright().chromium.launch(launchOptions());
    try {
        const page = await browser.newPage();
        await page.setContent(`<form>
            <ol id="categoryApprovers"></ol>
            <template id="approvalStep"><li>
                <select name="Approvers" required>
                    <option value=""></option><option value="r:1">Role</option><option value="u:2">Member</option>
                </select>
                <button type="button" data-step="up">Up</button>
                <button type="button" data-step="down">Down</button>
                <button type="button" data-step="remove">Remove</button>
            </li></template>
            <button type="button" id="addApprovalStep">Add</button>
        </form>`);
        await page.addScriptTag({ path: path.resolve(__dirname, '../../../Web/Resgrid.Web/wwwroot/js/app/internal/protocols/resgrid.protocols.categories.js') });
        const add = page.locator('#addApprovalStep');
        const rows = page.locator('li');
        const order = () => page.locator('form').evaluate(form => new FormData(form).getAll('Approvers'));
        await add.click();
        await rows.first().locator('select').selectOption('r:1');
        await add.click();
        assert.equal(await page.locator('form').evaluate(form => form.checkValidity()), false);
        await rows.last().locator('select').selectOption('u:2');
        await rows.last().getByText('Up').click();
        assert.deepEqual(await order(), ['u:2', 'r:1']);
        await rows.first().getByText('Down').click();
        assert.deepEqual(await order(), ['r:1', 'u:2']);
        await rows.first().getByText('Remove').click();
        assert.deepEqual(await order(), ['u:2']);
        for (let i = 1; i < 10; i++) await add.click();
        assert.equal(await add.isDisabled(), true);
        await rows.last().getByText('Remove').click();
        assert.equal(await add.isDisabled(), false);
    } finally {
        await browser.close();
    }
})().catch(error => { console.error(error); process.exitCode = 1; });
