/*
 * "Fill from marine data" on a record form (lifeguard use case G5): asks /User/MarineConditions/Prefill for the chosen station's
 * NOAA readings and fills the form's blank water temperature, air temperature and wind fields. A field that already has a value
 * is never changed. The station is the form's first station (Group) field, else the record's station.
 */
(function ($) {
	'use strict';

	function stationId(form) {
		var id = '';
		form.find('.rms-def-section[data-repeating="false"] .rms-def-field[data-field-type="Group"] select').each(function () {
			if (!id && $(this).val()) { id = $(this).val(); }
		});
		if (!id) { id = form.find('select[name="StationGroupId"]').val() || ''; }
		return id;
	}

	function fieldOf(form, section, field) {
		return form.find('.rms-def-section[data-repeating="false"][data-section-key="' + section + '"] .rms-def-field[data-field-key="' + field + '"]').first();
	}

	function fill(form, item) {
		var field = fieldOf(form, item.section, item.field);
		if (!field.length || field.is('[hidden]')) { return false; }
		var input = field.find('[name$=".Value"]').first();
		if (!input.length || input.prop('disabled') || (input.val() !== null && input.val() !== '')) { return false; }
		if (input.is('select') && !input.find('option').filter(function () { return this.value === item.value; }).length) { return false; }
		// A reading whose unit this form cannot show (the record's pinned version may use another unit family) stays blank for manual entry.
		var unit = item.unit ? field.find('select[name$=".UnitCode"]').first() : $();
		if (item.unit && (!unit.length || unit.prop('disabled') || !unit.find('option').filter(function () { return this.value === item.unit; }).length)) { return false; }
		input.val(item.value).trigger('change');
		if (item.unit) { unit.val(item.unit).trigger('change'); }
		return true;
	}

	$(document).on('click', '.rms-marine-fill-button', function () {
		var bar = $(this).closest('.rms-marine-fill');
		var form = bar.closest('form');
		var result = bar.find('.rms-marine-fill-result');
		var group = stationId(form);
		if (!group) { result.text(bar.attr('data-need-station')); return; }

		var button = $(this).prop('disabled', true);
		$.getJSON(bar.attr('data-url'), { groupId: group, definitionKey: bar.attr('data-definition') }).done(function (data) {
			// The station was changed while the request was out: these readings belong to the old one.
			if (stationId(form) !== group) { result.text(''); return; }
			var filled = 0;
			(data.values || []).forEach(function (item) { if (fill(form, item)) { filled++; } });
			result.text(filled === 0
				? bar.attr('data-nothing')
				: bar.attr('data-done').replace('{0}', filled).replace('{1}', data.observed || '-').replace('{2}', data.stations || '-'));
		}).fail(function () {
			result.text(bar.attr('data-failed'));
		}).always(function () {
			button.prop('disabled', false);
		});
	});
})(jQuery);
