// Shifts calendar (<rg-shifts-calendar>): react-big-calendar's "+N more" popup unconditionally marks its
// EventCells draggable and wires onDragStart -> handleDragStart(event) even without drag-and-drop.
// Regression test: events in the popup must not be draggable, firing dragstart/dragend on them must not
// throw ("handleDragStart is not a function") or dismiss the popup, and clicking an event must still open it.
//   node Tests/Resgrid.Tests/Web/shifts-calendar-popup.test.cjs   (or through BrowserScriptTests / npm test)
// See browser-launch.cjs for RESGRID_PLAYWRIGHT_PATH and RESGRID_PLAYWRIGHT_CHANNEL.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const launch = require('./browser-launch.cjs');
const { chromium } = launch.playwright();

const root = path.resolve(__dirname, '../../..');

function resolveBundleDir() {
    const candidates = [
        path.join(root, 'Web/Resgrid.Web/Areas/User/Apps/dist/core'),
        path.join(root, 'Web/Resgrid.Web/wwwroot/js/ng'),
    ].filter((dir) => fs.existsSync(path.join(dir, 'react-elements.js')));

    if (candidates.length === 0) {
        throw new Error(
            'Built react-elements bundle not found. Run `npm run build` in Web/Resgrid.Web/Areas/User/Apps (or `dotnet build Web/Resgrid.Web/Resgrid.Web.csproj`) first.'
        );
    }

    candidates.sort((a, b) => fs.statSync(path.join(b, 'react-elements.js')).mtimeMs - fs.statSync(path.join(a, 'react-elements.js')).mtimeMs);
    return candidates[0];
}

function contentTypeFor(filePath) {
    if (filePath.endsWith('.js') || filePath.endsWith('.mjs')) return 'application/javascript; charset=utf-8';
    if (filePath.endsWith('.css')) return 'text/css; charset=utf-8';
    if (filePath.endsWith('.map') || filePath.endsWith('.json')) return 'application/json; charset=utf-8';
    if (filePath.endsWith('.svg')) return 'image/svg+xml';
    if (filePath.endsWith('.png')) return 'image/png';
    return 'application/octet-stream';
}

function buildDaysResponse() {
    const days = [];
    for (let i = 1; i <= 8; i++) {
        days.push({
            Key: `s:${100 + i}`,
            ShiftDayId: 100 + i,
            ShiftId: i,
            WorkshiftId: null,
            WorkshiftDayId: null,
            Name: `Shift ${i}`,
            Color: '#1c84c6',
            Kind: 0,
            LocalDay: '2026-12-08',
            Start: '2026-12-08T00:00:00',
            End: '2026-12-08T23:59:59',
            StartUtc: null,
            EndUtc: null,
            AllDay: true,
            Fill: 'filled',
            Required: 1,
            Needed: 0,
            OnDuty: 1,
            Waitlisted: 0,
            GroupIds: [],
            Groups: [],
            Mine: false,
            MyState: 0,
            MySignupId: null,
            MyWaitlistId: null,
            MyGroupId: null,
            MySource: null,
            RequireApproval: false,
            CanSignup: false,
            Started: false,
            IsOver: false,
            AlertShortfall: 0,
        });
    }

    return {
        TimeZone: 'Central Standard Time',
        IanaTimeZone: 'America/Chicago',
        OffsetMinutes: -360,
        Use24HourTime: false,
        TodayLocal: '2026-12-08',
        NowLocal: '2026-12-08T12:00:00',
        From: '2026-11-29',
        To: '2027-01-02',
        MyRoleIds: [],
        Shifts: days.map((d) => ({ Id: String(d.ShiftId), Name: d.Name, Color: d.Color })),
        Groups: [],
        CoverageVisible: false,
        Days: days,
    };
}

const pageHtml = `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <link rel="stylesheet" href="/js/ng/react-elements.css" />
</head>
<body>
  <rg-shifts-calendar></rg-shifts-calendar>
  <script type="module" src="/js/ng/react-elements.js"></script>
</body>
</html>`;

