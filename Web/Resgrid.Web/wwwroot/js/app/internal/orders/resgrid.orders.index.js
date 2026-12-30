var resgrid;
(function (resgrid) {
	var orders;
	(function (orders) {
		var index;
		(function (index) {
			$(document).ready(function () {
				resgrid.common.analytics.track('Resource Orders List');

				$("#yourOrdersList").DataTable({
					ajax: {
						url: resgrid.absoluteBaseUrl + '/User/Orders/GetYourOrders',
						dataSrc: ''
					},
					pageLength: 50,
					columns: [
						{ data: 'Title', title: resgrid.text('Lists.Title', 'Title'), render: resgrid.textCell },
						{ data: 'OpenDate', title: resgrid.text('Lists.OpenDate', 'Open Date') },
						{ data: 'Status', title: resgrid.text('RunCard.Status', 'Status') },
						{ data: 'VisibilityName', title: resgrid.text('Lists.Visibility', 'Visibility') },
						{
							data: 'Id',
							title: resgrid.text('Actions', 'Actions'),
							orderable: false,
							searchable: false,
							render: function (data, type, row) {
								return '<a class="btn btn-sm btn-primary" href="' + resgrid.absoluteBaseUrl + '/User/Orders/ViewOrder?orderId=' + data + '">' + resgrid.escapeHtml(resgrid.text('View', 'View')) + '</a> ' +
									'<a class="btn btn-sm btn-info" href="' + resgrid.absoluteBaseUrl + '/User/Orders/EditOrder?orderId=' + data + '">' + resgrid.escapeHtml(resgrid.text('Edit', 'Edit')) + '</a> ' +
									'<a class="btn btn-sm btn-danger" href="' + resgrid.absoluteBaseUrl + '/User/Orders/DeleteOrder?orderId=' + data + '">' + resgrid.escapeHtml(resgrid.text('Delete', 'Delete')) + '</a>';
							}
						}
					]
				});

				$("#othersOrdersList").DataTable({
					ajax: {
						url: resgrid.absoluteBaseUrl + '/User/Orders/GetAvailableOrders',
						dataSrc: ''
					},
					pageLength: 50,
					columns: [
						{ data: 'Title', title: resgrid.text('Lists.Title', 'Title'), render: resgrid.textCell },
						{ data: 'OpenDate', title: resgrid.text('Lists.OpenDate', 'Open Date') },
						{ data: 'Status', title: resgrid.text('RunCard.Status', 'Status') },
						{ data: 'VisibilityName', title: resgrid.text('Lists.Visibility', 'Visibility') },
						{
							data: 'Id',
							title: resgrid.text('Actions', 'Actions'),
							orderable: false,
							searchable: false,
							render: function (data, type, row) {
								return '<a class="btn btn-sm btn-primary" href="' + resgrid.absoluteBaseUrl + '/User/Orders/ViewOrder?orderId=' + data + '">' + resgrid.escapeHtml(resgrid.text('View', 'View')) + '</a> ' +
									'<a class="btn btn-sm btn-success" href="' + resgrid.absoluteBaseUrl + '/User/Orders/FillOrder?orderId=' + data + '">' + resgrid.escapeHtml(resgrid.text('Lists.FillOrder', 'Fill Order')) + '</a>';
							}
						}
					]
				});
			});
		})(index = orders.index || (orders.index = {}));
	})(orders = resgrid.orders || (resgrid.orders = {}));
})(resgrid || (resgrid = {}));
