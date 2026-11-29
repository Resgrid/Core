// Workforce Pro Tasks (shifts plan §11.4). The pages are plain Razor forms; this only adds two conveniences:
// - opening an action (block, complete, send back, cancel, reopen, reassign) moves focus to its first field;
// - after the protected-data grant is concealed, a page rendered revealed from a POST is replaced by its plain GET page.
(function (window, document) {
	'use strict';

	function onToggle(event) {
		var details = event.target;
		if (!details || !details.open)
			return;
		var field = details.querySelector('textarea, select, input:not([type="hidden"])');
		if (field && typeof field.focus === 'function')
			field.focus();
	}

	function init() {
		var actions = document.querySelectorAll('details.task-action-details');
		for (var i = 0; i < actions.length; i++)
			actions[i].addEventListener('toggle', onToggle);

		var page = document.querySelector('[data-task-conceal]');
		if (page && !window.resgridAdpPageConcealed) {
			var url = page.getAttribute('data-task-conceal');
			if (url && url.charAt(0) === '/')
				window.resgridAdpPageConcealed = function () { window.location.replace(url); };
		}
	}

	// Rendered in the page's Scripts section (after the content), and before the reveal module's ready handler reads the hooks.
	init();
})(window, document);
