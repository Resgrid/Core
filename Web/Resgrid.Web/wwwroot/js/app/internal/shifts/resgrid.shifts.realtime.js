var resgrid;
(function (resgrid) {
    var shifts;
    (function (shifts) {
        var realtime;
        (function (realtime) {
            // Shifts SM1 realtime (EventingTypes 22, hub event shiftRosterUpdated): a refetch hint for pages that show a roster. The hub
            // client (resgrid.common.signalr.js, loaded before this file) turns each event into the DOM event "resgrid:shift-roster-updated"
            // with detail { shiftDayId (0 = the whole shift changed), shiftId, day ("yyyy-MM-dd" or null), change }.
            var EVENT_NAME = 'resgrid:shift-roster-updated';
            var started = false;

            /** Starts the department's eventing hub once per page (the hub client reuses an existing connection). */
            function start() {
                if (started) {
                    return;
                }
                started = true;

                if (resgrid.common && resgrid.common.signalr && resgrid.common.signalr.init) {
                    try {
                        // The hub client reads its four callbacks unguarded when their events arrive, so give it no-ops.
                        var none = function () { };
                        resgrid.common.signalr.init(none, none, none, none);
                    } catch (e) {
                        // No realtime: the page still shows what it loaded and refreshes on reload.
                    }
                }
            }
            realtime.start = start;

            function matches(detail, options) {
                if (!detail) {
                    return false;
                }
                if (options.shiftId && detail.shiftId && Number(options.shiftId) !== Number(detail.shiftId)) {
                    return false;
                }
                // A shift-wide change (shiftDayId 0) concerns every day of the shift.
                if (options.shiftDayId && detail.shiftDayId && Number(options.shiftDayId) !== Number(detail.shiftDayId)) {
                    return false;
                }
                return true;
            }

            /**
             * Calls callback(detail) when a shift roster changes, at most once per debounce window (several changes in one action arrive
             * together). options: { shiftId?: number, shiftDayId?: number, debounceMs?: number (default 750) }. Returns a function that stops it.
             */
            function onRosterUpdated(callback, options) {
                options = options || {};
                var wait = typeof options.debounceMs === 'number' && options.debounceMs >= 0 ? options.debounceMs : 750;
                var timer = null;
                var last = null;

                function handler(e) {
                    var detail = e && e.detail ? e.detail : null;
                    if (!matches(detail, options)) {
                        return;
                    }
                    last = detail;
                    if (timer) {
                        clearTimeout(timer);
                    }
                    timer = setTimeout(function () {
                        timer = null;
                        try {
                            callback(last);
                        } catch (err) {
                            console.error(err);
                        }
                    }, wait);
                }

                document.addEventListener(EVENT_NAME, handler);
                start();

                return function () {
                    document.removeEventListener(EVENT_NAME, handler);
                    if (timer) {
                        clearTimeout(timer);
                        timer = null;
                    }
                };
            }
            realtime.onRosterUpdated = onRosterUpdated;

            /**
             * Shows the page's "roster changed" notice (an element with data-shift-roster-changed, hidden until then) instead of reloading under
             * the reader; its reload link reloads the page.
             */
            function showChangedNotice(selector) {
                var notice = document.querySelector(selector || '[data-shift-roster-changed]');
                if (notice) {
                    notice.classList.remove('d-none');
                    notice.removeAttribute('hidden');
                }
            }
            realtime.showChangedNotice = showChangedNotice;
        })(realtime = shifts.realtime || (shifts.realtime = {}));
    })(shifts = resgrid.shifts || (resgrid.shifts = {}));
})(resgrid || (resgrid = {}));
