
var resgrid;
(function (resgrid) {
    var message;
    (function (message) {
        var viewMessage;
        (function (viewMessage) {
            $(document).ready(function () {
                resgrid.common.analytics.track('Message - ViewMessage');
            });
            function respond(recipientId, response) {
                resgrid.common.analytics.track('Message - Respond');
                $.ajax({
                    url: resgrid.absoluteBaseUrl + '/User/Messages/MessageResponse',
                    type: 'POST',
                    headers: { 'RequestVerificationToken': $('meta[name="request-verification-token"]').attr('content') },
                    data: { recipientId: recipientId, response: response, note: $("#note").val() }
                }).done(function () {
                    window.location.assign(resgrid.absoluteBaseUrl + '/User/Messages/Inbox');
                });
            }
            viewMessage.respond = respond;
        })(viewMessage = message.viewMessage || (message.viewMessage = {}));
    })(message = resgrid.message || (resgrid.message = {}));
})(resgrid || (resgrid = {}));
