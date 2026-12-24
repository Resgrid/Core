// Department map layers on the call maps (resgrid.dispatch.departmentlayers.js): the layers the department shows on call maps
// are drawn, the rest are offered as toggles; a toggle lasts for the page and never touches what the Mapping page remembers;
// imported shapes keep their colors and everything else takes the layer's; no layers, or a failed request, leaves the map alone.
//   node Tests/Resgrid.Tests/Web/department-layers.test.cjs   (or through BrowserScriptTests / npm test)
const assert = require('node:assert/strict');
const http = require('node:http');
const path = require('node:path');
const launch = require('./browser-launch.cjs');
const { chromium } = launch.playwright();
const root = path.resolve(__dirname, '../../..');
const script = path.join(root, 'Web/Resgrid.Web/wwwroot/js/app/internal/dispatch/resgrid.dispatch.departmentlayers.js');

const point = { type: 'Point', coordinates: [2.71, 51.12] };
const layer = (Id, Name, IsOnByDefault, Color, features) => ({ Id, Name, IsOnByDefault, Color, Data: { Type: 'FeatureCollection', Features: { type: 'FeatureCollection', features } } });
const layers = [
    layer('plan', 'Event plan <b>', true, '#00aa00', [
        { type: 'Feature', geometry: point, properties: { name: 'Gate', color: '#ff0000' } },
        { type: 'Feature', geometry: point, properties: { name: 'Tent', color: 'not a color' } },
        { type: 'Feature', geometry: null, properties: {} },
    ]),
    layer('districts', 'Districts', false, '', [{ type: 'Feature', geometry: point, properties: null }]),
    { Id: 'empty', Name: 'No data', IsOnByDefault: true, Data: null },
];

async function open(browser, url, body, stored) {
    const context = await browser.newContext();
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', error => errors.push(error.message));
    // localStorage needs a real origin.
    await page.goto(url);
    await page.evaluate(({ body, stored }) => {
        Object.entries(stored || {}).forEach(([key, value]) => localStorage.setItem(key, value));
        window.requests = [];
        window.fetch = (address) => {
            window.requests.push(address);
            return Promise.resolve({ ok: !!body, status: body ? 200 : 403, json: () => Promise.resolve(body) });
        };
        window.map = {
            shapes: [], controls: 0,
            addControl(element) { this.controls++; document.body.appendChild(element); return { remove() {} }; },
            addGeoJson(id, data, options) { const entry = { id, data, options, removed: false }; this.shapes.push(entry); return { remove() { entry.removed = true; } }; },
        };
        window.shown = () => window.map.shapes.filter(s => !s.removed).map(s => s.id);
    }, { body, stored });
    await page.addScriptTag({ path: script });
    await page.evaluate(() => resgrid.dispatch.departmentlayers.mapReady(window.map));
    return { context, page, errors };
}

(async () => {
    const server = http.createServer((request, response) => { response.setHeader('Content-Type', 'text/html'); response.end('<!doctype html><body></body>'); });
    await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    const url = `http://127.0.0.1:${server.address().port}/`;
    const browser = await chromium.launch(launch.launchOptions());
    try {
        {
            const { context, page, errors } = await open(browser, url, { Data: { Layers: layers } });
            assert.deepEqual(await page.evaluate(() => window.requests), ['/api/web-bff/api/v4/Mapping/GetMayLayers?type=0']);
            assert.deepEqual(await page.evaluate(() => window.shown()), ['department-layer-plan']);
            const drawn = await page.evaluate(() => window.map.shapes[0].data.features.map(f => f.properties.color));
            assert.deepEqual(drawn, ['#ff0000', '#00aa00'], 'own color kept, a bad one replaced, a shape without geometry left out');

            const rows = await page.$$eval('.rg-department-layers label', els => els.map(e => [e.textContent, e.querySelector('input').checked]));
            assert.deepEqual(rows, [['Event plan <b>', true], ['Districts', false]], 'names are text, a layer without data is not offered');

            await page.click('.rg-department-layers summary');
            await page.click('.rg-department-layers label:nth-of-type(2) input');
            await page.click('.rg-department-layers label:nth-of-type(1) input');
            assert.deepEqual(await page.evaluate(() => window.shown()), ['department-layer-districts']);
            assert.equal(await page.evaluate(() => window.map.shapes[1].options.color), '#1c84c6', 'a layer without a color gets the default');
            assert.equal(await page.evaluate(() => localStorage.length), 0, 'nothing is remembered for the next call');
            assert.deepEqual(errors, []);
            await context.close();
        }

        // The department's choice for call maps wins over the layer's own default and over what the Mapping page remembered.
        {
            const chosen = layers.map(l => ({ ...l, IsOnForCallMaps: l.Id === 'districts' }));
            const { context, page } = await open(browser, url, { Data: { Layers: chosen } }, { 'rg-map:layer:plan': 'true', 'rg-map:layer:districts': 'false' });
            assert.deepEqual(await page.evaluate(() => window.shown()), ['department-layer-districts']);
            assert.equal(await page.evaluate(() => localStorage.getItem('rg-map:layer:plan')), 'true');
            await context.close();
        }

        // No layers, or no access to them: no control, nothing drawn, no error on the page.
        for (const body of [{ Data: { Layers: [] } }, null]) {
            const { context, page, errors } = await open(browser, url, body);
            assert.deepEqual(await page.evaluate(() => [window.map.controls, window.map.shapes.length]), [0, 0]);
            assert.deepEqual(errors, []);
            await context.close();
        }

        console.log('department-layers: all checks passed');
    } finally {
        await browser.close();
        server.close();
    }
})().catch(error => {
    console.error(error);
    process.exit(1);
});
