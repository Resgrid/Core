(function () {
    var editor = document.getElementById("externalVoiceMappings");
    if (!editor) {
        return;
    }

    var rows = editor.querySelector("tbody");
    var template = editor.querySelector("template");
    var add = editor.querySelector("[data-external-voice-add]");
    var maxRows = Number(editor.dataset.maxRows);
    var nextIndex = Number(editor.dataset.nextIndex);

    function updateAddButton() {
        add.disabled = rows.rows.length >= maxRows;
    }

    add.addEventListener("click", function () {
        if (rows.rows.length >= maxRows) {
            return;
        }
        var row = template.content.cloneNode(true);
        row.querySelectorAll("input, select").forEach(function (field) {
            field.name = field.name.replace("__index__", nextIndex);
            if (field.value === "__index__") {
                field.value = nextIndex;
            }
        });
        nextIndex += 1;
        rows.appendChild(row);
        rows.lastElementChild.querySelector("input:not([type=hidden])").focus();
        updateAddButton();
    });

    rows.querySelectorAll("[data-external-voice-remove]").forEach(function (button) {
        button.disabled = false;
    });
    rows.addEventListener("click", function (event) {
        var button = event.target.closest("[data-external-voice-remove]");
        if (button) {
            button.closest("tr").remove();
            updateAddButton();
            add.focus();
        }
    });
    updateAddButton();
})();
