
var resgrid;
(function (resgrid) {
	var protocols;
	(function (protocols) {
		var reading;
		(function (reading) {
			// §18.2 reading themes: large text and night are independent toggles on the protocol text, kept in this browser
			// (localStorage). The page applies the saved choice before the text paints; this wires the buttons.
			var keys = { large: 'rg.protocols.reading.large', night: 'rg.protocols.reading.night' };
			var classes = { large: 'rgp-large', night: 'rgp-night' };

			function read(name) {
				try { return window.localStorage.getItem(keys[name]) === '1'; } catch (e) { return false; }
			}

			function write(name, on) {
				try {
					if (on) { window.localStorage.setItem(keys[name], '1'); } else { window.localStorage.removeItem(keys[name]); }
				} catch (e) { /* private browsing: the choice lasts for this page only */ }
			}

			function apply(panel, name, on) {
				panel.classList.toggle(classes[name], on);
				var button = panel.querySelector('[data-reading-toggle="' + name + '"]');
				if (button) {
					button.setAttribute('aria-pressed', on ? 'true' : 'false');
					button.classList.toggle('active', on);
				}
			}

			reading.init = function () {
				var panel = document.getElementById('protocolReading');
				if (!panel) {
					return;
				}
				Object.keys(keys).forEach(function (name) { apply(panel, name, read(name)); });
				panel.querySelectorAll('[data-reading-toggle]').forEach(function (button) {
					button.addEventListener('click', function () {
						var name = button.getAttribute('data-reading-toggle');
						var on = !panel.classList.contains(classes[name]);
						apply(panel, name, on);
						write(name, on);
					});
				});

				// A link to a tab of the protocol (#protocol-acknowledgments from the library) opens that tab.
				if (window.location.hash && window.jQuery) {
					var tab = window.jQuery('a[data-toggle="tab"][href="' + window.location.hash.replace(/[^\w#-]/g, '') + '"]');
					if (tab.length) {
						tab.tab('show');
						tab[0].scrollIntoView();
					}
				}
			};

			if (document.readyState === 'loading') {
				document.addEventListener('DOMContentLoaded', reading.init);
			} else {
				reading.init();
			}
		})(reading = protocols.reading || (protocols.reading = {}));
	})(protocols = resgrid.protocols || (resgrid.protocols = {}));
})(resgrid || (resgrid = {}));
