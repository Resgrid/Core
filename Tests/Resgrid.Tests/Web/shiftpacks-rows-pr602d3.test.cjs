// Shifts -> Packs row lists (resgrid.shiftpacks.rows.js): Add moves the keyboard focus into the new row. A row that starts with a hidden
// input (the EOC period template's Key) focuses its first visible, enabled control, so the next Tab does not skip the new row.
//   node Tests/Resgrid.Tests/Web/shiftpacks-rows-pr602d3.test.cjs   (or through BrowserScriptTests / npm test)
// See browser-launch.cjs for RESGRID_PLAYWRIGHT_PATH and RESGRID_PLAYWRIGHT_CHANNEL.
const assert = require('node:assert/strict');
const path = require('node:path');
const launch = require('./browser-launch.cjs');
const { chromium } = launch.playwright();

const root = path.resolve(__dirname, '../../..');
const script = path.join(root, 'Web/Resgrid.Web/wwwroot/js/app/internal/shiftpacks/resgrid.shiftpacks.rows.js');

// The markup EocSettings.cshtml emits for the period templates, trimmed to one list, plus a row whose first visible control is disabled.
const html = `
<form data-sp-form>
    <div data-sp-box>
        <table><tbody data-sp-list id="templates"></tbody></table>
        <button type="button" id="add-template" data-sp-add="tpl-template">Add template</button>
    </div>
    <div data-sp-box>
        <div data-sp-list id="others"></div>
        <button type="button" id="add-other" data-sp-add="tpl-other">Add other</button>
    </div>
</form>
<template id="tpl-template">
    <tr data-sp-item>
        <td><input type="hidden" data-sp-name="Templates[{0}].Key" value="" /><input class="name" type="text" data-sp-name="Templates[{0}].Name" /></td>
        <td><input type="number" data-sp-name="Templates[{0}].Hours" value="12" /></td>
    </tr>
</template>
<template id="tpl-other">
    <div data-sp-item>
        <input type="text" class="locked" disabled />
        <input type="text" class="hidden-by-style" style="display:none" />
        <select class="pick"><option>One</option></select>
    </div>
</template>`;

(async () => {
    const browser = await chromium.launch(launch.launchOptions());
    try {
        const page = await browser.newPage();
        await page.setContent(html);
        await page.addScriptTag({ path: script });

        await page.focus('#add-template');
        await page.keyboard.press('Enter');
        assert.equal(await page.evaluate(() => document.querySelectorAll('#templates [data-sp-item]').length), 1, 'Add did not add a template row.');
        assert.equal(await page.evaluate(() => document.activeElement && document.activeElement.className), 'name',
            'Add left the focus off the new row (the hidden Key input took the focus call).');

        await page.focus('#add-other');
        await page.keyboard.press('Enter');
        assert.equal(await page.evaluate(() => document.activeElement && document.activeElement.className), 'pick',
            'Add focused a disabled or hidden control instead of the first editable one.');
        console.log('shiftpacks rows: focus ok');
    } finally {
        await browser.close();
    }
})().catch((error) => {
    console.error(error);
    process.exit(1);
});
