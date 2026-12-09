/*
 * Shifts -> Packs (SM9): editable row lists without inline handlers (CSP-safe).
 *  - [data-sp-list]: a list container; its direct children with [data-sp-item] are the rows (nested lists allowed).
 *  - [data-sp-add="templateId"]: clones <template id="templateId"> into the first [data-sp-list] inside the closest [data-sp-box].
 *  - [data-sp-remove]: removes the closest [data-sp-item].
 *  - form[data-sp-form]: on submit every [data-sp-name] input gets its name with {0}, {1}... replaced by the row index at each depth
 *    (outermost first), so the posted lists are always numbered 0..n without gaps.
 */
(function () {
    'use strict';

    function rows(list) {
        var result = [];
        for (var i = 0; i < list.children.length; i++) {
            if (list.children[i].hasAttribute('data-sp-item')) {
                result.push(list.children[i]);
            }
        }
        return result;
    }

    // The first control a keyboard user can type in: a hidden input (a template's key) or a disabled one cannot take focus.
    var editable = 'input:not([type="hidden"]):not([disabled]), select:not([disabled]), textarea:not([disabled])';

    function firstEditable(row) {
        var controls = row.querySelectorAll(editable);
        for (var i = 0; i < controls.length; i++) {
            if (controls[i].getClientRects().length > 0) {
                return controls[i];
            }
        }
        return null;
    }

    function renumber(form) {
        var inputs = form.querySelectorAll('[data-sp-name]');
        for (var i = 0; i < inputs.length; i++) {
            var input = inputs[i];
            var indices = [];
            var item = input.closest('[data-sp-item]');
            while (item) {
                var list = item.parentElement;
                indices.unshift(rows(list).indexOf(item));
                item = list.parentElement ? list.parentElement.closest('[data-sp-item]') : null;
            }
            var name = input.getAttribute('data-sp-name');
            for (var depth = 0; depth < indices.length; depth++) {
                name = name.split('{' + depth + '}').join(String(indices[depth]));
            }
            input.setAttribute('name', name);
        }
    }

    document.addEventListener('click', function (e) {
        var add = e.target.closest ? e.target.closest('[data-sp-add]') : null;
        if (add) {
            e.preventDefault();
            var template = document.getElementById(add.getAttribute('data-sp-add'));
            var box = add.closest('[data-sp-box]');
            var list = box ? box.querySelector('[data-sp-list]') : null;
            if (template && list && template.content && template.content.firstElementChild) {
                var row = template.content.firstElementChild.cloneNode(true);
                list.appendChild(row);
                var first = firstEditable(row);
                if (first) {
                    first.focus();
                }
            }
            return;
        }
        var remove = e.target.closest ? e.target.closest('[data-sp-remove]') : null;
        if (remove) {
            e.preventDefault();
            var item = remove.closest('[data-sp-item]');
            if (item && item.parentElement) {
                item.parentElement.removeChild(item);
            }
        }
    });

    document.addEventListener('submit', function (e) {
        var form = e.target;
        if (form && form.hasAttribute && form.hasAttribute('data-sp-form')) {
            renumber(form);
        }
    }, true);
})();
