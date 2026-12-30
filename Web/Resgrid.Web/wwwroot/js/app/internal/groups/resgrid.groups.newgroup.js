
var resgrid;
(function (resgrid) {
	var groups;
	(function (groups) {
		var newgroup;
		(function (newgroup) {
			$(document).ready(function () {
				// The radios carry ids (the page re-renders with the posted type checked after a validation error).
				if ($('#groupTypeOrgRadio, .groupTypeOrgRadio').is(':checked')) {
					$("#ParentFields").show();
					$("#StationAddress").hide();
					$("#StationIcon").hide();
				}
				else if ($('#groupTypeStationRadio, .groupTypeStationRadio').is(':checked')) {
					$("#ParentFields").hide();
					$("#StationAddress").show();
					$("#StationIcon").show();
				}
				else {
					$("#ParentFields").hide();
					$("#StationAddress").hide();
					$("#StationIcon").hide();
				}
				var groupUrl = resgrid.absoluteBaseUrl + '/User/Department/GetRecipientsForGrid?filter=3&filterNotInGroup=true';

				function showDuplicateError(userName) {
					var alertId = 'groupDuplicateAlert';
					$('#' + alertId).remove();
					var alertHtml = '<div id="' + alertId + '" class="alert alert-danger alert-dismissible" role="alert">' +
						'<button type="button" class="close" data-dismiss="alert" aria-label="' + resgrid.escapeHtml(resgrid.text('Close', 'Close')) + '"><span aria-hidden="true">&times;</span></button>' +
						'<strong>' + resgrid.escapeHtml(resgrid.text('ErrorLabel', 'Error:')) + '</strong> ' +
						resgrid.escapeHtml(resgrid.text('Groups.DuplicateMember', '{0} is already added to the other list. A user can only be a member or an admin, not both.', userName)) +
						'</div>';
					$('.ibox-content form').prepend(alertHtml);
					$('html, body').animate({ scrollTop: 0 }, 'fast');
				}

				function getSelectedIds(selector) {
					return $(selector).val() || [];
				}

				function initGroupSelect2(selector, otherSelector) {
					$(selector).select2({
						placeholder: resgrid.text('SelectUsers', 'Select users...'),
						allowClear: true,
						multiple: true,
						ajax: {
							url: groupUrl,
							dataType: 'json',
							processResults: function (data) {
								return { results: $.map(data, function (u) { return { id: u.Id, text: u.Name }; }) };
							}
						}
					}).on('select2:select', function (e) {
						var selectedId = e.params.data.id;
						var selectedName = e.params.data.text;
						var otherIds = getSelectedIds(otherSelector);
						if (otherIds.indexOf(selectedId) !== -1) {
							// Remove from this list
							var currentVals = getSelectedIds(selector).filter(function (v) { return v !== selectedId; });
							$(selector).val(currentVals).trigger('change');
							showDuplicateError(selectedName);
						}
					});
				}

				initGroupSelect2("#groupAdmins", "#groupUsers");
				initGroupSelect2("#groupUsers", "#groupAdmins");
				$("#getPrintersButton").click(function () {
					if ($('#apiKey').val()) {
						$.ajax({
							url: resgrid.absoluteBaseUrl + '/User/Department/GetPrinterNetPrinters?key=' + $('#apiKey').val(),
							contentType: 'application/json; charset=utf-8',
							type: 'GET'
						}).done(function (results) {
							$('#printersTableBody').empty();
							var tableHtml = '';
							$.each(results, function (index, value) {
								var tr = '<tr>';
								tr += '<td>' + resgrid.escapeHtml(resgrid.text('Groups.PrinterOnComputer', '{0} on {1}', value.Name, value.Computer.Name)) + '</td>';
								tr += `<td><a class="btn btn-xs btn-primary select-printer" data-printer-id="${resgrid.escapeHtml(value.Id)}" data-printer-name="${resgrid.escapeHtml(value.Name.replace(/\//g, "-").replace(/ /g, "_"))}" data-dismiss="modal">${resgrid.escapeHtml(resgrid.text('Groups.SelectPrinter', 'Select this Printer'))}</a></td>`;
								tr += '</tr>';
								tableHtml += tr;
							});
							//resgrid.showProgress($("#personnelGrid"), false);
							$('#printersTableBody').html(tableHtml);
						});
					}
				});
				// Printer names come from PrintNode; pass them through data attributes, never an inline onclick string.
				$('#printersTableBody').on('click', '.select-printer', function () {
					resgrid.groups.newgroup.selectPrinter($(this).attr('data-printer-id'), $(this).attr('data-printer-name'));
				});
			});
			function selectPrinter(printerId, printerName) {
				$("#PrinterId").val(printerId);
				$("#PrinterApiKey").val($('#apiKey').val());
				$("#PrinterName").val(printerName);
			}
			newgroup.selectPrinter = selectPrinter;
			function showParentFields() {
				$("#ParentFields").show();
				$("#StationAddress").hide();
				$("#StationIcon").hide();
			}
			newgroup.showParentFields = showParentFields;
			function showAddressFields() {
				$("#ParentFields").hide();
				$("#StationAddress").show();
				$("#StationIcon").show();
			}
			newgroup.showAddressFields = showAddressFields;
		})(newgroup = groups.newgroup || (groups.newgroup = {}));
	})(groups = resgrid.groups || (resgrid.groups = {}));
})(resgrid || (resgrid = {}));
