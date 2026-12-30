(function () {
    'use strict';
    const settings = JSON.parse(document.getElementById('inventory-settings').textContent);
    const message = document.getElementById('inventory-message');
    // Held by reference: when the grant runs out the wrapper (and this form) leaves the DOM, where getElementById no longer finds it.
    const pageForm = document.getElementById('inventory-page');
    let refreshAfterRenewal = false;
    // A command posted from inside a modal reports back inside that modal; the page
    // level banner is only used for commands that live on the page itself.
    function notify(form, body, kind) {
        const dialog = form && form.closest('.modal-content');
        const target = (dialog && dialog.querySelector('.rgw-modal-message')) || message;
        target.textContent = body;
        target.className = target === message
            ? 'alert ' + (kind || 'alert-info')
            : 'alert rgw-modal-message rgw-visible ' + (kind || 'alert-info');
        target.hidden = false;
        if (target.scrollIntoView) target.scrollIntoView({ block: 'nearest' });
    }
    function hidden(form, name, value) {
        let field = form.querySelector('input[name="' + name + '"]');
        if (!field) { field = document.createElement('input'); field.type = 'hidden'; field.name = name; form.appendChild(field); }
        field.value = value || '';
    }
    document.querySelectorAll('form.inventory-navigation, form.inventory-command, form.rg-signature-form').forEach(form => {
        if (form.method.toLowerCase() !== 'post') return;
        if (settings.grant) { hidden(form, '__ResgridProtectedGrant', settings.grant); hidden(form, '__ResgridProtectedGrantExpiresOn', settings.expiry); }
    });
    settings.grant = null; document.getElementById('inventory-settings').textContent = '';
    $(function () {
    document.querySelectorAll('form.inventory-navigation, form.inventory-command, form.rg-signature-form').forEach(form => {
        if (form.method.toLowerCase() === 'post' && settings.protectedData && window.resgridAdpReveal) window.resgridAdpReveal.bindForm(form);
    });
    document.querySelectorAll('form.inventory-command').forEach(form => form.addEventListener('submit', async event => {
        if (event.defaultPrevented) return;
        event.preventDefault(); if (form.dataset.sending) return; form.dataset.sending = 'true';
        try {
            if (form.classList.contains('inventory-kit-issue')) {
                const assets = Array.from(form.querySelectorAll('select[name$=".AssetId"]')).map(field => field.value);
                if (assets.some(value => !value) || new Set(assets).size !== assets.length) throw new Error(settings.failed);
            }
            const response = await fetch(form.action, { method: 'POST', body: new FormData(form), credentials: 'same-origin', cache: 'no-store', headers: { 'X-Requested-With': 'XMLHttpRequest' } });
            const result = await response.json();
            if (!response.ok) throw new Error(result.message || settings.failed);
            const pendingAsset = form.dataset.inventoryCreateAsset === 'true' && !(result.currentLocationId || result.CurrentLocationId);
            if (result.awaitingWitness || result.AwaitingWitness || pendingAsset) { notify(form, settings.witness + ' ' + form.querySelector('[name="RequestId"]').value, 'alert-warning'); return; }
            // The grant ran out while the command was in flight, so the page is held off the DOM. The command is committed (not an
            // error): the result is reloaded once a re-verify brings a live grant back, instead of the stale held form.
            if (!pageForm.isConnected) { refreshAfterRenewal = true; return; }
            ['__ResgridProtectedGrant', '__ResgridProtectedGrantExpiresOn'].forEach(name => { const field = form.querySelector('[name="' + name + '"]'); if (field) hidden(pageForm, name, field.value); });
            pageForm.submit();
        } catch (error) { notify(form, error.message || settings.failed, 'alert-danger'); }
        finally { delete form.dataset.sending; }
    }));
    });
    let fieldSequence = 0;
    document.querySelectorAll('form.inventory-command').forEach(form => {
        const movement = form.querySelector('[name="Lines[0].Type"]');
        const cost = form.querySelector('[name="Lines[0].UnitCost"]');
        if (!movement || !cost) return;
        const refreshCost = () => { cost.disabled = movement.value !== '1'; };
        movement.addEventListener('change', refreshCost); refreshCost();
    });
    function refreshKitLines(lines) {
        Array.from(lines.children).forEach((row, index) => {
            row.querySelectorAll('[name]').forEach(field => { field.name = field.name.replace(/^Lines\[\d+\]/, 'Lines[' + index + ']'); });
            row.querySelector('.inventory-remove-line').disabled = lines.children.length === 1;
        });
    }
    document.querySelectorAll('form.inventory-kit').forEach(form => {
        const lines = form.querySelector('.inventory-kit-lines');
        refreshKitLines(lines);
        form.addEventListener('click', event => {
            const add = event.target.closest('.inventory-add-line'), remove = event.target.closest('.inventory-remove-line');
            if (add && lines.children.length < 100) {
                const row = lines.firstElementChild.cloneNode(true);
                row.querySelectorAll('[name]').forEach(field => {
                    const label = row.querySelector('label[for="' + field.id + '"]');
                    field.id = 'inventory-added-' + (++fieldSequence);
                    if (label) label.htmlFor = field.id;
                    field.value = field.type === 'number' ? '1' : '';
                });
                lines.appendChild(row);
            }
            if (remove && lines.children.length > 1) remove.closest('.inventory-kit-line').remove();
            refreshKitLines(lines);
        });
    });
    window.resgridAdpPageRevealed = () => { if (window.resgridAdpReveal) window.resgridAdpReveal.submitWithGrant(pageForm); };
    // A re-verify restores the held page first; a command that completed while it was held then reloads the committed result.
    window.resgridAdpPageRenewed = () => {
        if (!refreshAfterRenewal || !window.resgridAdpReveal) return;
        refreshAfterRenewal = false;
        window.resgridAdpReveal.submitWithGrant(pageForm);
    };
    // Grant expiry on a page rendered revealed: the content leaves the DOM (held in the reveal module's memory only); unsaved input waits for a
    // re-verify, otherwise the page is replaced by the withheld index.
    window.resgridAdpPageConcealed = () => { window.resgridAdpReveal.concealServerContent({ hold: document.querySelector('.wrapper-content'), withheldUrl: settings.index }); };
})();
