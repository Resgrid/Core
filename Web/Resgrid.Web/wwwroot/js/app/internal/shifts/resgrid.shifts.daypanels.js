// Shifts SM2 direct replace: the workspace day page (ShiftWorkspace/Day) loads the classic day page's panels (your status and
// sign-up, pending sign-ups, dispatchers, trades, day tools) from Shifts/DayPanels: a same-origin, server-rendered Razor fragment
// whose forms post to the classic endpoints. innerHTML never runs scripts, so the fragment carries none; select2 is wired here.
(function () {
    'use strict';

    function load(host) {
        var url = host.getAttribute('data-url');
        var body = host.querySelector('[data-panels-body]');
        var loading = host.querySelector('[data-panels-loading]');
        var failed = host.querySelector('[data-panels-failed]');
        if (!url || !body) {
            return;
        }

        host.setAttribute('aria-busy', 'true');
        if (loading) loading.hidden = false;
        if (failed) failed.hidden = true;

        fetch(url, { credentials: 'same-origin', headers: { Accept: 'text/html' } })
            .then(function (response) {
                if (!response.ok) {
                    throw new Error(String(response.status));
                }
                return response.text();
            })
            .then(function (html) {
                body.innerHTML = html;
                if (loading) loading.hidden = true;
                host.setAttribute('aria-busy', 'false');
                if (window.jQuery && window.jQuery.fn && window.jQuery.fn.select2) {
                    window.jQuery(body).find('#addDispatcherUserId').select2();
                }
            })
            .catch(function () {
                if (loading) loading.hidden = true;
                if (failed) failed.hidden = false;
                host.setAttribute('aria-busy', 'false');
            });
    }

    function start() {
        var host = document.getElementById('shiftDayPanels');
        if (!host) {
            return;
        }
        var retry = host.querySelector('[data-panels-retry]');
        if (retry) {
            retry.addEventListener('click', function () { load(host); });
        }
        load(host);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', start);
    } else {
        start();
    }
})();
