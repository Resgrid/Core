/*
 * Shifts SM9 AI (Enhanced AI, VS29) "Ask the assistant" panel (Areas/User/Views/ScheduleAssistant/_Panel.cshtml), on the vacancy detail page
 * (a ranked callback shortlist with a draft offer message) and the coverage look-ahead (proposals for the gaps ahead). The panel's form posts
 * its antiforgery token and fields; the JSON reply is written with text nodes only (never HTML from the server), and links are kept only when
 * they are site-relative. Nothing is saved: the fill form the callback panel reveals posts to the existing ShiftCallbacks/Fill action only
 * when the person submits it. The fill form belongs to one draft: it is hidden and emptied when a new draft is asked for, and shown again
 * only by a successful callback draft (a refused, failed or unreachable draft leaves it hidden, so stale candidates cannot be submitted).
 */
(function () {
    'use strict';
    if (window.rgScheduleAssistantReady) {
        return;
    }
    window.rgScheduleAssistantReady = true;

    function ready(fn) {
        if (document.readyState !== 'loading') {
            fn();
        } else {
            document.addEventListener('DOMContentLoaded', fn);
        }
    }

    function el(tag, className, textValue) {
        var node = document.createElement(tag);
        if (className) {
            node.className = className;
        }
        if (typeof textValue === 'string' && textValue.length > 0) {
            node.textContent = textValue;
        }
        return node;
    }

    function isSafeUrl(url) {
        return typeof url === 'string' && url.charAt(0) === '/' && url.charAt(1) !== '/' && url.charAt(1) !== '\\';
    }

    function links(list) {
        var wrap = el('span', 'rgw-row-actions');
        (list || []).forEach(function (link) {
            if (!link || !isSafeUrl(link.url) || typeof link.text !== 'string') {
                return;
            }
            var a = el('a', 'btn btn-white btn-xs m-r-xs', link.text);
            a.setAttribute('href', link.url);
            wrap.appendChild(a);
        });
        return wrap;
    }

    function factList(facts) {
        var ul = el('ul', 'list-unstyled m-b-none small');
        (facts || []).forEach(function (fact) {
            if (typeof fact === 'string' && fact.length > 0) {
                ul.appendChild(el('li', null, fact));
            }
        });
        return ul;
    }

    function header(reply, result) {
        var top = el('p', 'm-b-xs');
        top.appendChild(el('span', reply.ai ? 'label label-info' : 'label label-default', reply.label || ''));
        result.appendChild(top);
        if (reply.note) {
            result.appendChild(el('div', reply.ai ? 'alert alert-info small' : 'alert alert-warning small', reply.note));
        }
        if (reply.dropped) {
            result.appendChild(el('p', 'small text-muted', reply.dropped));
        }
        if (reply.summary) {
            result.appendChild(el('p', 'small text-muted', reply.summary));
        }
        if (reply.empty) {
            result.appendChild(el('p', 'text-muted', reply.empty));
        }
    }

    function table(text, columns) {
        var wrap = el('div', 'table-responsive');
        var t = el('table', 'table rgw-table');
        var thead = el('thead');
        var row = el('tr');
        columns.forEach(function (c) {
            var th = el('th', null, c);
            th.setAttribute('scope', 'col');
            row.appendChild(th);
        });
        thead.appendChild(row);
        t.appendChild(thead);
        var tbody = el('tbody');
        t.appendChild(tbody);
        wrap.appendChild(t);
        return { wrap: wrap, body: tbody };
    }

    function renderCallback(panel, reply, text, result) {
        header(reply, result);
        var candidates = reply.candidates || [];
        if (candidates.length > 0) {
            var grid = table(text, [text.colRank || '#', text.colMember || '', text.colChecks || '', text.colReason || '']);
            candidates.forEach(function (c) {
                var tr = el('tr');
                tr.appendChild(el('td', null, String(c.rank || '')));
                tr.appendChild(el('td', null, c.name || ''));
                var checks = el('td');
                checks.appendChild(factList(c.facts));
                tr.appendChild(checks);
                tr.appendChild(el('td', 'text-info', c.reason || ''));
                grid.body.appendChild(tr);
            });
            result.appendChild(grid.wrap);
        }
        if (reply.message) {
            result.appendChild(el('h4', null, text.messageHeading || ''));
            result.appendChild(el('blockquote', 'small', reply.message));
            result.appendChild(el('p', 'small text-muted', text.messageNote || ''));
        }

        var fill = panel.querySelector('[data-role="assistant-fill"]');
        var select = fill ? fill.querySelector('[data-role="assistant-fill-member"]') : null;
        if (fill && select) {
            while (select.firstChild) {
                select.removeChild(select.firstChild);
            }
            candidates.forEach(function (c, i) {
                if (typeof c.member !== 'string' || c.member.length === 0) {
                    return;
                }
                var option = el('option', null, (c.rank ? c.rank + '. ' : '') + (c.name || ''));
                option.value = c.member;
                if (i === 0) {
                    option.selected = true;
                }
                select.appendChild(option);
            });
            fill.hidden = select.options.length === 0;
        }
    }

    // Hides the callback fill form and empties its member list, so the previous draft's candidates cannot be submitted.
    function resetFill(panel) {
        var fill = panel.querySelector('[data-role="assistant-fill"]');
        if (!fill) {
            return;
        }
        fill.hidden = true;
        var select = fill.querySelector('[data-role="assistant-fill-member"]');
        if (select) {
            while (select.firstChild) {
                select.removeChild(select.firstChild);
            }
        }
    }

    function clear(node) {
        while (node.firstChild) {
            node.removeChild(node.firstChild);
        }
    }

    function renderSchedule(panel, reply, text, result) {
        header(reply, result);
        (reply.gaps || []).forEach(function (gap) {
            var box = el('div', 'm-b-md');
            box.appendChild(el('h4', null, gap.title || ''));
            var line = el('p', 'small');
            line.appendChild(el('span', null, (gap.need || '') + ' '));
            line.appendChild(el('span', 'label label-danger', gap.shortBy || ''));
            box.appendChild(line);
            box.appendChild(links(gap.links));
            var proposals = gap.proposals || [];
            if (proposals.length === 0) {
                box.appendChild(el('p', 'small text-muted m-t-xs', gap.empty || ''));
            } else {
                var grid = table(text, [text.colRank || '#', text.colMember || '', text.colChecks || '', text.colReason || '', '']);
                proposals.forEach(function (p) {
                    var tr = el('tr');
                    tr.appendChild(el('td', null, String(p.rank || '')));
                    var who = el('td');
                    who.appendChild(el('span', 'label label-default m-r-xs', p.kind || ''));
                    who.appendChild(el('span', null, p.name || ''));
                    who.appendChild(el('div', 'rgw-sub small text-muted', p.detail || ''));
                    tr.appendChild(who);
                    var checks = el('td');
                    checks.appendChild(factList(p.facts));
                    tr.appendChild(checks);
                    tr.appendChild(el('td', 'text-info', p.reason || ''));
                    var actions = el('td');
                    actions.appendChild(links(p.links));
                    tr.appendChild(actions);
                    grid.body.appendChild(tr);
                });
                box.appendChild(grid.wrap);
            }
            result.appendChild(box);
        });
    }

    function init(panel) {
        var form = panel.querySelector('[data-role="assistant-form"]');
        var result = panel.querySelector('[data-role="assistant-result"]');
        if (!form || !result) {
            return;
        }
        var text = {};
        try {
            text = JSON.parse(panel.getAttribute('data-text') || '{}');
        } catch (e) {
            text = {};
        }
        var status = form.querySelector('[data-role="assistant-status"]');
        var button = form.querySelector('button[type="submit"]');
        var isCallback = panel.getAttribute('data-assistant-kind') === 'callback';

        // A refused, failed or unreachable draft replaces the previous one with the reason (its fill form is already hidden).
        function fail(message) {
            clear(result);
            result.appendChild(el('div', 'alert alert-warning small', message || text.failed || ''));
            result.hidden = false;
        }

        form.addEventListener('submit', function (event) {
            event.preventDefault();
            if (button) {
                button.disabled = true;
            }
            if (status) {
                status.textContent = text.working || '';
            }
            // The fill form belongs to the draft being replaced: hide it until a new callback draft succeeds.
            if (isCallback) {
                resetFill(panel);
            }
            fetch(panel.getAttribute('data-url'), {
                method: 'POST',
                credentials: 'same-origin',
                headers: { 'Accept': 'application/json' },
                body: new FormData(form)
            }).then(function (response) {
                if (!response.ok) {
                    throw new Error('HTTP ' + response.status);
                }
                return response.json();
            }).then(function (reply) {
                if (status) {
                    status.textContent = '';
                }
                if (!reply || reply.ok !== true) {
                    fail(reply && reply.error);
                } else {
                    clear(result);
                    if (isCallback) {
                        renderCallback(panel, reply, text, result);
                    } else {
                        renderSchedule(panel, reply, text, result);
                    }
                    result.hidden = false;
                }
                if (button) {
                    button.disabled = false;
                }
            }).catch(function () {
                if (status) {
                    status.textContent = '';
                }
                fail(text.failed);
                if (button) {
                    button.disabled = false;
                }
            });
        });
    }

    ready(function () {
        Array.prototype.forEach.call(document.querySelectorAll('.rgw-schedule-assistant[data-url]'), init);
    });
})();
