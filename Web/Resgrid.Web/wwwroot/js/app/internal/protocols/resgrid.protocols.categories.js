(() => {
    const list = document.getElementById("categoryApprovers");
    if (!list) return;
    const add = document.getElementById("addApprovalStep");
    const template = document.getElementById("approvalStep");

    function refresh() {
        add.disabled = list.children.length >= 10;
        const namedApprovers = new Map();
        for (const select of list.querySelectorAll("select")) {
            const value = select.value.toLowerCase();
            if (value.startsWith("u:")) namedApprovers.set(value, (namedApprovers.get(value) || 0) + 1);
        }
        for (const row of list.children) {
            row.querySelector('[data-step="up"]').disabled = !row.previousElementSibling;
            row.querySelector('[data-step="down"]').disabled = !row.nextElementSibling;
            const select = row.querySelector("select");
            select.setCustomValidity(namedApprovers.get(select.value.toLowerCase()) > 1 ? list.dataset.duplicateApprover : "");
            for (const option of select.options) {
                option.disabled = !option.selected && namedApprovers.has(option.value.toLowerCase());
            }
        }
    }

    add.addEventListener("click", () => {
        if (list.children.length >= 10) return;
        list.append(template.content.cloneNode(true));
        refresh();
        list.lastElementChild.querySelector("select").focus();
    });
    list.addEventListener("click", event => {
        const button = event.target.closest("[data-step]");
        if (!button) return;
        const row = button.closest("li");
        switch (button.dataset.step) {
            case "up": row.previousElementSibling.before(row); break;
            case "down": row.nextElementSibling.after(row); break;
            case "remove": row.remove(); break;
        }
        refresh();
        (row.isConnected ? row.querySelector("select") : add).focus();
    });
    list.addEventListener("change", refresh);
    refresh();
})();
