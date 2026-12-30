var resgrid;
(function (resgrid) {
	var links;
	(function (links) {
		var viewData;
		(function (viewData) {
			$(document).ready(function () {
				$("#callsList").DataTable({
					ajax: {
						url: resgrid.absoluteBaseUrl + '/User/Links/GetActiveCallsList?linkId=' + linkId,
						dataSrc: ''
					},
					pageLength: 50,
					columns: [
						{ data: 'Number', title: resgrid.text('Lists.Number', 'Number'), type: 'string', render: resgrid.callNumberCell },
						{ data: 'Name', title: resgrid.text('Name', 'Name'), render: resgrid.textCell },
						{ data: 'Timestamp', title: resgrid.text('Timestamp', 'Timestamp') },
						{
							data: null,
							title: resgrid.text('Lists.Priority', 'Priority'),
							orderable: false,
							render: function (data, type, row) {
								return '<span style="background-color:' + resgrid.escapeHtml(row.Color) + ';color:#fff;padding:2px 6px;border-radius:3px;">' + resgrid.escapeHtml(row.Priority) + '</span>';
							}
						}
					]
				});

				$("#unitsList").DataTable({
					ajax: {
						url: resgrid.absoluteBaseUrl + '/User/Links/GetUnitsList?linkId=' + linkId,
						dataSrc: ''
					},
					pageLength: 50,
					columns: [
						{ data: 'Name', title: resgrid.text('Name', 'Name'), render: resgrid.textCell },
						{ data: 'Type', title: resgrid.text('Type', 'Type'), render: resgrid.textCell },
						{ data: 'Station', title: resgrid.text('Station', 'Station'), render: resgrid.textCell },
						{
							data: null,
							title: resgrid.text('State', 'State'),
							orderable: false,
							render: function (data, type, row) {
								return '<span style="background-color:' + resgrid.escapeHtml(row.StateColor) + ';color:' + resgrid.escapeHtml(row.TextColor) + ';padding:2px 6px;border-radius:3px;">' + resgrid.escapeHtml(row.State) + '</span>';
							}
						},
						{ data: 'Timestamp', title: resgrid.text('Timestamp', 'Timestamp') }
					]
				});

				$("#personnelList").DataTable({
					ajax: {
						url: resgrid.absoluteBaseUrl + '/User/Links/GetPersonnelList?linkId=' + linkId,
						dataSrc: ''
					},
					pageLength: 50,
					columns: [
						{ data: 'Name', title: resgrid.text('Name', 'Name'), render: resgrid.textCell },
						{ data: 'Group', title: resgrid.text('Lists.Group', 'Group'), render: resgrid.textCell },
						{ data: 'Roles', title: resgrid.text('Lists.Roles', 'Roles'), render: resgrid.textCell },
						{ data: 'State', title: resgrid.text('Lists.Staffing', 'Staffing'), render: resgrid.textCell },
						{ data: 'Status', title: resgrid.text('RunCard.Status', 'Status'), render: resgrid.textCell },
						{ data: 'UpdatedDate', title: resgrid.text('Timestamp', 'Timestamp') },
						{ data: 'Eta', title: resgrid.text('Lists.Eta', 'ETA'), render: resgrid.textCell }
					]
				});
			});
		})(viewData = links.viewData || (links.viewData = {}));
	})(links = resgrid.links || (resgrid.links = {}));
})(resgrid || (resgrid = {}));
