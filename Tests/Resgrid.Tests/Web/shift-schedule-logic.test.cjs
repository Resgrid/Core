// Shifts workspace pages (shifts plan §5.3, SM2): the department-local date helpers, the coverage strip model and the sign-up board rules
// in Web/Resgrid.Web/Areas/User/Apps/src/components/shifts/schedule, tested with Node's own runner on the TypeScript sources (no packages:
// --experimental-strip-types plus a resolve hook for extensionless imports). Runs here so BrowserScriptTests carries it into dotnet test.
const path = require('node:path');
const fs = require('node:fs');
const { spawnSync } = require('node:child_process');

const apps = path.resolve(__dirname, '..', '..', '..', 'Web', 'Resgrid.Web', 'Areas', 'User', 'Apps');
const folder = path.join(apps, 'tests', 'schedule');
const files = fs.readdirSync(folder).filter((name) => name.endsWith('.test.ts')).sort().map((name) => path.join('tests', 'schedule', name));

if (files.length === 0) {
    console.error('No schedule logic tests found in ' + folder);
    process.exit(1);
}

const [major, minor] = process.versions.node.split('.').map(Number);
if (major < 22 || (major === 22 && minor < 6)) {
    console.error('Node 22.6 or later is needed for --experimental-strip-types (found ' + process.versions.node + ').');
    process.exit(1);
}

const result = spawnSync(process.execPath, ['--experimental-strip-types', '--no-warnings', '--import', './tests/schedule/resolve-ts.mjs', '--test', ...files], {
    cwd: apps,
    stdio: 'inherit',
    // Fixed zone and language: the helpers must not depend on either, and the tests check that by switching TZ themselves.
    env: { ...process.env, TZ: 'America/Chicago', LANG: 'en_US.UTF-8' }
});

process.exit(result.status === null ? 1 : result.status);
