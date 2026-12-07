// Workforce Pro Tasks (shifts plan §11.4). The pages are plain Razor forms; this only adds two conveniences:
// - opening an action (block, complete, send back, cancel, reopen, reassign) moves focus to its first field;
// - after the protected-data grant is concealed, a page rendered revealed from a POST takes its content out of the DOM: with nothing
//   typed it is replaced by its plain GET page, and unsaved edits wait (in the reveal module's memory) for a re-verify.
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

	// The conceal target is read from the page, so it is only ever followed as a path on this site: an absolute or protocol-relative URL
	// ("//host", "/\host"), a script URL or anything that parses to another origin is ignored. The targets are plain action paths (no
	// query), so only the path is kept, rebuilt from its segments with each one percent-encoded again: what is followed is never page text.
	function encodeSegment(segment) {
		return encodeURIComponent(decodeURIComponent(segment));
	}

	function sameOriginPath(value) {
		if (typeof value !== 'string' || value.charAt(0) !== '/' || value.charAt(1) === '/' || value.charAt(1) === '\\')
			return null;
		try {
			var parsed = new URL(value, window.location.origin);
			if (parsed.origin !== window.location.origin)
				return null;
			return parsed.pathname.split('/').map(encodeSegment).join('/');
		} catch (e) {
			return null;
		}
	}

	function init() {
		var actions = document.querySelectorAll('details.task-action-details');
		for (var i = 0; i < actions.length; i++)
			actions[i].addEventListener('toggle', onToggle);

		var page = document.querySelector('[data-task-conceal]');
		if (page && !window.resgridAdpPageConcealed) {
			var path = sameOriginPath(page.getAttribute('data-task-conceal'));
			if (path)
				window.resgridAdpPageConcealed = function () { window.resgridAdpReveal.concealServerContent({ hold: page, withheldUrl: path }); };
		}
	}

	// Rendered in the page's Scripts section (after the content), and before the reveal module's ready handler reads the hooks.
	init();
})(window, document);
