/*
 * Training T2 / A1 course player (Courses/Play, Attempt, CrewViewing).
 * - Player: saves progress on every lesson change and a heartbeat every 15 seconds while the page is visible (the server caps seat
 *   time by its own clock), resumes the video where it was left, records the furthest point watched, and sets the playback speed.
 * - Attempt: counts down a timed attempt and submits it when the time runs out (the server enforces the deadline anyway).
 * - Crew viewing: refreshes the rotating QR code and the list of members present every 10 seconds.
 */
var resgrid;
(function (resgrid) {
    var courses;
    (function (courses) {
        var player;
        (function (player) {
            var HEARTBEAT_SECONDS = 15;

            function token(root) {
                var input = root.querySelector('input[name="__RequestVerificationToken"]');
                return input ? input.value : '';
            }

            function post(url, data, root) {
                var body = new URLSearchParams();
                Object.keys(data).forEach(function (key) {
                    if (data[key] !== null && data[key] !== undefined) {
                        body.append(key, String(data[key]));
                    }
                });
                body.append('__RequestVerificationToken', token(root));
                return fetch(url, {
                    method: 'POST',
                    credentials: 'same-origin',
                    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
                    body: body.toString(),
                    keepalive: true
                }).catch(function () { return null; });
            }

            function initPlayer() {
                var root = document.getElementById('lms-player');
                if (!root || root.getAttribute('data-running') !== 'true') {
                    return;
                }
                var url = root.getAttribute('data-progress-url');
                var enrollment = root.getAttribute('data-enrollment');
                var lesson = root.getAttribute('data-lesson');
                var video = document.getElementById('lms-video');
                var watched = 0;
                var savedSeat = Number(root.dataset.seat) || 0;
                var savedWatch = Number(root.dataset.watched) || 0;
                var requiredSeat = Number(root.dataset.seatRequired) || 0;
                var requiredWatch = Number(root.dataset.watchRequired) || 0;
                var last = document.visibilityState === 'visible' ? Date.now() : null;
                var pendingSeconds = 0;
                var inFlight = null;
                var pending = null;
                var status = document.getElementById('lms-progress-status');
                var seatNote = document.getElementById('lms-seat-note');
                var watchNote = document.getElementById('lms-watch-note');

                function showStatus(message) {
                    status.textContent = message || '';
                    status.hidden = !message;
                }

                function updateRequirement(note, required, saved) {
                    if (note) {
                        note.textContent = note.dataset.format.replace('{0}', required).replace('{1}', saved);
                    }
                }

                function save() {
                    var now = Date.now();
                    if (last !== null) {
                        pendingSeconds += (now - last) / 1000;
                    }
                    last = document.visibilityState === 'visible' ? now : null;

                    var data = { id: enrollment, lesson: lesson };
                    if (video && video.readyState > 0 && isFinite(video.duration) && video.duration > 0) {
                        data.position = Math.floor(video.currentTime || 0);
                        data.watched = Math.min(100, Math.floor(watched * 100 / video.duration));
                    }

                    if (pending) {
                        pending.data = data;
                        return pending.done;
                    }
                    var finish;
                    var done = new Promise(function (resolve) { finish = resolve; });
                    pending = { data: data, done: done, finish: finish };
                    if (!inFlight) {
                        inFlight = flush();
                    }
                    return done;
                }

                async function flush() {
                    while (pending) {
                        var save = pending;
                        pending = null;
                        save.finish(await send(save.data));
                    }
                    inFlight = null;
                }

                async function send(data) {
                    data.seconds = Math.min(120, Math.floor(pendingSeconds));
                    try {
                        var response = await post(url, data, root);
                        var result = response && response.ok ? await response.json() : null;
                        if (!result || !result.success) {
                            showStatus(root.dataset.progressError);
                            return false;
                        }
                        pendingSeconds = Math.max(0, pendingSeconds - (Number(result.creditedSeconds) || 0));
                        savedSeat = result.seat;
                        savedWatch = result.watched;
                        showStatus('');
                        updateRequirement(seatNote, Math.ceil(requiredSeat / 60), Math.floor(savedSeat / 60));
                        updateRequirement(watchNote, requiredWatch, savedWatch);
                        return true;
                    } catch {
                        showStatus(root.dataset.progressError);
                        return false;
                    }
                }

                window.setInterval(function () {
                    if (document.visibilityState === 'visible') {
                        save();
                    }
                }, HEARTBEAT_SECONDS * 1000);
                document.addEventListener('visibilitychange', save);

                if (video) {
                    function restoreVideo() {
                        var resumeAt = Number(root.dataset.position) || 0;
                        watched = (Number(root.dataset.watched) || 0) * video.duration / 100;
                        if (savedWatch < requiredWatch) {
                            // Older progress stores the watched percentage as a whole number. Resume at the
                            // credited boundary if the saved playhead is ahead of it.
                            resumeAt = Math.min(resumeAt, watched);
                        }
                        if (resumeAt > 0 && resumeAt < video.duration) {
                            video.currentTime = resumeAt;
                        }
                    }
                    if (video.readyState > 0) {
                        restoreVideo();
                    } else {
                        video.addEventListener('loadedmetadata', restoreVideo, { once: true });
                    }
                    video.addEventListener('timeupdate', function () {
                        if (!video.seeking && video.currentTime > watched && video.currentTime - watched < 3) {
                            watched = video.currentTime;
                        }
                    });
                    video.addEventListener('ended', save);
                    var speed = document.getElementById('lms-speed');
                    if (speed) {
                        speed.addEventListener('change', function () {
                            var rate = parseFloat(speed.value);
                            if (rate > 0) {
                                video.playbackRate = rate;
                            }
                        });
                    }
                }
                save();
                var completeButton = document.getElementById('lms-complete');
                if (completeButton && (requiredSeat > 0 || requiredWatch > 0)) {
                    var form = completeButton.form;
                    var submitting = false;
                    form.addEventListener('submit', async function (event) {
                        if (submitting || (savedSeat >= requiredSeat && savedWatch >= requiredWatch)) {
                            return;
                        }
                        event.preventDefault();
                        completeButton.disabled = true;
                        var saved = await save();
                        completeButton.disabled = false;
                        if (saved && savedSeat >= requiredSeat && savedWatch >= requiredWatch) {
                            submitting = true;
                            form.requestSubmit(completeButton);
                            submitting = false;
                        } else if (saved) {
                            showStatus(root.dataset.requirementsError);
                        }
                    });
                }
            }

            // Academy captions live on another origin and the video element carries no crossorigin (its Release host sends no CORS
            // headers), so a cross-origin <track src> would be refused. Each caption file is fetched with CORS instead and attached as a
            // same-origin blob; the default track is shown once it has loaded.
            function initCaptions() {
                var video = document.getElementById('lms-video');
                if (!video || !window.fetch || !window.URL || !URL.createObjectURL) {
                    return;
                }
                Array.prototype.forEach.call(video.querySelectorAll('track[data-src]'), function (track) {
                    fetch(track.getAttribute('data-src'), { credentials: 'omit', mode: 'cors' })
                        .then(function (response) { return response.ok ? response.text() : null; })
                        .then(function (text) {
                            if (!text) {
                                return;
                            }
                            track.src = URL.createObjectURL(new Blob([text], { type: 'text/vtt' }));
                            if (track.hasAttribute('default') && track.track) {
                                track.track.mode = 'showing';
                            }
                        })
                        .catch(function () { });
                });
            }

            function initTimer() {
                var timer = document.getElementById('lms-timer');
                var form = document.getElementById('lms-attempt');
                if (!timer || !form) {
                    return;
                }
                var remaining = parseInt(timer.getAttribute('data-seconds') || '0', 10);
                var format = (window.resgridCoursesI18n && window.resgridCoursesI18n.minutesLeft) || '{0}';
                var submitted = false;
                window.setInterval(function () {
                    remaining -= 1;
                    if (remaining <= 0 && !submitted) {
                        submitted = true;
                        form.submit();
                        return;
                    }
                    var minutes = Math.max(0, Math.ceil(remaining / 60));
                    timer.lastChild.nodeValue = ' ' + format.replace('{0}', String(minutes));
                }, 1000);
            }

            function initCrew() {
                var crew = document.getElementById('lms-crew');
                if (!crew) {
                    return;
                }
                var url = crew.getAttribute('data-code-url');
                var image = document.getElementById('lms-crew-qr');
                var list = document.getElementById('lms-crew-list');
                var count = document.getElementById('lms-crew-count');
                window.setInterval(function () {
                    fetch(url, { credentials: 'same-origin', cache: 'no-store' })
                        .then(function (response) { return response.ok ? response.json() : null; })
                        .then(function (data) {
                            if (!data) {
                                return;
                            }
                            if (image && data.qr) {
                                image.src = data.qr;
                            }
                            if (list && data.attendees) {
                                while (list.firstChild) {
                                    list.removeChild(list.firstChild);
                                }
                                data.attendees.forEach(function (name) {
                                    var item = document.createElement('li');
                                    item.textContent = name;
                                    list.appendChild(item);
                                });
                                if (count) {
                                    count.textContent = String(data.attendees.length);
                                }
                            }
                        })
                        .catch(function () { });
                }, 10000);
            }

            function init() {
                initCaptions();
                initPlayer();
                initTimer();
                initCrew();
            }

            if (document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', init);
            } else {
                init();
            }
        })(player = courses.player || (courses.player = {}));
    })(courses = resgrid.courses || (resgrid.courses = {}));
})(resgrid || (resgrid = {}));
