var userId;
var resgrid;
(function (resgrid) {
    var profile;
    (function (profile) {
        var schedule;
        (function (schedule) {
            var scheduleTable;
            $(document).ready(function () {
                scheduleTable = $("#staffingScheduleGrid").DataTable({
                    ajax: {
                        url: resgrid.absoluteBaseUrl + '/User/Profile/GetScheduledStaffingTasksForGrid?userId=' + userId,
                        dataSrc: ''
                    },
                    pageLength: 50,
                    columns: [
                        { data: 'ScheduleType', title: resgrid.text('Type', 'Type') },
                        { data: 'IsActive', title: resgrid.text('Active', 'Active') },
                        { data: 'SpecifcDate', title: resgrid.text('Date', 'Date') },
                        { data: 'DaysOfWeek', title: resgrid.text('Schedule.DaysOfWeek', 'Days Of Week') },
                        { data: 'Data', title: resgrid.text('Schedule.StaffingTo', 'Staffing To'), render: resgrid.textCell },
                        {
                            data: null,
                            title: resgrid.text('Actions', 'Actions'),
                            orderable: false,
                            searchable: false,
                            render: function (data, type, row) {
                                var html = '<a class="btn btn-sm btn-primary" href="' + resgrid.absoluteBaseUrl + '/User/Profile/EditStaffingSchedule/' + row.ScheduleId + '">' + resgrid.escapeHtml(resgrid.text('Edit', 'Edit')) + '</a> ';
                                if (row.IsActive) {
                                    html += '<a class="btn btn-sm btn-warning" onclick="resgrid.profile.schedule.deactivateSchedule(' + row.ScheduleId + ');">' + resgrid.escapeHtml(resgrid.text('Deactivate', 'Deactivate')) + '</a> ';
                                } else {
                                    html += '<a class="btn btn-sm btn-success" onclick="resgrid.profile.schedule.activateSchedule(' + row.ScheduleId + ');">' + resgrid.escapeHtml(resgrid.text('Activate', 'Activate')) + '</a> ';
                                }
                                html += '<a class="btn btn-sm btn-danger" onclick="resgrid.profile.schedule.deleteSchedule(' + row.ScheduleId + ');">' + resgrid.escapeHtml(resgrid.text('Delete', 'Delete')) + '</a>';
                                return html;
                            }
                        }
                    ]
                });
                $('#checkAllSchedules').on('click', function () {
                    $('#staffingScheduleGrid').find(':checkbox').prop('checked', this.checked);
                });
            });
            // The schedule mutations are antiforgery-validated: each post carries the page's token with the schedule id.
            function mutation(scheduleId) {
                return {
                    scheduleId: scheduleId,
                    __RequestVerificationToken: $('#schedule-antiforgery input[name="__RequestVerificationToken"]').val()
                };
            }
            function activateSchedule(scheduleId) {
                $.ajax({
                    url: resgrid.absoluteBaseUrl + '/User/Profile/ActivateSchedule',
                    contentType: 'application/x-www-form-urlencoded; charset=UTF-8',
                    data: mutation(scheduleId),
                    type: 'POST'
                }).done(function () { refreshGrid(); });
            }
            schedule.activateSchedule = activateSchedule;
            function deactivateSchedule(scheduleId) {
                $.ajax({
                    url: resgrid.absoluteBaseUrl + '/User/Profile/DeactivateSchedule',
                    contentType: 'application/x-www-form-urlencoded; charset=UTF-8',
                    data: mutation(scheduleId),
                    type: 'POST'
                }).done(function () { refreshGrid(); });
            }
            schedule.deactivateSchedule = deactivateSchedule;
            function deleteSchedule(scheduleId) {
                if (confirm(resgrid.text('Schedule.DeleteConfirm', 'Are you sure you want to delete this schedule?'))) {
                    $.ajax({
                        url: resgrid.absoluteBaseUrl + '/User/Profile/DeleteSchedule',
                        contentType: 'application/x-www-form-urlencoded; charset=UTF-8',
                        data: mutation(scheduleId),
                        type: 'POST'
                    }).done(function () { refreshGrid(); });
                }
            }
            schedule.deleteSchedule = deleteSchedule;
            function refreshGrid() {
                if (scheduleTable) {
                    scheduleTable.ajax.reload();
                }
            }
            schedule.refreshGrid = refreshGrid;
        })(schedule = profile.schedule || (profile.schedule = {}));
    })(profile = resgrid.profile || (resgrid.profile = {}));
})(resgrid || (resgrid = {}));
