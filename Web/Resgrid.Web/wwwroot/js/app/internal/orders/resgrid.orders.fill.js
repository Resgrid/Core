var resgrid;
(function (resgrid) {
	var orders;
	(function (orders) {
		var fill;
		(function (fill) {
			$(document).ready(function () {
				resgrid.common.analytics.track('Resource Orders - Fill');

				resgrid.orders.fill.itemCount = 0;
			});

			function addItem(element) {
				$('#' + element).first().append("<div class='col-md-2'><dl><dt>" + resgrid.escapeHtml(resgrid.text('Lists.ContactName', 'Contact Name')) + "</dt><dd><input type='text' class='form-control' placeholder='" + resgrid.escapeHtml(resgrid.text('Lists.ContactNamePlaceholder', 'Contact name')) + "' id='contactName_" + fill.itemCount + "' name='contactName_" + fill.itemCount + "'></dd></dl></div><div class='col-md-2'><dl><dt>" + resgrid.escapeHtml(resgrid.text('Lists.ContactInfo', 'Contact Info')) + "</dt><dd><input type='text' class='form-control' placeholder='" + resgrid.escapeHtml(resgrid.text('Lists.ContactNumberPlaceholder', 'Contact number')) + "' id='contactNumber_" + fill.itemCount + "' name='contactNumber_" + fill.itemCount + "'></dd></dl></div><div class='col-md-3'><dl><dt>" + resgrid.escapeHtml(resgrid.text('Note', 'Note')) + "</dt><dd><input type='text' class='form-control' placeholder='" + resgrid.escapeHtml(resgrid.text('Lists.FillNotePlaceholder', 'Note for this fill')) + "' id='note_" + fill.itemCount + "' name='note_" + fill.itemCount + "'></dd></dl></div><div class='col-md-2'><dl><dt>" + resgrid.escapeHtml(resgrid.text('Lists.LeadUser', 'Lead User')) + "</dt><dd><select id='leadUser_" + fill.itemCount + "' name='leadUser_" + fill.itemCount + "' style='padding-left: 0; width: 100%;'></select></dd></dl></div><div class='col-md-2'><dl><dt>" + resgrid.escapeHtml(resgrid.text('Lists.FillUnits', 'Fill Units')) + "</dt><dd><select id='units_" + fill.itemCount + "' name='units_" + fill.itemCount + "'></select></dd></dl></div><div class='col-md-1'><dl><dt>&nbsp;</dt><dd><a class='btn btn-xs btn-success' onclick='resgrid.orders.fill.saveFill(event, " + fill.itemCount + ");'>" + resgrid.escapeHtml(resgrid.text('Lists.SubmitFill', 'Submit Fill')) + "</a></dd></dl></div>");

				$("#" + "units_" + fill.itemCount).select2({
					placeholder: resgrid.text('Lists.SelectFillUnits', 'Select units to fill in this item...'),
					allowClear: true,
					multiple: true,
					ajax: {
						url: resgrid.absoluteBaseUrl + '/User/Units/GetUnits',
						dataType: 'json',
						processResults: function (data) {
							return { results: $.map(data, function (u) { return { id: u.UnitId, text: u.Name }; }) };
						}
					}
				});

				$("#" + "leadUser_" + fill.itemCount).select2({
					placeholder: resgrid.text('Lists.SelectLeadUser', 'Select the lead User...'),
					allowClear: true,
					ajax: {
						url: resgrid.absoluteBaseUrl + '/User/Personnel/GetPersonnelForGrid',
						dataType: 'json',
						processResults: function (data) {
							return { results: $.map(data, function (u) { return { id: u.UserId, text: u.Name }; }) };
						}
					}
				});

				resgrid.orders.fill.itemCount++;
			}
			fill.addItem = addItem;

			function saveFill(event, count) {
				if ($('#contactName_' + count).val() === null || $('#contactName_' + count).val() == '') {
					swal({
						title: resgrid.text('Lists.MissingValue', 'Missing Value'),
						text: resgrid.text('Lists.MissingContactName', 'You need to supply a Contact Name'),
						type: "error",
						showCancelButton: false,
						confirmButtonColor: "#DD6B55",
						confirmButtonText: resgrid.text('Ok', 'Ok'),
						closeOnConfirm: false
					});

					return;
				}

				if ($('#contactNumber_' + count).val() === null || $('#contactNumber_' + count).val() == '') {
					swal({
						title: resgrid.text('Lists.MissingValue', 'Missing Value'),
						text: resgrid.text('Lists.MissingContactNumber', 'You need to supply a Contact Number (Info)'),
						type: "error",
						showCancelButton: false,
						confirmButtonColor: "#DD6B55",
						confirmButtonText: resgrid.text('Ok', 'Ok'),
						closeOnConfirm: false
					});

					return;
				}

				if ($('#leadUser_' + count).val() === null || $('#leadUser_' + count).val() == '') {
					swal({
						title: resgrid.text('Lists.MissingValue', 'Missing Value'),
						text: resgrid.text('Lists.MissingLeadUser', 'You need to supply a Lead User from the dropdown'),
						type: "error",
						showCancelButton: false,
						confirmButtonColor: "#DD6B55",
						confirmButtonText: resgrid.text('Ok', 'Ok'),
						closeOnConfirm: false
					});

					return;
				}

				if ($('#units_' + count).val() === null || $('#units_' + count).val() == '') {
					swal({
						title: resgrid.text('Lists.MissingValue', 'Missing Value'),
						text: resgrid.text('Lists.MissingFillUnits', 'You need to select the units you want to use to fill this item'),
						type: "error",
						showCancelButton: false,
						confirmButtonColor: "#DD6B55",
						confirmButtonText: resgrid.text('Ok', 'Ok'),
						closeOnConfirm: false
					});

					return;
				}

				var units = $('#units_' + count).val();
				if (units.length > window['unitFillItem_' + count]) {
					swal({
						title: resgrid.text('Lists.TooManyUnits', 'Too Many Units'),
						text: resgrid.text('Lists.TooManyUnitsText', 'You have selected too many units to fill this over what was needed. The item only needs {0} units and you have selected {1} to fill this item.', window['unitFillItem_' + count], units.length),
						type: "error",
						showCancelButton: false,
						confirmButtonColor: "#DD6B55",
						confirmButtonText: resgrid.text('Ok', 'Ok'),
						closeOnConfirm: false
					});

					return;
				}

				if (units.length != window['unitFillItem_' + count] && allowPartialFills === 'False') {
					swal({
						title: resgrid.text('Lists.PartialFillsNotAllowed', 'Partial Fills Not Allowed'),
						text: resgrid.text('Lists.PartialFillsNotAllowedText', 'This order requires the entire request to be filled by one fill. The item needs {0} units and you have selected {1} to fill this item.', window['unitFillItem_' + count], units.length),
						type: "error",
						showCancelButton: false,
						confirmButtonColor: "#DD6B55",
						confirmButtonText: resgrid.text('Ok', 'Ok'),
						closeOnConfirm: false
					});

					return;
				}

				$.post("/User/Orders/FillItem", {
					__RequestVerificationToken: $('meta[name="request-verification-token"]').attr('content'),
					Id: window['unitFillId_' + count],
					Name: $('#contactName_' + count).val(),
					Number: $('#contactNumber_' + count).val(),
					Note: $('#note_' + count).val(),
					LeadUserId: $('#leadUser_' + count).val(),
					Units: $('#units_' + count).val()
				}, function (data) {
					if (data) {
						window.location.replace("/User/Orders/FillItem?id=" + data.id + "&error=" + data.error + "&errorMessage=" + data.errorMessage);
					}
				});
			}
			fill.saveFill = saveFill;
		})(fill = orders.fill || (orders.fill = {}));
	})(orders = resgrid.orders || (resgrid.orders = {}));
})(resgrid || (resgrid = {}));