(async () => {
    const bundleDir = resolveBundleDir();
    const browser = await chromium.launch(launch.launchOptions());
    try {
        const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
        const pageErrors = [];
        page.on('pageerror', (error) => pageErrors.push(error));

        let navigatedDayUrl = null;
        await page.route('https://resgrid.test/**', async (route) => {
            const url = new URL(route.request().url());
            if (url.pathname === '/User/Shifts') {
                await route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: pageHtml });
                return;
            }
            if (url.pathname === '/User/ShiftSchedule/Days') {
                await route.fulfill({
                    status: 200,
                    contentType: 'application/json; charset=utf-8',
                    body: JSON.stringify(buildDaysResponse()),
                });
                return;
            }
            if (url.pathname === '/User/ShiftWorkspace/Day') {
                navigatedDayUrl = url.pathname + url.search;
                await route.fulfill({ status: 200, contentType: 'text/html; charset=utf-8', body: '<!doctype html><html><body>Day</body></html>' });
                return;
            }
            if (url.pathname.startsWith('/js/ng/')) {
                const relative = url.pathname.slice('/js/ng/'.length);
                const filePath = path.resolve(bundleDir, relative);
                if (!filePath.startsWith(bundleDir + path.sep) || !fs.existsSync(filePath)) {
                    await route.fulfill({ status: 404, body: 'Not found' });
                    return;
                }
                await route.fulfill({
                    status: 200,
                    contentType: contentTypeFor(filePath),
                    body: fs.readFileSync(filePath),
                });
                return;
            }
            await route.fulfill({ status: 404, body: 'Unhandled route: ' + url.pathname });
        });

        await page.goto('https://resgrid.test/User/Shifts', { waitUntil: 'domcontentloaded' });

        // Wait for month view to render and overflow into "+N more".
        const showMore = page.locator('button.rbc-show-more').first();
        await showMore.waitFor({ state: 'visible', timeout: 15000 });
        await showMore.click();

        const popupEvent = page.locator('body > div.rbc-overlay .rbc-event').first();
        await popupEvent.waitFor({ state: 'visible', timeout: 10000 });

        // Fire dragstart / dragend on the popup event — before the fix, react-big-calendar's
        // Popup passes draggable=true and onDragStart={() => handleDragStart(event)} with
        // handleDragStart undefined, throwing "TypeError: handleDragStart is not a function".
        const dragCheck = await popupEvent.evaluate((el) => {
            const attr = el.getAttribute('draggable');
            const prop = el.draggable;
            el.dispatchEvent(new DragEvent('dragstart', { bubbles: true, cancelable: true }));
            el.dispatchEvent(new DragEvent('dragend', { bubbles: true, cancelable: true }));
            return { attr, prop };
        });

        assert.equal(
            pageErrors.length,
            0,
            'Dragging a shift inside the "+N more" popup threw uncaught page error(s): ' +
                pageErrors.map((e) => e.message).join('; ')
        );
        assert.equal(dragCheck.prop, false, 'Popup event element should not be draggable.');
        assert.notEqual(dragCheck.attr, 'true', 'Popup event element should not set draggable="true".');
        assert.equal(
            await page.locator('body > div.rbc-overlay').isVisible(),
            true,
            'Popup overlay should remain open when drag events fire on a read-only calendar.'
        );

        // Clicking an event in the popup must still open the shift day.
        await Promise.all([
            page.waitForURL('**/User/ShiftWorkspace/Day?shiftDayId=*', { timeout: 10000 }),
            popupEvent.click(),
        ]);
        assert.match(navigatedDayUrl || '', /^\/User\/ShiftWorkspace\/Day\?shiftDayId=10\d$/);

        console.log('shifts calendar popup: non-draggable and click ok');
    } finally {
        await browser.close();
    }
})().catch((error) => {
    console.error(error);
    process.exit(1);
});
