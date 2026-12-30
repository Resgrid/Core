var resgrid;
(function (resgrid) {
    var user;
    (function (user) {

    })(user = resgrid.user || (resgrid.user = {}));
})(resgrid || (resgrid = {}));
(function (resgrid) {
    var main;
    (function (main) {
        // jQuery Validation 1.19.0 crashes on blur of contenteditable elements that have no name
        // attribute (Quill editors: errorsFor -> escapeCssMeta(undefined) -> TypeError). Keep
        // contenteditable out of validation entirely; Quill content is posted via hidden inputs.
        // Runs before document ready, so unobtrusive validation picks the default up when it parses.
        if ($.validator) {
            $.validator.setDefaults({
                ignore: ':hidden, [contenteditable]'
            });
        }

        // Expired auth cookies leave background polls (DataTables ajax, etc.) failing with 401s;
        // the ajaxError handler below redirects to login, so only the 401 alert is silenced here.
        // Every other DataTables error keeps the library's default alert so real problems surface.
        if ($.fn.dataTable) {
            $.fn.dataTable.ext.errMode = function (settings, techNote, message) {
                if (settings && settings.jqXHR && settings.jqXHR.status === 401) {
                    if (window.console && console.warn) { console.warn(message); }
                    return;
                }
                alert(message);
            };
        }

        // From a 403 mfa_enrollment_required answer: the enrollment address and the paths the middleware lets through, or
        // null. A .load() call asks for HTML, so jQuery leaves responseJSON unset and the body is parsed here.
        function enrollmentRedirect(jqxhr) {
            if (!jqxhr || jqxhr.status !== 403) {
                return null;
            }

            var body = jqxhr.responseJSON;
            if (!body && /json/i.test(jqxhr.getResponseHeader('Content-Type') || '')) {
                try { body = JSON.parse(jqxhr.responseText); } catch (e) { body = null; }
            }

            if (!body || body.error !== 'mfa_enrollment_required' || typeof body.redirect !== 'string') {
                return null;
            }

            var url;
            try { url = new URL(body.redirect, window.location.origin); } catch (e) { return null; }

            // The setup page itself is always one of them, whatever the answer lists.
            var allowedPaths = (Array.isArray(body.allowedPaths) ? body.allowedPaths : []).filter(function (p) { return typeof p === 'string' && p.length > 0; });
            allowedPaths.push(url.pathname);

            return { url: url, allowedPaths: allowedPaths };
        }

        $(document).ajaxError(function (event, jqxhr) {
            // A change that needs a recent second factor: the server is holding it, and verifying finishes it
            // (RequiresRecentTwoFactorAttribute answers a script call with where to go instead of a redirect).
            // Only ever a page on this site: a response from anywhere else must not choose where the user goes.
            var stepUp = jqxhr && jqxhr.status === 403 ? jqxhr.getResponseHeader('X-Resgrid-Step-Up') : null;
            var stepUpUrl = null;
            if (stepUp) {
                try { stepUpUrl = new URL(stepUp, window.location.origin); } catch (e) { stepUpUrl = null; }
            }
            if (stepUpUrl && stepUpUrl.origin === window.location.origin) {
                window.location.assign(stepUpUrl.href);
                return;
            }

            // Two-factor setup is required before anything else (Require2FAEnrollmentMiddleware). It sends no step-up header,
            // because the pages it lets through (setup, reauthentication, sign-in, the shared-workstation lock) get this
            // answer for their own calls too and must stay put: Reauthenticate sent back to setup would loop. Only a page
            // the middleware would have redirected (one left open when enforcement started) goes there.
            var enrollment = enrollmentRedirect(jqxhr);
            if (enrollment) {
                var page = window.location.pathname.toLowerCase();
                var allowed = enrollment.allowedPaths.some(function (p) { return page.indexOf(p.toLowerCase()) === 0; });
                if (!allowed && enrollment.url.origin === window.location.origin) {
                    window.location.assign(enrollment.url.href);
                }
                return;
            }

            if (jqxhr && jqxhr.status === 401) {
                window.location.assign(resgrid.absoluteBaseUrl + '/Account/LogOn?returnUrl=' + encodeURIComponent(window.location.pathname + window.location.search));
            }
        });

        $(document).ready(function () {
            $('#top-icons-area').load(resgrid.absoluteBaseUrl + '/User/Department/TopIconsArea');

            const { autocomplete } = window['@algolia/autocomplete-js'];
            const autocompleteHost = document.getElementById('autocomplete');
            if (autocomplete && autocompleteHost) {
                const searchPageUrl = function (q) { return resgrid.absoluteBaseUrl + '/User/Search' + (q ? '?q=' + encodeURIComponent(q) : ''); };
                const searchAllLabel = autocompleteHost.getAttribute('data-search-all-label') || 'Search all results';
                // Always offered while there is text: the full page searches every family, call notes included, with filters and export.
                const searchAllSource = function (q) {
                    return {
                        sourceId: 'search-all',
                        getItems() { return [{ label: searchAllLabel, summary: q, url: searchPageUrl(q) }]; },
                        getItemUrl({ item }) { return item.url; },
                        onSelect(event) { if (event.item && event.item.url) { window.location.assign(event.item.url); } },
                        templates: {
                            item({ item, html }) {
                                return html`<div><a href="${item.url}" style="text-decoration: none; color: inherit;"><strong><i class="fa fa-search"></i> ${item.label}</strong> <span class="text-muted">“${item.summary}”</span></a></div>`;
                            },
                        },
                    };
                };
                autocomplete({
                    container: '#autocomplete',
                    placeholder: autocompleteHost.getAttribute('data-placeholder') || 'Search Resgrid',
                    openOnFocus: true,
                    translations: { submitButtonTitle: autocompleteHost.getAttribute('data-search-button-label') || 'Search' },
                    // The search icon in the box, or Enter without picking a row, opens the full search page: for the typed
                    // text when there is some, otherwise empty and ready for a query.
                    onSubmit({ state }) {
                        window.location.assign(searchPageUrl((state.query || '').trim()));
                    },
                    getSources({ query }) {
                        const q = (query || '').trim();
                        // One round trip serves both sections: system functionality ("Actions") and entity hits.
                        return fetch(resgrid.absoluteBaseUrl + '/User/Search/GetSearchResults?query=' + encodeURIComponent(q))
                            .then(res => res.json())
                            .then(items => {
                                const groups = [];
                                (items || []).forEach(item => {
                                    const name = item.group || 'Results';
                                    let g = groups.find(x => x.name === name);
                                    if (!g) { g = { name: name, items: [] }; groups.push(g); }
                                    g.items.push(item);
                                });
                                const sources = groups.map(g => ({
                                    sourceId: 'search-' + g.name.toLowerCase(),
                                    getItems() { return g.items; },
                                    getItemUrl({ item }) { return item.url; },
                                    onSelect(event) { if (event.item && event.item.url) { window.location.assign(event.item.url); } },
                                    templates: {
                                        header({ html }) {
                                            return html`<div class="aa-SourceHeader"><span class="aa-SourceHeaderTitle">${g.name === 'Actions' ? resgrid.text('Search.GoTo', 'Go to') : g.name}</span><div class="aa-SourceHeaderLine"></div></div>`;
                                        },
                                        item({ item, html }) {
                                            return html`
                                            <div><a href="${item.url}" style="text-decoration: none; color: inherit;">
                                                <h4>${item.label}</h4>
                                                <div>${item.summary || ''}</div></a>
                                            </div>`;
                                        },
                                    },
                                }));
                                if (q.length > 0) { sources.push(searchAllSource(q)); }
                                return sources;
                            })
                            .catch(() => q.length > 0 ? [searchAllSource(q)] : []);
                    },
                });
                // The theme draws the icon with a plain cursor; it is a link to the search page.
                const submitButton = autocompleteHost.querySelector('.aa-SubmitButton');
                if (submitButton) { submitButton.style.cursor = 'pointer'; }
            }

            let lanCookieString = RegExp(".AspNetCore.Culture" + "=[^;]+").exec(document.cookie);
            let langCookieValue = decodeURIComponent(!!lanCookieString ? lanCookieString.toString().replace(/^[^=]+./, "") : "");

            const flagMap = {
                'en': '/images/flags/32/United-States.png',
                'es': '/images/flags/32/Mexico.png',
                'sv': '/images/flags/32/Sweden.png',
                'de': '/images/flags/32/Germany.png',
                'fr': '/images/flags/32/France.png',
                'it': '/images/flags/32/Italy.png',
                'nl': '/images/flags/32/Netherlands.png',
                'pl': '/images/flags/32/Poland.png',
                'uk': '/images/flags/32/Ukraine.png',
                'ar': '/images/flags/32/Saudi-Arabia.png',
                'el': '/images/flags/32/Greece.png'
            };

            if (langCookieValue) {
                for (const [locale, flag] of Object.entries(flagMap)) {
                    if (langCookieValue.indexOf('c=' + locale) > -1) {
                        $('#languageDropdownCurrentLang').attr('src', flag);
                        break;
                    }
                }
            }

            $(".langDropdownSelection").click(function (e) {
                if (e) {
                    e.preventDefault();

                    let target = $(e.currentTarget);
                    let locale = target.data("locale");

                    if (locale) {
                        $('#culture').val(locale);
                        $('#returnUrl').val(window.location.pathname);

                        $('#setLanguageForm').submit();
                    }
                }
            });
        });
    })(main = resgrid.main || (resgrid.main = {}));
})(resgrid || (resgrid = {}));
