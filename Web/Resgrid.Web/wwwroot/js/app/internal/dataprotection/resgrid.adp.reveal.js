// ADP client-side reveal for server-rendered pages (plan 7.2). The Protected Data Grant
// lives in this closure's MEMORY ONLY — never a cookie, localStorage, sessionStorage, or
// the URL — and every revealed value is concealed again when the step-up window expires,
// the page unloads, or the user conceals manually. Values are inserted with text() so
// decrypted content can never execute as markup.
//
// Two additions cover the pages where a person can lose work (edit forms whose revealed
// fields would be wiped at expiry, and the Records authoring pages whose save needs the
// grant): an expiry warning that lets the user re-verify IN PLACE before the window closes,
// and bound forms (bindForm) whose submit is held until a live grant can travel with it.
(function (window, $) {
	'use strict';

	var REDACTED = 'REDACTED';
	var GRANT_FIELD = '__ResgridProtectedGrant';
	var EXPIRES_FIELD = '__ResgridProtectedGrantExpiresOn';
	var DEFAULT_WARN_SECONDS = 120;

	var settings = null;      // { verifyUrl, requestGrantUrl, revealUrl, revealData, antiForgeryToken, messages, onRevealed, onConcealed, onRenewed, grantExpiresOnUtc, bindForms, warnBeforeSeconds,
	                          //   methodsUrl, passkeyOptionsUrl, verifyPasskeyUrl, requestApprovalUrl, approvalStatusUrl, completeApprovalUrl }
	var APPROVAL_POLL_MS = 2000;
	var grantToken = null;
	var serverGrant = false;  // the page arrived holding a grant in a bound form's hidden field (the *Revealed actions)
	var expiresAt = null;     // epoch milliseconds when known
	var expiryTimer = null;
	var warnTimer = null;
	var tickTimer = null;
	var revealed = false;
	var boundForms = [];
	var pendingAction = null; // what to do once a grant is acquired; the reveal when nothing else is waiting
	var pendingForm = null;
	var passThrough = null;   // the form whose submit is being re-dispatched with the grant attached
	var approvalId = null;    // this page's pending Responder request, while the prompt waits for it
	var approvalTimer = null;
	var providerWindow = null; // the popup running this page's provider step-up, the only window whose answer is accepted
	var held = [];            // [{ element, marker }]: server-revealed content out of the DOM until the next grant (concealServerContent)
	var dirtyForms = [];      // forms with input since the page was rendered (or since the host last reported them saved)

	function fields() {
		return $('[data-adp-field], [data-adp-name]');
	}

	function clearTimers() {
		if (expiryTimer) {
			window.clearTimeout(expiryTimer);
			expiryTimer = null;
		}
		if (warnTimer) {
			window.clearTimeout(warnTimer);
			warnTimer = null;
		}
		stopTick();
	}

	function stopTick() {
		if (tickTimer) {
			window.clearInterval(tickTimer);
			tickTimer = null;
		}
	}

	function hasLiveGrant() {
		if (!grantToken && !serverGrant)
			return false;

		return expiresAt === null || Date.now() < expiresAt;
	}

	function conceal() {
		clearTimers();
		grantToken = null;
		serverGrant = false;
		expiresAt = null;

		var wasRevealed = revealed;

		if (revealed) {
			fields().each(function () {
				var $el = $(this);
				if ($el.data('adp-revealed')) {
					write($el, REDACTED);
					$el.removeData('adp-revealed');
				}
			});
			revealed = false;
		}

		// A bound form no longer carries a token the server would refuse; its next submit asks again.
		$.each(boundForms, function (_, form) {
			clearGrantFields(form);
		});

		$('#adpRevealButton').show();
		$('#adpConcealButton').hide();

		// Host hook: a page whose values are fetched by another module (the profile page's
		// emergency contacts) reloads them WITHOUT the grant so plaintext leaves the DOM at the
		// same moment the marked-up fields do. A page a *Revealed action rendered in plain text
		// (settings.serverRevealed) never sets `revealed`, so it opts in to the hook explicitly; its
		// hook hands the plain-text content to concealServerContent, which keeps typed work.
		if ((wasRevealed || (settings && settings.serverRevealed)) && settings && typeof settings.onConcealed === 'function')
			settings.onConcealed();
	}

	// ---- Server-revealed pages: the plain text leaves the DOM, typed work does not ----
	//
	// A *Revealed action (or a grant-carrying reopen post) rendered protected values in plain text, so
	// when the grant expires or is concealed they must leave the DOM. The host's conceal hook names
	// the element(s) holding them and the page's withheld GET. The elements are DETACHED and kept in
	// this closure only - values, listeners and jQuery data intact, never written anywhere - and a
	// placeholder takes their place. With nothing typed (and no host work in flight) the page is then
	// replaced by the withheld GET, as before. With unsaved input the page stays: the next grant
	// (re-verify from the placeholder or the expiry warning) puts the same elements back, and a bound
	// form inside them then submits what was typed with the new grant. The placeholder's leave button
	// discards the held draft for the withheld GET.

	function markDirty(form) {
		if (form && dirtyForms.indexOf(form) < 0)
			dirtyForms.push(form);
	}

	function markSaved(form) {
		var index = dirtyForms.indexOf(form);
		if (index >= 0)
			dirtyForms.splice(index, 1);
	}

	function toElements(target) {
		if (!target)
			return [];
		if (typeof target === 'string')
			return Array.prototype.slice.call(window.document.querySelectorAll(target));
		if (target.nodeType === 1)
			return [target];
		return Array.prototype.slice.call(target);
	}

	// Forms inside (or equal to, or around) the held elements that took input, or hold a chosen file.
	function hasUnsavedInput(elements) {
		var forms = [];
		$.each(elements, function (_, element) {
			if (element.tagName === 'FORM')
				forms.push(element);
			else if (typeof element.closest === 'function' && element.closest('form'))
				forms.push(element.closest('form'));
			$.each(element.querySelectorAll('form'), function (_, form) {
				forms.push(form);
			});
		});

		for (var i = 0; i < forms.length; i++) {
			if (dirtyForms.indexOf(forms[i]) >= 0)
				return true;
			var files = forms[i].querySelectorAll('input[type="file"]');
			for (var j = 0; j < files.length; j++) {
				if (files[j].files && files[j].files.length)
					return true;
			}
		}
		return false;
	}

	function heldPanel(withheldUrl) {
		var $panel = $('<div class="alert alert-warning adp-held-content" role="status"></div>');
		$panel.append(
			$('<i class="fa fa-shield"></i>'), ' ',
			$('<span class="adp-held-text"></span>').text(messageText('held')), ' ',
			$('<button type="button" class="btn btn-primary btn-xs adp-held-renew"></button>').text(messageText('renew')).on('click', renew));
		if (withheldUrl) {
			$panel.append(' ', $('<button type="button" class="btn btn-default btn-xs adp-held-leave"></button>').text(messageText('discard')).on('click', function () {
				window.location.replace(withheldUrl);
			}));
		}
		return $panel[0];
	}

	// options: { hold: selector | element | element list, withheldUrl: the page's withheld GET,
	//            isDirty: optional host check for work the form tracking cannot see (a save in flight) }
	// Returns true when the draft is held on the page, false when the page is being replaced.
	function concealServerContent(options) {
		options = options || {};
		var elements = $.grep(toElements(options.hold), function (element) {
			return !!(element && element.parentNode);
		});

		// Already held (a second conceal for the same content): the page stays as it is.
		if (!elements.length && held.length)
			return true;

		var keep = hasUnsavedInput(elements) || (typeof options.isDirty === 'function' && !!options.isDirty());

		// An open Bootstrap modal inside the held content is closed first: detached while open, its backdrop and the body's
		// modal-open class would stay behind and cover the held panel's renew and leave buttons. Its field values are kept.
		if ($.fn.modal)
			$(elements).find('.modal.in').addBack('.modal.in').modal('hide');

		$.each(elements, function (index, element) {
			var marker = index === 0 ? heldPanel(options.withheldUrl) : window.document.createElement('div');
			if (index > 0)
				marker.hidden = true;
			element.parentNode.insertBefore(marker, element);
			$(element).detach();
			held.push({ element: element, marker: marker });
		});

		if (!keep && options.withheldUrl) {
			window.location.replace(options.withheldUrl);
			return false;
		}
		return true;
	}

	// A new grant: the held content goes back exactly where it was.
	function restoreHeld() {
		var list = held;
		held = [];
		$.each(list, function (_, entry) {
			if (entry.marker.parentNode)
				entry.marker.parentNode.replaceChild(entry.element, entry.marker);
		});
	}

	// The window closed without a renewal. Revealed values leave the DOM as before; a page with a
	// bound form keeps the user's typed work and tells them to re-verify before saving.
	function onExpired() {
		var hadForms = boundForms.length > 0;
		conceal();
		if (hadForms)
			showWarning(true);
		else
			hideWarning();
	}

	function warnSeconds() {
		var value = settings && Number(settings.warnBeforeSeconds);
		return value > 0 ? value : DEFAULT_WARN_SECONDS;
	}

	function scheduleTimers(expiresOnUtc) {
		clearTimers();

		var at = new Date(expiresOnUtc).getTime();
		if (isNaN(at)) {
			expiresAt = null;
			return;
		}

		expiresAt = at;
		var remaining = at - Date.now();
		if (remaining <= 0)
			remaining = 1000;

		expiryTimer = window.setTimeout(onExpired, remaining);
		warnTimer = window.setTimeout(function () {
			showWarning(false);
		}, Math.max(0, remaining - warnSeconds() * 1000));
	}

	function formatRemaining(milliseconds) {
		var seconds = Math.max(0, Math.ceil(milliseconds / 1000));
		var minutes = Math.floor(seconds / 60);
		var rest = seconds % 60;
		return minutes + ':' + (rest < 10 ? '0' : '') + rest;
	}

	// The warning is a fixed toast built here rather than by each host view, so every page that
	// initialises the module gets it. Text always goes through text(): never markup.
	function warningElement() {
		var $el = $('#adpExpiryWarning');
		if ($el.length)
			return $el;

		$el = $('<div id="adpExpiryWarning" class="alert alert-warning" role="alert" aria-live="polite"></div>')
			.css({ position: 'fixed', top: '70px', right: '20px', zIndex: 1060, maxWidth: '380px', boxShadow: '0 2px 8px rgba(0,0,0,0.25)', display: 'none' });
		$el.append(
			$('<i class="fa fa-shield"></i>'), ' ',
			$('<span id="adpExpiryText"></span>'), ' ',
			$('<button type="button" class="btn btn-primary btn-xs" id="adpRenewButton"></button>').text(messageText('renew')).on('click', renew), ' ',
			$('<button type="button" class="btn btn-default btn-xs" id="adpExpiryDismiss">&times;</button>').attr('aria-label', window.resgrid && window.resgrid.text ? window.resgrid.text('Dispatch.Dismiss', 'Dismiss') : 'Dismiss').on('click', hideWarning));
		$('body').append($el);
		return $el;
	}

	function showWarning(expired) {
		var $el = warningElement();
		var $text = $el.find('#adpExpiryText');
		stopTick();

		if (expired) {
			$text.text(messageText('expired'));
			$el.show();
			return;
		}

		function tick() {
			var remaining = expiresAt === null ? 0 : expiresAt - Date.now();
			$text.text(messageText('expiring').replace('{0}', formatRemaining(remaining)));
		}

		tick();
		tickTimer = window.setInterval(tick, 1000);
		$el.show();
	}

	function hideWarning() {
		stopTick();
		$('#adpExpiryWarning').hide();
	}

	function ensureField(form, name) {
		var input = form.querySelector('input[name="' + name + '"]');
		if (!input) {
			input = window.document.createElement('input');
			input.type = 'hidden';
			input.name = name;
			form.appendChild(input);
		}
		return input;
	}

	// Writes the grant into the form's hidden fields. A page that arrived holding a server-issued
	// grant (grantToken null, serverGrant true) keeps the field it was rendered with.
	function writeGrantFields(form) {
		if (!form)
			return;
		if (grantToken)
			ensureField(form, GRANT_FIELD).value = grantToken;
		ensureField(form, EXPIRES_FIELD).value = expiresAt === null ? '' : new Date(expiresAt).toISOString();
	}

	function clearGrantFields(form) {
		var grant = form && form.querySelector('input[name="' + GRANT_FIELD + '"]');
		if (grant)
			grant.value = '';
		var expires = form && form.querySelector('input[name="' + EXPIRES_FIELD + '"]');
		if (expires)
			expires.value = '';
	}

	// A grant was just issued (first reveal or renewal). Bound forms get it straight away so a save
	// that follows carries it, and the host is told so paused work (autosave) can resume.
	function setGrant(token, expiresOnUtc) {
		grantToken = token;
		serverGrant = false;
		if (expiresOnUtc)
			scheduleTimers(expiresOnUtc);
		else {
			clearTimers();
			expiresAt = null;
		}
		hideWarning();

		// Content held at expiry comes back first, so its bound forms get the new grant below. Never under a grant this clock
		// already sees as over (a slow answer): grantAcquired then treats it as expired.
		if (hasLiveGrant())
			restoreHeld();

		$.each(boundForms, function (_, form) {
			writeGrantFields(form);
			form.dispatchEvent(new window.CustomEvent('adp:grant-renewed'));
		});

		if (settings && typeof settings.onRenewed === 'function')
			settings.onRenewed();
	}

	function grantAcquired(token, expiresOnUtc) {
		setGrant(token, expiresOnUtc);

		var action = pendingAction || doReveal;
		var form = pendingForm;
		pendingAction = null;
		pendingForm = null;

		// A grant that is already over by the time it arrives reveals nothing and runs nothing: held content stays held, a
		// waiting form is told its submit was not sent, and the expiry notice offers verification again.
		if (!hasLiveGrant()) {
			if (form)
				form.dispatchEvent(new window.CustomEvent('adp:submit-cancelled'));
			conceal();
			showWarning(true);
			return;
		}

		action();
	}

	// Runs the step-up flow (exempt-app grant first, then the prompt) and performs the action once
	// a grant is live. Cancelling the prompt drops the action and tells the waiting form.
	function acquire(action, form) {
		// A second request displaces the first: the reveal button stays live while a bound form waits for its
		// grant. Tell the displaced form so it is not left silently waiting for a submit that never comes.
		if (pendingForm && pendingForm !== form)
			pendingForm.dispatchEvent(new window.CustomEvent('adp:submit-cancelled'));

		pendingAction = action;
		pendingForm = form || null;
		requestGrantWithoutStepUp();
	}

	function renew() {
		acquire(function () {
			// Values wiped at expiry come back through the page's own reveal endpoint; a page without
			// one (the Records edit pages) only needed the grant itself.
			if (!revealed && settings && settings.revealUrl)
				doReveal();
		}, null);
	}

	function safeValue(values, key) {
		if (!Object.prototype.hasOwnProperty.call(values, key))
			return null;

		var value = values[key];
		if (value === null || value === REDACTED || value === '')
			return null;

		// Never render ciphertext that failed to decrypt server-side.
		if (typeof value === 'string' && (value.indexOf('rgdp:') === 0 || value.indexOf('rgdpb:') === 0))
			return null;

		return value;
	}

	// A revealed value can land on a read-only element or on a form control. Text nodes take
	// text() so decrypted content can never execute as markup; inputs take val(), which is not a
	// markup context at all. A wrapper (the UDF renderer marks the form-group, not each input
	// variant) hands the value to the control inside it.
	function write($el, value) {
		if ($el.is('input, textarea, select')) {
			setControl($el, value);
			return;
		}

		var $control = $el.find('input, textarea, select').first();
		if ($control.length) {
			setControl($control, value);
			return;
		}

		$el.text(value);
	}

	// A multi-select UDF stores its keys comma-joined, but val() on a <select multiple> takes an
	// array; handed the joined string it matches no option and selects nothing. A combo box stores
	// an option's key but its input shows the option's label (free text shows as typed), so a
	// revealed key is swapped for the label its suggestion list carries.
	function setControl($control, value) {
		if ($control.is('select[multiple]') && typeof value === 'string') {
			$control.val($.map(value.split(','), function (key) { return $.trim(key); }));
			return;
		}

		if ($control.is('input[list]') && typeof value === 'string') {
			var list = document.getElementById($control.attr('list'));
			var match = list ? $(list).find('option').filter(function () { return $(this).attr('data-key') === value; }) : $();
			if (match.length) {
				$control.val(match.first().attr('value'));
				return;
			}
		}

		$control.val(value);
	}

	function applyFields(values) {
		fields().each(function () {
			var $el = $(this);

			// Composite display name (contacts): person name, else company name.
			if ($el.is('[data-adp-name]')) {
				var first = safeValue(values, 'contacts.firstname');
				var last = safeValue(values, 'contacts.lastname');
				var company = safeValue(values, 'contacts.companyname');
				var name = $.trim(((first || '') + ' ' + (last || ''))) || company;
				if (name) {
					$el.text(name);
					$el.data('adp-revealed', true);
				}
				return;
			}

			var key = $el.attr('data-adp-field');
			if (!Object.prototype.hasOwnProperty.call(values, key))
				return;

			var value = values[key];
			if (value === null || value === REDACTED || value === '')
				return;

			// Never render ciphertext that failed to decrypt server-side.
			if (typeof value === 'string' && (value.indexOf('rgdp:') === 0 || value.indexOf('rgdpb:') === 0))
				return;

			write($el, value);
			$el.data('adp-revealed', true);
		});

		revealed = true;
		$('#adpRevealButton').hide();
		$('#adpConcealButton').show();

		// Host hook: see conceal(). Runs after the marked fields are written so a reloading
		// module can assume the grant is live. The values are handed over as well, for the fields a
		// data-adp-field marker cannot reach on its own - a coordinate pair split across two inputs,
		// or a rich-text editor whose DOM is owned by another library.
		if (settings && typeof settings.onRevealed === 'function')
			settings.onRevealed(values);
	}

	// English fallbacks: the host view supplies localized text through settings.messages, keyed by
	// the same value-free reason codes the server returns. A missing key still renders something
	// readable rather than an empty alert.
	var DEFAULT_MESSAGES = {
		invalid_totp: 'The verification code is invalid or has expired.',
		too_many_attempts: 'Too many verification attempts. Wait a few minutes and try again.',
		mfa_not_enrolled: 'Two-factor authentication is not enrolled for this account. Enroll an authenticator app in account security settings first.',
		grants_not_configured: 'Protected data access is not configured on this server.',
		step_up_required: 'Verification is required again.',
		grant_expired: 'The verification window expired. Verify again.',
		grant_revoked: 'Access was revoked by a policy change. Verify again.',
		protected_access_denied: 'You are not authorized to view this protected data.',
		broker_unavailable: 'The protected data service is unavailable. Try again shortly.',
		generic: 'The request failed. Try again.',
		expiring: 'Your verification expires in {0}. Re-verify now to keep working without losing changes.',
		expired: 'Your verification has expired. Re-verify to continue; unsaved changes stay on this page until you do.',
		renew: 'Re-verify',
		held: 'Protected values are hidden because your verification ended. Re-verify to bring this page back with your unsaved changes.',
		discard: 'Leave without saving',
		passkey_cancelled: 'The passkey prompt was closed. Nothing was changed.',
		passkey_failed: 'The passkey could not be used. Try again, or use your authenticator app.',
		approval_waiting: 'Waiting for your approval in Responder...',
		approval_denied: 'The request was denied in Responder.',
		approval_expired: 'The request expired before it was approved. Start again.',
		provider_popup_blocked: 'Allow pop-ups for this site to verify with your identity provider.'
	};

	function messageText(key) {
		var messages = (settings && settings.messages) || {};
		return messages[key] || DEFAULT_MESSAGES[key];
	}

	function errorText(code) {
		var key = code && Object.prototype.hasOwnProperty.call(DEFAULT_MESSAGES, code) ? code : 'generic';
		return messageText(key);
	}

	function doReveal() {
		// A page whose values are fetched by something else (the moderation queue reads the v4 API
		// through its own component) has no per-record reveal endpoint. Step-up alone is the whole
		// job: the grant is now live, so the host reloads and the same requests come back revealed.
		if (!settings.revealUrl) {
			revealed = true;
			$('#adpRevealButton').hide();
			$('#adpConcealButton').show();

			if (typeof settings.onRevealed === 'function')
				settings.onRevealed();

			return;
		}

		var payload = $.extend({ __RequestVerificationToken: settings.antiForgeryToken }, settings.revealData);
		$.ajax({
			url: settings.revealUrl,
			method: 'POST',
			headers: { 'X-Resgrid-Protected-Grant': grantToken },
			data: payload
		}).done(function (response) {
			if (response && response.success) {
				applyFields(response.fields);
				return;
			}

			var code = response && response.error;
			if (code === 'step_up_required' || code === 'grant_expired' || code === 'grant_revoked') {
				conceal();
				showStepUpModal();
				return;
			}

			window.alert(errorText(code));
		}).fail(function () {
			window.alert(errorText(null));
		});
	}

	// A department may release named apps from the step-up prompt (plan 3.3) - a dispatcher on a
	// live incident cannot stop to read a code off a phone. Ask the server first: it answers with a
	// grant when this department has exempted this app, and with step_up_required otherwise, which
	// is what puts the prompt back. The client never decides this; it only asks.
	//
	// Any failure falls through to the prompt. Erring towards asking for a second factor is the
	// direction that cannot cause harm.
	function requestGrantWithoutStepUp() {
		if (!settings.requestGrantUrl) {
			showStepUpModal();
			return;
		}

		$.post(settings.requestGrantUrl, { __RequestVerificationToken: settings.antiForgeryToken })
			.done(function (response) {
				if (response && response.success && response.grantToken) {
					grantAcquired(response.grantToken, response.expiresOnUtc);
					return;
				}

				showStepUpModal();
			})
			.fail(function () {
				showStepUpModal();
			});
	}

	function showStepUpModal() {
		stopApproval();
		$('#adpStepUpError').hide().text('');
		$('#adpStepUpCode').val('');
		$('#adpUsePasskey, #adpUseResponder, #adpUseProvider').hide();
		$('#adpStepUpModal').modal('show');
		loadMethods();
	}

	function stepUpError(code) {
		$('#adpStepUpError').text(errorText(code)).show();
	}

	// Which other ways the server says this user can verify here (passkey plan section 7.5 rule 5). The code stays the
	// default; a passkey or Responder approval appears only when the server lists it. A host without the endpoint, or any
	// failure, keeps the code alone.
	function loadMethods() {
		if (!settings.methodsUrl)
			return;

		$.ajax({ url: settings.methodsUrl, method: 'GET' }).done(function (response) {
			var methods = (response && response.success && response.methods) || [];
			var passkeys = window.resgridPasskeys && window.resgridPasskeys.isSupported();
			$('#adpUsePasskey').toggle(methods.indexOf('passkey') >= 0 && !!passkeys);
			$('#adpUseResponder').toggle(methods.indexOf('passkey_approval') >= 0);
			$('#adpUseProvider').toggle(methods.indexOf('federated') >= 0 && !!settings.federatedUrl);
		});
	}

	// A verification the server turned into a grant: the waiting action runs before the prompt closes.
	function onVerified(response) {
		if (response && response.success) {
			stopApproval();
			grantAcquired(response.grantToken, response.expiresOnUtc);
			$('#adpStepUpModal').modal('hide');
			return;
		}

		stepUpError(response && response.error);
	}

	function verifyWithPasskey() {
		stopApproval();
		$('#adpStepUpError').hide();
		$.post(settings.passkeyOptionsUrl, { __RequestVerificationToken: settings.antiForgeryToken }).done(function (start) {
			if (!start || !start.success) {
				stepUpError(start && start.error);
				return;
			}

			window.resgridPasskeys.authenticate(start.options).then(function (credential) {
				$.post(settings.verifyPasskeyUrl, {
					__RequestVerificationToken: settings.antiForgeryToken,
					requestId: start.requestId,
					credential: JSON.stringify(credential)
				}).done(onVerified).fail(function () {
					stepUpError(null);
				});
			}, function (error) {
				// A closed prompt is the user's choice, never a failed verification.
				stepUpError(error && error.outcome === 'cancelled' ? 'passkey_cancelled' : 'passkey_failed');
			});
		}).fail(function () {
			stepUpError(null);
		});
	}

	// Provider step-up (plan section 7.8): the department's identity provider runs in a popup, which posts the grant back to this
	// page on this site only. The page accepts an answer only from the popup it opened.
	function verifyWithProvider() {
		stopApproval();
		$('#adpStepUpError').hide();
		var name = 'resgridAdpProvider';
		var popup = window.open('about:blank', name, 'width=520,height=680');
		if (!popup) {
			stepUpError('provider_popup_blocked');
			return;
		}

		providerWindow = popup;
		var form = $('<form method="post" style="display:none"></form>').attr('action', settings.federatedUrl).attr('target', name);
		form.append($('<input type="hidden" name="__RequestVerificationToken">').val(settings.antiForgeryToken));
		form.append($('<input type="hidden" name="purpose" value="adp">'));
		$('body').append(form);
		form[0].submit();
		form.remove();
	}

	function onProviderMessage(event) {
		var data = event && event.data;
		if (!providerWindow || event.source !== providerWindow || event.origin !== window.location.origin || !data || data.type !== 'resgrid-adp-grant')
			return;

		providerWindow = null;
		onVerified(data.success ? { success: true, grantToken: data.grantToken, expiresOnUtc: data.expiresOnUtc } : { success: false, error: data.error });
	}

	function stopApproval() {
		if (approvalTimer) {
			window.clearInterval(approvalTimer);
			approvalTimer = null;
		}
		approvalId = null;
		$('#adpApprovalPanel').hide();
	}

	// Approve with Responder (plan section 7.9): show the number on this screen only, wait for the decision, then use it.
	function requestApproval() {
		stopApproval();
		$('#adpStepUpError').hide();
		$.post(settings.requestApprovalUrl, { __RequestVerificationToken: settings.antiForgeryToken }).done(function (response) {
			if (!response || !response.success) {
				stepUpError(response && response.error);
				return;
			}

			approvalId = response.approvalRequestId;
			$('#adpApprovalNumber').text(response.matchNumber);
			$('#adpApprovalStatus').text(messageText('approval_waiting'));
			$('#adpApprovalPanel').show();
			approvalTimer = window.setInterval(pollApproval, APPROVAL_POLL_MS);
		}).fail(function () {
			stepUpError(null);
		});
	}

	function pollApproval() {
		var id = approvalId;
		if (!id)
			return;

		$.post(settings.approvalStatusUrl, { __RequestVerificationToken: settings.antiForgeryToken, approvalRequestId: id }).done(function (response) {
			if (approvalId !== id)
				return;

			var state = response && response.success ? response.state : null;
			if (state === 'pending')
				return;

			stopApproval();
			if (state === 'approved') {
				$.post(settings.completeApprovalUrl, { __RequestVerificationToken: settings.antiForgeryToken, approvalRequestId: id })
					.done(onVerified).fail(function () {
						stepUpError(null);
					});
				return;
			}

			stepUpError(state === 'denied' ? 'approval_denied' : 'approval_expired');
		});
	}

	function verify() {
		var code = ($('#adpStepUpCode').val() || '').trim();
		if (!code)
			return;

		$('#adpStepUpSubmit').prop('disabled', true);
		$.post(settings.verifyUrl, {
			__RequestVerificationToken: settings.antiForgeryToken,
			code: code
		}).done(function (response) {
			$('#adpStepUpSubmit').prop('disabled', false);
			if (response && response.success) {
				// The waiting action runs before the modal closes so a cancel handler never sees it.
				grantAcquired(response.grantToken, response.expiresOnUtc);
				$('#adpStepUpModal').modal('hide');
				return;
			}

			$('#adpStepUpError').text(errorText(response && response.error)).show();
		}).fail(function () {
			$('#adpStepUpSubmit').prop('disabled', false);
			$('#adpStepUpError').text(errorText(null)).show();
		});
	}

	// Downloads a protected binary payload (a certification document, an attachment) with the
	// grant on the request. A plain <a href> cannot carry the grant header, so without this a
	// protected file would be unreachable from a server-rendered page — the encryption would have
	// made the member's own document permanently undownloadable rather than merely concealed.
	// The blob is revoked immediately after the save so decrypted bytes do not linger.
	function downloadProtected(url, fileName, onError) {
		if (!grantToken) {
			if (onError)
				onError(errorText('step_up_required'));
			return;
		}

		var headers = new window.Headers();
		headers.append('X-Resgrid-Protected-Grant', grantToken);

		window.fetch(url, { headers: headers, credentials: 'same-origin' })
			.then(function (response) {
				if (!response.ok)
					throw new Error(response.status === 403 || response.status === 404
						? 'protected_access_denied'
						: 'generic');

				return response.blob();
			})
			.then(function (blob) {
				var objectUrl = window.URL.createObjectURL(blob);
				var link = window.document.createElement('a');
				link.href = objectUrl;
				link.download = fileName || 'download';
				window.document.body.appendChild(link);
				link.click();
				window.document.body.removeChild(link);
				window.URL.revokeObjectURL(objectUrl);
			})
			.catch(function (error) {
				if (onError)
					onError(errorText(error && error.message ? error.message : 'generic'));
			});
	}

	// jQuery beforeSend hook for a host module that fetches its own protected values (the
	// profile page's emergency contacts come from their own endpoint, which already reads this
	// header). The token is written onto the request and never returned to the caller, so it
	// stays inside this closure.
	function applyGrantHeader(target) {
		if (!grantToken || !target)
			return;

		// Works for a jQuery/XMLHttpRequest (setRequestHeader) and for a fetch Headers object
		// (set). Either way the token is written INTO the caller's request and never returned,
		// so it stays inside this closure.
		if (typeof target.setRequestHeader === 'function')
			target.setRequestHeader('X-Resgrid-Protected-Grant', grantToken);
		else if (typeof target.set === 'function')
			target.set('X-Resgrid-Protected-Grant', grantToken);
	}

	// A full-page form post cannot carry a header. The Records and incident-report edit pages hand
	// the grant to the server through a hidden field written at the moment the form is submitted, so
	// the token leaves this closure only for that one request (RMS plan section 5.9.3). The server
	// re-renders the page revealed and carries the same field through the edit form's own posts.
	function submitWithGrant(form) {
		if (!grantToken || !form || typeof form.submit !== 'function')
			return false;

		writeGrantFields(form);
		form.submit();
		return true;
	}

	// Holds a form's submit until a live grant can travel with it. A submit with a live grant goes
	// through with the hidden fields written; without one the step-up runs in place and the same
	// submit (same button, same values) is re-dispatched afterwards, so nothing typed is lost.
	// Cancelling the prompt leaves the form as it was and raises adp:submit-cancelled on it.
	function bindForm(target) {
		var form = typeof target === 'string' ? window.document.querySelector(target) : target;
		if (!form || boundForms.indexOf(form) >= 0)
			return;

		boundForms.push(form);

		form.addEventListener('submit', function (e) {
			if (passThrough === form) {
				passThrough = null;
				return;
			}
			if (e.defaultPrevented)
				return;

			if (hasLiveGrant()) {
				writeGrantFields(form);
				return;
			}

			e.preventDefault();
			var submitter = e.submitter || null;
			acquire(function () {
				writeGrantFields(form);
				passThrough = form;
				if (typeof form.requestSubmit === 'function')
					form.requestSubmit(submitter);
				else
					form.submit();
			}, form);
		});

		// The host's own save path (autosave) learned from the server that the grant is gone.
		form.addEventListener('adp:grant-required', function () {
			clearTimers();
			grantToken = null;
			serverGrant = false;
			expiresAt = null;
			clearGrantFields(form);
			showWarning(true);
		});

		// The host saved what was typed (an autosave): nothing on the form is unsaved any more.
		form.addEventListener('adp:draft-saved', function () {
			markSaved(form);
		});
	}

	window.resgridAdpReveal = {
		download: downloadProtected,
		applyGrantHeader: applyGrantHeader,
		submitWithGrant: submitWithGrant,
		bindForm: bindForm,
		renew: renew,
		hasLiveGrant: hasLiveGrant,
		concealServerContent: concealServerContent,

		init: function (options) {
			settings = options || {};

			// A page rendered by a *Revealed action already carries its grant in the bound form's
			// hidden field; only the expiry is known here, for the warning and the submit hold.
			if (settings.grantExpiresOnUtc) {
				serverGrant = true;
				scheduleTimers(settings.grantExpiresOnUtc);
			}

			$.each(settings.bindForms || [], function (_, form) {
				bindForm(form);
			});

			// What concealServerContent asks: did the person type into a form on this page? (jQuery
			// delegation also sees the change events plugins such as select2 raise through jQuery.)
			$(window.document).on('input change', 'form', function () {
				markDirty(this);
			});

			$('#adpRevealButton').on('click', function () {
				if (hasLiveGrant() && grantToken) {
					doReveal();
					return;
				}

				acquire(doReveal, null);
			});

			$('#adpConcealButton').on('click', conceal).hide();

			$('#adpStepUpSubmit').on('click', verify);
			$('#adpUsePasskey').on('click', verifyWithPasskey).hide();
			$('#adpUseResponder').on('click', requestApproval).hide();
			$('#adpUseProvider').on('click', verifyWithProvider).hide();
			window.addEventListener('message', onProviderMessage);
			$('#adpStepUpCode').on('keypress', function (e) {
				if (e.which === 13) {
					e.preventDefault();
					verify();
				}
			});

			// Closing the prompt without a code abandons whatever was waiting on the grant.
			$('#adpStepUpModal').on('hidden.bs.modal', function () {
				stopApproval();
				if (!pendingAction)
					return;
				var form = pendingForm;
				pendingAction = null;
				pendingForm = null;
				if (form)
					form.dispatchEvent(new window.CustomEvent('adp:submit-cancelled'));
			});

			// Belt-and-braces: nothing survives navigation anyway, but drop the token
			// reference the moment the page starts unloading.
			$(window).on('beforeunload', function () {
				grantToken = null;
				clearTimers();
			});
		}
	};
})(window, jQuery);
