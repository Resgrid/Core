var resgrid;
(function (resgrid) {
    var security;
    (function (security) {
        var audits;
        (function (audits) {
            $(document).ready(function () {
                resgrid.common.analytics.track('Security Audits');

                var textRenderer = $.fn.dataTable.render.text();
                // Localized text written by Audits.cshtml; table is the DataTables "language" option.
                var strings = window.resgridAuditLogStrings;
                var successfulHtml = textRenderer.display(strings.successful);
                var failedHtml = textRenderer.display(strings.failed);
                var viewHtml = textRenderer.display(strings.view);
                var exportLink = $('#auditLogExport');
                var exportBase = exportLink.attr('href');

                // The server pages, filters (type, department-local days) and orders newest first, so the table neither sorts nor
                // searches on its own: every draw asks for one page of the filtered rows.
                function filters() {
                    return {
                        type: $('#auditLogTypeFilter').val() || '',
                        from: $('#auditLogDateFrom').val() || '',
                        to: $('#auditLogDateTo').val() || ''
                    };
                }

                function refreshExportLink() {
                    exportLink.attr('href', exportBase + '?' + $.param(filters()));
                }

                var table = $("#auditLogsList").DataTable({
                    serverSide: true,
                    processing: true,
                    searching: false,
                    ordering: false,
                    ajax: {
                        url: resgrid.absoluteBaseUrl + '/User/Security/GetAuditLogsList',
                        type: 'GET',
                        data: function (request) {
                            var current = filters();
                            return {
                                draw: request.draw,
                                start: request.start,
                                length: request.length,
                                type: current.type,
                                from: current.from,
                                to: current.to
                            };
                        }
                    },
                    pageLength: 50,
                    lengthMenu: [25, 50, 100],
                    language: strings.table,
                    columns: [
                        {
                            data: 'AuditLogId',
                            title: '',
                            render: function (data) {
                                return '<input type="checkbox" id="selectAuditLog_' + data + '" name="selectAuditLog_' + data + '" />';
                            }
                        },
                        { data: 'Timestamp', title: strings.columns.timestamp, render: textRenderer },
                        { data: 'Type', title: strings.columns.type, render: textRenderer },
                        { data: 'Name', title: strings.columns.loggedBy, render: textRenderer },
                        {
                            data: 'Successful',
                            title: strings.columns.result,
                            render: function (data, type) {
                                if (type === 'display') {
                                    return data
                                        ? '<span class="label label-success">' + successfulHtml + '</span>'
                                        : '<span class="label label-danger">' + failedHtml + '</span>';
                                }

                                return data ? strings.successful : strings.failed;
                            }
                        },
                        { data: 'Message', title: strings.columns.message, render: textRenderer },
                        {
                            data: 'AuditLogId',
                            title: strings.columns.actions,
                            render: function (data) {
                                return '<a class="btn btn-sm btn-primary" href="' + resgrid.absoluteBaseUrl + '/User/Security/ViewAudit?auditLogId=' + encodeURIComponent(data) + '">' + viewHtml + '</a>';
                            }
                        }
                    ]
                });

                table.on('draw', function () {
                    $('#auditLogsList thead th:first').html('<label><input type="checkbox" id="checkAllAuditLogs"/></label>');
                });

                $(document).on('click', '#checkAllAuditLogs', function () {
                    $('#auditLogsList tbody :checkbox').prop('checked', this.checked);
                });

                $('#auditLogTypeFilter, #auditLogDateFrom, #auditLogDateTo').on('change', function () {
                    refreshExportLink();
                    // Back to the first page of the new filter.
                    table.ajax.reload(null, true);
                });

                refreshExportLink();
            });
        })(audits = security.audits || (security.audits = {}));
    })(security = resgrid.security || (resgrid.security = {}));
})(resgrid || (resgrid = {}));
