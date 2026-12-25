var resgrid;
(function (resgrid) {
    var profile;
    (function (profile) {
        var reporting;
        (function (reporting) {
            var reportingTable;
            $(document).ready(function () {
                reportingTable = $("#reportingScheduleGrid").DataTable({
                    ajax: {
                        url: resgrid.absoluteBaseUrl + '/User/Profile/GetScheduledReportingForGrid',
                        dataSrc: ''
                    },
                    pageLength: 50,
                    columns: [
                        { data: 'Data', title: resgrid.text('Schedule.Report', 'Report') },
                        { data: 'ScheduleType', title: resgrid.text('Type', 'Type') },
                        { data: 'IsActive', title: resgrid.text('Active', 'Active') },
                        { data: 'SpecifcDate', title: resgrid.text('Date', 'Date') },
                        { data: 'DaysOfWeek', title: resgrid.text('Schedule.DaysOfWeek', 'Days Of Week') },
                        {
                            data: null,
                            title: resgrid.text('Actions', 'Actions'),
                            orderable: false,
                            searchable: false,
                            render: function (data, type, row) {
                                var html = '<a class="btn btn-sm btn-primary" href="' + resgrid.absoluteBaseUrl + '/User/Profile/EditScheduledReport?scheduleId=' + row.ScheduleId + '">' + resgrid.escapeHtml(resgrid.text('Edit', 'Edit')) + '</a> ';
                                if (row.IsActive) {
                                    html += '<a class="btn btn-sm btn-warning" onclick="resgrid.profile.reporting.deactivateSchedule(' + row.ScheduleId + ');">' + resgrid.escapeHtml(resgrid.text('Deactivate', 'Deactivate')) + '</a> ';
                                } else {
                                    html += '<a class="btn btn-sm btn-success" onclick="resgrid.profile.reporting.activateSchedule(' + row.ScheduleId + ');">' + resgrid.escapeHtml(resgrid.text('Activate', 'Activate')) + '</a> ';
                                }
                                html += '<a class="btn btn-sm btn-danger" onclick="resgrid.profile.reporting.deleteSchedule(' + row.ScheduleId + ');">' + resgrid.escapeHtml(resgrid.text('Delete', 'Delete')) + '</a>';
                                return html;
                            }
                        }
                    ]
                });
                $('#checkAllSchedules').on('click', function () {
                    $('#reportingScheduleGrid').find(':checkbox').prop('checked', this.checked);
                });
            });
            function activateSchedule(scheduleId) {
                $.ajax({
                    url: resgrid.absoluteBaseUrl + '/User/Profile/ActivateScheduledReport',
                    contentType: 'application/x-www-form-urlencoded; charset=UTF-8',
                    data: {
                        scheduleId: scheduleId,
                        __RequestVerificationToken: $('#reporting-antiforgery input[name="__RequestVerificationToken"]').val()
                    },
                    type: 'POST'
                }).done(function () { refreshGrid(); }).fail(reportFailure);
            }
            reporting.activateSchedule = activateSchedule;
            function deactivateSchedule(scheduleId) {
                $.ajax({
                    url: resgrid.absoluteBaseUrl + '/User/Profile/DeactivateScheduledReport',
                    contentType: 'application/x-www-form-urlencoded; charset=UTF-8',
                    data: {
                        scheduleId: scheduleId,
                        __RequestVerificationToken: $('#reporting-antiforgery input[name="__RequestVerificationToken"]').val()
                    },
                    type: 'POST'
                }).done(function () { refreshGrid(); }).fail(reportFailure);
            }
            reporting.deactivateSchedule = deactivateSchedule;
            function deleteSchedule(scheduleId) {
                if (confirm(resgrid.text('Schedule.DeleteConfirm', 'Are you sure you want to delete this schedule?'))) {
                    $.ajax({
                        url: resgrid.absoluteBaseUrl + '/User/Profile/DeleteScheduledReport',
                        contentType: 'application/x-www-form-urlencoded; charset=UTF-8',
                        data: {
                            scheduleId: scheduleId,
                            __RequestVerificationToken: $('#reporting-antiforgery input[name="__RequestVerificationToken"]').val()
                        },
                        type: 'POST'
                    }).done(function () { refreshGrid(); }).fail(reportFailure);
                }
            }
            reporting.deleteSchedule = deleteSchedule;
            function refreshGrid() {
                $('#reporting-error').prop('hidden', true);
                if (reportingTable) {
                    reportingTable.ajax.reload();
                }
            }
            reporting.refreshGrid = refreshGrid;
            function reportFailure(xhr) {
                if (xhr.status !== 401) $('#reporting-error').prop('hidden', false);
            }
        })(reporting = profile.reporting || (profile.reporting = {}));
    })(profile = resgrid.profile || (resgrid.profile = {}));
})(resgrid || (resgrid = {}));
