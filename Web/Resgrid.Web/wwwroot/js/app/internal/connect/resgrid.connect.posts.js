var resgrid;
(function (resgrid) {
    var connect;
    (function (connect) {
        var posts;
        (function (posts) {
            $(document).ready(function () {
                resgrid.common.analytics.track('Connect Posts');
                $("#postsList").DataTable({
                    ajax: { url: resgrid.absoluteBaseUrl + '/User/Connect/GetPostsList?departmentProfileId=' + departmentProfileId, dataSrc: '' },
                    pageLength: 50,
                    columns: [
                        { data: 'Title', title: resgrid.text('Lists.Title', 'Title'), render: resgrid.textCell },
                        { data: 'CreatedOn', title: resgrid.text('Connect.CreatedOn', 'Created On') },
                        { data: 'ExpiresOn', title: resgrid.text('Connect.ExpiresOn', 'Expires On') },
                        { data: 'CreatedBy', title: resgrid.text('Connect.CreatedBy', 'Created By'), render: resgrid.textCell },
                        {
                            data: 'Id', title: resgrid.text('Actions', 'Actions'), orderable: false, searchable: false,
                            render: function (data) {
                                return '<a class="btn btn-xs btn-primary" href="' + resgrid.absoluteBaseUrl + '/User/Connect/ViewPost?postId=' + data + '">' + resgrid.escapeHtml(resgrid.text('View', 'View')) + '</a> ' +
                                       '<a class="btn btn-xs btn-danger" href="' + resgrid.absoluteBaseUrl + '/User/Connect/DeletePost?postId=' + data + '">' + resgrid.escapeHtml(resgrid.text('Delete', 'Delete')) + '</a>';
                            }
                        }
                    ]
                });
            });
        })(posts = connect.posts || (connect.posts = {}));
    })(connect = resgrid.connect || (resgrid.connect = {}));
})(resgrid || (resgrid = {}));
