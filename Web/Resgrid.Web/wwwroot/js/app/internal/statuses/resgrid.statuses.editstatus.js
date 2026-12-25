
var resgrid;
(function (resgrid) {
    var statuses;
    (function (statuses) {
        var editstatus;
        (function (editstatus) {
            $(document).ready(function () {
                resgrid.common.analytics.track('Custom Statuses - Edit');

                let quill = new Quill('#editor-container', {
                    placeholder: '',
                    theme: 'snow'
                });

                $(document).on('submit', '#editCustomStatusesForm', function () {
                    $('#State_Description').val(quill.root.innerHTML);

                    return true;
                });

                $("#buttonColor").minicolors({
                    animationSpeed: 50,
                    animationEasing: 'swing',
                    changeDelay: 0,
                    control: 'hue',
                    defaultValue: '#0080ff',
                    format: 'hex',
                    showSpeed: 100,
                    hideSpeed: 100,
                    inline: false,
                    theme: 'bootstrap'
                });

                $("#textColor").minicolors({
                    animationSpeed: 50,
                    animationEasing: 'swing',
                    changeDelay: 0,
                    control: 'hue',
                    defaultValue: '#0080ff',
                    format: 'hex',
                    showSpeed: 100,
                    hideSpeed: 100,
                    inline: false,
                    theme: 'bootstrap'
                });

                $("#buttonText").change(function () {
                    $("#previewButton").text($("#buttonText").val());
                });
                $("#buttonColor").change(function () {
                    $('#previewButton').css('background', $("#buttonColor").val());
                });
                $("#textColor").change(function () {
                    $('#previewButton').css('color', $("#textColor").val());
                });
                $("#buttonText").keypress(function (e) {
                    if (String.fromCharCode(e.which).match(/[^A-Za-z0-9_ ]/)) {
                        e.preventDefault();
                    }
                });
                $(".numberEntry").keypress(function (e) {
                    if (String.fromCharCode(e.which).match(/^\d+$/)) {
                        e.preventDefault();
                    }
                });
                $('#newStatusModal').on('show.bs.modal', function (event) {
                    $('#buttonText').val('');
                    $('#buttonColor').val('#000000');
                    $('#textColor').val('#FF5733');
                    $('#requireGps').prop('checked', false);
                    $('#detailType').val('0');
                    $('#noteType').val('0');
                    $('#baseType').val('-1');
                    $("#previewButton").text(resgrid.text('CustomStatuses.PreviewButton', 'Preview Button'));
                    $('#previewButton').css('background', "#000000");
                    $('#previewButton').css('color', "#FF5733");
                    $('#buttonColor').minicolors('value', '#000000');
                    $('#textColor').minicolors('value', '#FF5733');
                });

                $('#applySuggestedMeanings').on('click', applySuggestedMeanings);
                loadAiSuggestions();
            });
            // Enhanced AI meanings for options the names gave no keyword hint for. Fetched after the page renders so it never
            // waits on the model; the server returns none unless the department is entitled and the model is confident. They are
            // shown beside the keyword suggestions and applied the same way: only by the button, and saved only by Update.
            function loadAiSuggestions() {
                var table = $('#options');
                if (!table.attr('data-ai-url'))
                    return;
                $.ajax({ url: table.attr('data-ai-url'), type: 'GET', dataType: 'json', cache: false })
                    .done(function (suggestions) {
                        var format = String(table.attr('data-ai-format'));
                        var shown = 0;
                        $.each(suggestions || [], function (i, suggestion) {
                            var idInput = $('#options input[id^="customStateDetailId_"]').filter(function () {
                                return String($(this).val()) === String(suggestion.detailId);
                            }).first();
                            if (!idInput.length)
                                return;
                            var row = idInput.attr('id').substring('customStateDetailId_'.length);
                            var cell = $('#options td[data-meaning-row="' + row + '"]');
                            // Still without a meaning: the administrator may have applied one since the page loaded.
                            if (!cell.length || cell.is('[data-suggested]') || parseInt($('#baseType_' + row).val(), 10) >= 0)
                                return;
                            var current = cell.text();
                            cell.removeClass('text-danger')
                                .attr({ 'data-row': row, 'data-suggested': suggestion.baseType, 'data-suggested-name': suggestion.name })
                                .empty()
                                .append($('<span class="text-danger">').text(current), ' ',
                                    $('<span class="text-info">').text('(' + format.replace('{0}', suggestion.name) + ')'));
                            shown++;
                        });
                        // Applying again is harmless for the keyword suggestions already applied: they set the same values.
                        if (shown > 0) {
                            $('#applySuggestedMeanings').prop('disabled', false).show();
                            $('#suggestedMeaningsApplied').hide();
                        }
                    });
            }
            editstatus.loadAiSuggestions = loadAiSuggestions;
            // Fills in the meanings suggested from the option names. Nothing is saved until the form is submitted (Update).
            function applySuggestedMeanings() {
                $('#options td[data-suggested]').each(function () {
                    var cell = $(this);
                    $('#baseType_' + cell.data('row')).val(cell.data('suggested'));
                    cell.empty().append($('<span class="text-success">').text(cell.data('suggestedName')));
                });
                $('#applySuggestedMeanings').prop('disabled', true);
                $('#suggestedMeaningsApplied').show();

                // Recount: options the names gave no hint for still have no meaning.
                var remaining = $('#options input[id^="baseType_"]').filter(function () { return parseInt($(this).val(), 10) < 0; }).length;
                var header = $('#missingMeaningsHeader');
                if (remaining > 0)
                    header.text(String(header.data('format')).replace('{0}', remaining));
                else
                    header.hide();
            }
            editstatus.applySuggestedMeanings = applySuggestedMeanings;
            function hiddenInput(name, value) {
                return $('<input type="hidden">').attr({ id: name, name: name }).val(value);
            }
            function addOption() {
                $('#newStatusModal').modal('hide');
                resgrid.statuses.editstatus.optionsCount++;
                var n = editstatus.optionsCount;
                var buttonText = $('#buttonText').val();
                var buttonColor = $('#buttonColor').val();
                var textColor = $('#textColor').val();
                var baseTypeVal = $('#baseType').length ? $('#baseType').val() : '-1';
                var detailTypeVal = $('#detailType').length ? $('#detailType').val() : '0';
                var noteTypeVal = $('#noteType').length ? $('#noteType').val() : '0';
                var requireGpsVal = $('#requireGps').length && $('#requireGps').is(':checked') ? 'on' : 'false';

                // Built with jQuery, never by concatenating markup, so a typed or pasted value cannot become HTML or
                // break out of an attribute.
                var row = $('<tr>');
                row.append($('<td>').append($('<input type="number" min="0" value="0" class="numberEntry">').attr({ id: 'order_' + n, name: 'order_' + n })));
                row.append($('<td>').text(buttonText).append(hiddenInput('buttonText_' + n, buttonText), hiddenInput('baseType_' + n, baseTypeVal)));
                row.append($('<td>').append(
                    $('<a class="btn btn-default" role="button">').css({ color: textColor, background: buttonColor }).text(buttonText),
                    hiddenInput('buttonColor_' + n, buttonColor),
                    hiddenInput('textColor_' + n, textColor),
                    hiddenInput('detailType_' + n, detailTypeVal),
                    hiddenInput('noteType_' + n, noteTypeVal),
                    hiddenInput('requireGps_' + n, requireGpsVal)));
                // What the new option means (its base type), as picked in the dialog.
                row.append($('<td style="font-size: 13px;">').text($('#baseType').length ? $('#baseType option:selected').text() : ''));
                // Unit and personnel sets show a Next statuses column; a new option has none until it is saved and edited.
                if (String($('#options').data('hasNext')) === 'true') {
                    row.append($('<td>'));
                }
                row.append($('<td style="text-align:center;">').append(
                    $('<a class="btn btn-xs btn-danger">').attr('data-original-title', resgrid.text('CustomStatuses.RemoveOption', 'Remove this option')).text(resgrid.text('Remove', 'Remove'))
                        .on('click', function () { $(this).closest('tr').remove(); })));
                $('#options tbody').first().append(row);
            }
            editstatus.addOption = addOption;
            function isNumber(evt) {
                evt = (evt) ? evt : window.event;
                var charCode = (evt.which) ? evt.which : evt.keyCode;
                if (charCode > 31 && (charCode < 48 || charCode > 57)) {
                    return false;
                }
                return true;
            }
            editstatus.isNumber = isNumber;
        })(editstatus = statuses.editstatus || (statuses.editstatus = {}));
    })(statuses = resgrid.statuses || (resgrid.statuses = {}));
})(resgrid || (resgrid = {}));
