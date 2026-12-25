var resgrid;
(function (resgrid) {
    var shifts;
    (function (shifts) {
        var editshiftdetails;
        (function (editshiftdetails) {
            $(document).ready(function () {
                resgrid.common.analytics.track('Shifts - Edit');
                $('.sl2').select2();

                $("#colorPicker").minicolors({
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

                $("#Shift_StartTime").datetimepicker({ datepicker: false, format: 'H:i', step: 15 });
                $("#Shift_StartTime").keypress(function (e) {
                    e.preventDefault();
                });
                $("#Shift_EndTime").datetimepicker({ datepicker: false, format: 'H:i', step: 15 });
                $("#Shift_EndTime").keypress(function (e) {
                    e.preventDefault();
                });

                function initPersonnelSelect2(selector) {
                    $(selector).select2({
                        placeholder: resgrid.terms.apply(resgrid.text('SelectPersonnel', 'Select Personnel...')),
                        allowClear: true,
                        multiple: true,
                        ajax: {
                            url: resgrid.absoluteBaseUrl + '/User/Personnel/GetPersonnelForGridWithFilter',
                            dataType: 'json',
                            processResults: function (data) {
                                return { results: $.map(data, function (u) { return { id: u.UserId, text: u.Name }; }) };
                            }
                        }
                    });
                }

                // A sign-up shift has no personnel pickers and nothing to load.
                if ($("#shiftPersonnel").length === 0) {
                    return;
                }

                var pickers = $("#shiftPersonnel, .groupPersonnelSelect");
                var form = pickers.closest('form');
                var save = form.find('button[type=submit]');
                var retry = $('#retryPersonnel');
                var status = $('#personnelStatus');
                pickers.each(function () { initPersonnelSelect2(this); });

                function loadPersonnel() {
                    $('#PersonnelLoaded').val('false');
                    save.prop('disabled', true);
                    pickers.prop('disabled', true);
                    retry.prop('hidden', true);
                    status.text(status.data('loading'));
                    // Stage each response. A late response from a failed attempt cannot change a retried roster.
                    var selections = [];
                    var loads = pickers.map(function () {
                        var picker = this;
                        var groupId = picker.id === 'shiftPersonnel' ? 0 : picker.name.replace('groupPersonnel_', '');
                        return $.ajax({
                            url: resgrid.absoluteBaseUrl + '/User/Shifts/GetPersonnelForShift',
                            data: { shiftId: $('#Shift_ShiftId').val(), groupId: groupId },
                            dataType: 'json', timeout: 30000
                        }).then(function (data) {
                            if (!Array.isArray(data) || data.some(function (u) { return !u || !u.UserId; })) {
                                return $.Deferred().reject().promise();
                            }
                            selections.push({ picker: picker, users: data });
                        });
                    }).get();

                    $.when.apply($, loads).done(function () {
                        selections.forEach(function (selection) {
                            var picker = $(selection.picker).empty();
                            selection.users.forEach(function (u) {
                                picker.append(new Option(u.Name, u.UserId, true, true));
                            });
                            picker.trigger('change');
                        });
                        $('#PersonnelLoaded').val('true');
                        pickers.prop('disabled', false);
                        save.prop('disabled', false);
                        status.text('');
                    }).fail(function () {
                        status.text(status.data('failed'));
                        retry.prop('hidden', false);
                    });
                }

                form.on('submit', function (event) {
                    if ($('#PersonnelLoaded').val() !== 'true') event.preventDefault();
                });
                retry.on('click', loadPersonnel);
                loadPersonnel();
            });
        })(editshiftdetails = shifts.editshiftdetails || (shifts.editshiftdetails = {}));
    })(shifts = resgrid.shifts || (resgrid.shifts = {}));
})(resgrid || (resgrid = {}));
