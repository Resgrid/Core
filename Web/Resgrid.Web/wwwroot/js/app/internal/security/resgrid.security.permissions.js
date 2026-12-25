
var resgrid;
(function (resgrid) {
    var security;
    (function (security) {
        var permissions;
        (function (permissions) {
            // Every SetPermission/SetPermissionData call is a state-changing POST carrying the
            // page's antiforgery token (rendered by the Security Index view). Reads stay GET.
            function antiForgeryToken() {
                return $('input[name="__RequestVerificationToken"]').first().val();
            }
            // One request for the department's roles serves every role picker on the page. GetRoles ignores
            // any search term, so the pickers hold the list as local options and select2 filters it itself.
            var departmentRolesRequest = null;
            var rolesLoadErrorShown = false;
            function departmentRoles() {
                if (!departmentRolesRequest) {
                    departmentRolesRequest = $.ajax({
                        url: resgrid.absoluteBaseUrl + '/User/Personnel/GetRoles',
                        dataType: 'json', type: 'GET'
                    });
                }
                return departmentRolesRequest;
            }
            // A rejected permission write leaves the control showing a value the server never stored
            // (the global handler only acts on 401 and step-up 403), so every SetPermission/SetPermissionData
            // failure is surfaced.
            function permissionNotSaved() {
                resgrid.common.notifications.showError(resgrid.text('Security.PermissionNotSaved', 'Permission Not Saved'), resgrid.text('Security.PermissionNotSavedBody', 'The permission change could not be saved. Reload the page and try again.'));
            }
            // Writes for one permission type go out one at a time, in the order the controls changed. Two quick changes
            // sent together can commit in either order, leaving the earlier choice stored while the control shows the later
            // one; queued, the last selection is always the last write. Different types still save independently.
            var permissionWrites = {};
            function savePermission(options) {
                var match = /[?&]type=(\d+)/.exec(options.url);
                var key = match ? match[1] : options.url;
                var previous = permissionWrites[key] || $.Deferred().resolve().promise();
                var send = function () { return $.ajax(options); };
                var next = previous.then(send, send);
                permissionWrites[key] = next;
                return next;
            }
            // lockValue (optional) returns the row's current LockToGroup so a role change does not
            // silently reset the group lock; rows without a lock checkbox omit it.
            function initPermRoles(selector, permType, lockValue) {
                // select2's default width is measured from the <select>, which is empty (and usually hidden)
                // here, so every picker drew as a 1-17px sliver. Fill the cell instead; the view gives the
                // cell its minimum width.
                $(selector).select2({
                    placeholder: resgrid.text('SelectRoles', 'Select roles...'),
                    allowClear: true,
                    multiple: true,
                    width: '100%'
                });
                $(selector).on('change', function () {
                    var url = resgrid.absoluteBaseUrl + '/User/Security/SetPermissionData?type=' + permType + '&data=' + encodeURIComponent(($(selector).val() || []).join(','));
                    if (typeof lockValue === 'function') { url += '&lockToGroup=' + lockValue(); }
                    savePermission({
                        url: url,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).fail(permissionNotSaved);
                });
                var savedRoles = $.ajax({
                    url: resgrid.absoluteBaseUrl + '/User/Security/GetRolesForPermission?type=' + permType,
                    contentType: 'application/json', type: 'GET'
                });
                $.when(departmentRoles(), savedRoles).then(function (rolesResult, savedResult) {
                    // The permission stores role ids; the picker shows the role names. A saved id with no
                    // department role (the role was deleted) is not shown, and the next change drops it.
                    var savedIds = String(savedResult[0] || '').split(',').map(function (v) { return $.trim(v); });
                    $.each(rolesResult[0] || [], function (i, role) {
                        var selected = savedIds.indexOf(String(role.RoleId)) >= 0;
                        $(selector).append(new Option(role.Name, role.RoleId, selected, selected));
                    });
                    // Only redraw select2: a plain 'change' would run the handler above and post the
                    // loaded roles straight back, resetting the group lock on every page load.
                    $(selector).trigger('change.select2');
                }, function () {
                    // Without the saved roles a change would post only what was picked and wipe the rest,
                    // so the picker stays locked rather than editable on a partial picture.
                    $(selector).prop('disabled', true).trigger('change.select2');
                    if (!rolesLoadErrorShown) {
                        rolesLoadErrorShown = true;
                        resgrid.common.notifications.showError(resgrid.text('Security.RolesNotLoaded', 'Roles Not Loaded'), resgrid.text('Security.RolesNotLoadedBody', 'The roles for these permissions could not be loaded. Reload the page to change them.'));
                    }
                });
            }
            $(document).ready(function () {
                resgrid.common.analytics.track('Security Permissions');
                $('#AddUsers').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=0&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                $('#RemoveUsers').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=1&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                $('#CreateCall').change(function () {
                    var val = this.value;
                    if (val === "2") {
                        $('#callCreateNoRolesSpan').hide();
                        $('#callCreateRolesDiv').show();
                    }
                    else {
                        $('#callCreateNoRolesSpan').show();
                        $('#callCreateRolesDiv').hide();
                    }
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=2&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                initPermRoles("#callCreateRoles", 2);
                if ($("#CreateCall").val() === "2") {
                    $('#callCreateNoRolesSpan').hide();
                    $('#callCreateRolesDiv').show();
                }
                else {
                    $('#callCreateNoRolesSpan').show();
                    $('#callCreateRolesDiv').hide();
                }
                $('#CreateTraining').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=3&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CreateTraining").val() === "2") {
                        $('#trainingCreateNoRolesSpan').hide();
                        $('#trainingCreateRolesDiv').show();
                    }
                    else {
                        $('#trainingCreateNoRolesSpan').show();
                        $('#trainingCreateRolesDiv').hide();
                    }
                });
                if ($("#CreateTraining").val() === "2") {
                    $('#trainingCreateNoRolesSpan').hide();
                    $('#trainingCreateRolesDiv').show();
                }
                else {
                    $('#trainingCreateNoRolesSpan').show();
                    $('#trainingCreateRolesDiv').hide();
                }
                initPermRoles("#trainingCreateRoles", 3);
                $('#CreateDocument').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=4&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CreateDocument").val() === "2") {
                        $('#documentCreateNoRolesSpan').hide();
                        $('#documentCreateRolesDiv').show();
                    }
                    else {
                        $('#documentCreateNoRolesSpan').show();
                        $('#documentCreateRolesDiv').hide();
                    }
                });
                if ($("#CreateDocument").val() === "2") {
                    $('#documentCreateNoRolesSpan').hide();
                    $('#documentCreateRolesDiv').show();
                }
                else {
                    $('#documentCreateNoRolesSpan').show();
                    $('#documentCreateRolesDiv').hide();
                }
                initPermRoles("#documentCreateRoles", 4);
                $('#CreateCalendarEntry').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=5&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CreateCalendarEntry").val() === "2") {
                        $('#calendarEntriesCreateNoRolesSpan').hide();
                        $('#calendarEntriesCreateRolesDiv').show();
                    }
                    else {
                        $('#calendarEntriesCreateNoRolesSpan').show();
                        $('#calendarEntriesCreateRolesDiv').hide();
                    }
                });
                if ($("#CreateCalendarEntry").val() === "2") {
                    $('#calendarEntriesCreateNoRolesSpan').hide();
                    $('#calendarEntriesCreateRolesDiv').show();
                }
                else {
                    $('#calendarEntriesCreateNoRolesSpan').show();
                    $('#calendarEntriesCreateRolesDiv').hide();
                }
                initPermRoles("#calendarEntiresCreateRoles", 5);
                $('#CreateNote').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=6&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CreateNote").val() === "2") {
                        $('#noteCreateNoRolesSpan').hide();
                        $('#noteCreateRolesDiv').show();
                    }
                    else {
                        $('#noteCreateNoRolesSpan').show();
                        $('#noteCreateRolesDiv').hide();
                    }
                });
                if ($("#CreateNote").val() === "2") {
                    $('#noteCreateNoRolesSpan').hide();
                    $('#noteCreateRolesDiv').show();
                }
                else {
                    $('#noteCreateNoRolesSpan').show();
                    $('#noteCreateRolesDiv').hide();
                }
                initPermRoles("#noteCreateRoles", 6);
                $('#CreateLog').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=7&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CreateLog").val() === "2") {
                        $('#logCreateNoRolesSpan').hide();
                        $('#logCreateRolesDiv').show();
                    }
                    else {
                        $('#logCreateNoRolesSpan').show();
                        $('#logCreateRolesDiv').hide();
                    }
                });
                if ($("#CreateLog").val() === "2") {
                    $('#logCreateNoRolesSpan').hide();
                    $('#logCreateRolesDiv').show();
                }
                else {
                    $('#logCreateNoRolesSpan').show();
                    $('#logCreateRolesDiv').hide();
                }
                initPermRoles("#logCreateRoles", 7);

                // Delete Log
                ////////////////////////////////////////////////////////
                $('#DeleteLog').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=27&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#DeleteLog").val() === "2") {
                        $('#logDeleteNoRolesSpan').hide();
                        $('#logDeleteRolesDiv').show();
                    }
                    else {
                        $('#logDeleteNoRolesSpan').show();
                        $('#logDeleteRolesDiv').hide();
                    }
                });
                if ($("#DeleteLog").val() === "2") {
                    $('#logDeleteNoRolesSpan').hide();
                    $('#logDeleteRolesDiv').show();
                }
                else {
                    $('#logDeleteNoRolesSpan').show();
                    $('#logDeleteRolesDiv').hide();
                }
                initPermRoles("#logDeleteRoles", 27);
                ////////////////////////////////////////////////////////

                $('#CreateShift').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=8&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CreateShift").val() === "2") {
                        $('#shiftCreateNoRolesSpan').hide();
                        $('#shiftCreateRolesDiv').show();
                    }
                    else {
                        $('#shiftCreateNoRolesSpan').show();
                        $('#shiftCreateRolesDiv').hide();
                    }
                });
                if ($("#CreateShift").val() === "2") {
                    $('#shiftCreateNoRolesSpan').hide();
                    $('#shiftCreateRolesDiv').show();
                }
                else {
                    $('#shiftCreateNoRolesSpan').show();
                    $('#shiftCreateRolesDiv').hide();
                }
                initPermRoles("#shiftCreateRoles", 8);
                $('#ViewPersonalInfo').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=9&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ViewPersonalInfo").val() === "2") {
                        $('#personalInfooRolesSpan').hide();
                        $('#personalInfoRolesDiv').show();
                    }
                    else {
                        $('#personalInfooRolesSpan').show();
                        $('#personalInfoRolesDiv').hide();
                    }
                });
                if ($("#ViewPersonalInfo").val() === "2") {
                    $('#personalInfooRolesSpan').hide();
                    $('#personalInfoRolesDiv').show();
                }
                else {
                    $('#personalInfooRolesSpan').show();
                    $('#personalInfoRolesDiv').hide();
                }
                initPermRoles("#personalInfoRoles", 9);
                $('#AdjustInventory').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=10&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#AdjustInventory").val() === "2") {
                        $('#adjustInventoryRolesSpan').hide();
                        $('#adjustInventoryRolesDiv').show();
                    }
                    else {
                        $('#adjustInventoryRolesSpan').show();
                        $('#adjustInventoryRolesDiv').hide();
                    }
                });
                if ($("#AdjustInventory").val() === "2") {
                    $('#adjustInventoryRolesSpan').hide();
                    $('#adjustInventoryRolesDiv').show();
                }
                else {
                    $('#adjustInventoryRolesSpan').show();
                    $('#adjustInventoryRolesDiv').hide();
                }
                initPermRoles("#adjustInventoryRoles", 10);
                $('#ViewPersonnelLocation').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=11&perm=' + val + '&lockToGroup=' + $('#LockViewPersonneLocationToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ViewPersonnelLocation").val() === "2") {
                        $('#viewPersonnelLocationRolesSpan').hide();
                        $('#viewPersonnelLocationRolesDiv').show();
                    }
                    else {
                        $('#viewPersonnelLocationRolesSpan').show();
                        $('#viewPersonnelLocationRolesDiv').hide();
                    }
                });
                if ($("#ViewPersonnelLocation").val() === "2") {
                    $('#viewPersonnelLocationRolesSpan').hide();
                    $('#viewPersonnelLocationRolesDiv').show();
                }
                else {
                    $('#viewPersonnelLocationRolesSpan').show();
                    $('#viewPersonnelLocationRolesDiv').hide();
                }
                initPermRoles("#viewPersonnelLocationRoles", 11, function () { return $('#LockViewPersonneLocationToGroup').is(':checked'); });
                $('#LockViewPersonneLocationToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=11&perm=' + $('#ViewPersonnelLocation').val() + '&lockToGroup=' + $('#LockViewPersonneLocationToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });

                // View unit location
                $('#ViewUnitLocation').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=12&perm=' + val + '&lockToGroup=' + $('#LockViewUnitLocationToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ViewUnitLocation").val() === "2") {
                        $('#viewUnitLocationsRolesSpan').hide();
                        $('#viewUnitLocationsRolesDiv').show();
                    }
                    else {
                        $('#viewUnitLocationsRolesSpan').show();
                        $('#viewUnitLocationsRolesDiv').hide();
                    }
                });
                if ($("#ViewUnitLocation").val() === "2") {
                    $('#viewUnitLocationsRolesSpan').hide();
                    $('#viewUnitLocationsRolesDiv').show();
                }
                else {
                    $('#viewUnitLocationsRolesSpan').show();
                    $('#viewUnitLocationsRolesDiv').hide();
                }
                initPermRoles("#viewUnitLocationsRoles", 12, function () { return $('#LockViewUnitLocationToGroup').is(':checked'); });
                $('#LockViewUnitLocationToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=12&perm=' + $('#ViewUnitLocation').val() + '&lockToGroup=' + $('#LockViewUnitLocationToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });

                // Create message
                ////////////////////////////////////////////////////////
                $('#CreateMessage').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=13&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CreateMessage").val() === "2") {
                        $('#createMessagesRolesSpan').hide();
                        $('#createMessagesRolesDiv').show();
                    }
                    else {
                        $('#adjustInventoryRolesSpan').show();
                        $('#createMessagesRolesDiv').hide();
                    }
                });
                if ($("#CreateMessage").val() === "2") {
                    $('#createMessagesRolesSpan').hide();
                    $('#createMessagesRolesDiv').show();
                }
                else {
                    $('#createMessagesRolesSpan').show();
                    $('#createMessagesRolesDiv').hide();
                }

                initPermRoles("#createMessagesRoles", 13);
                ////////////////////////////////////////////////////////

                // View Group Users
                ////////////////////////////////////////////////////////
                $('#ViewGroupsUsers').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=14&perm=' + val + '&lockToGroup=' + $('#LockViewGroupsUsersToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ViewGroupsUsers").val() === "2") {
                        $('#viewUsersRolesSpan').hide();
                        $('#viewUsersRolesDiv').show();
                    }
                    else {
                        $('#viewUsersRolesSpan').show();
                        $('#viewUsersRolesDiv').hide();
                    }
                });
                if ($("#ViewGroupsUsers").val() === "2") {
                    $('#viewUsersRolesSpan').hide();
                    $('#viewUsersRolesDiv').show();
                }
                else {
                    $('#viewUsersRolesSpan').show();
                    $('#viewUsersRolesDiv').hide();
                }
                $('#LockViewGroupsUsersToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=14&perm=' + $('#ViewGroupsUsers').val() + '&lockToGroup=' + $('#LockViewGroupsUsersToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });

                initPermRoles("#viewUsersRoles", 14, function () { return $('#LockViewGroupsUsersToGroup').is(':checked'); });
                ////////////////////////////////////////////////////////

                // Delete Call
                ////////////////////////////////////////////////////////
                $('#DeleteCall').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=15&perm=' + val + '&lockToGroup=' + $('#LockDeleteCallToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#DeleteCall").val() === "2") {
                        $('#deleteCallsRolesSpan').hide();
                        $('#deleteCallsRolesDiv').show();
                    }
                    else {
                        $('#deleteCallsRolesSpan').show();
                        $('#deleteCallsRolesDiv').hide();
                    }
                });
                if ($("#DeleteCall").val() === "2") {
                    $('#deleteCallsRolesSpan').hide();
                    $('#deleteCallsRolesDiv').show();
                }
                else {
                    $('#deleteCallsRolesSpan').show();
                    $('#deleteCallsRolesDiv').hide();
                }
                initPermRoles("#deleteCallsRoles", 15, function () { return $('#LockDeleteCallToGroup').is(':checked'); });
                $('#LockDeleteCallToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=15&perm=' + $('#DeleteCall').val() + '&lockToGroup=' + $('#LockDeleteCallToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                ////////////////////////////////////////////////////////

                // Close Call
                ////////////////////////////////////////////////////////
                $('#CloseCall').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=16&perm=' + val + '&lockToGroup=' + $('#LockCloseCallToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CloseCall").val() === "2") {
                        $('#closeCallsRolesSpan').hide();
                        $('#closeCallsRolesDiv').show();
                    }
                    else {
                        $('#closeCallsRolesSpan').show();
                        $('#closeCallsRolesDiv').hide();
                    }
                });
                if ($("#CloseCall").val() === "2") {
                    $('#closeCallsRolesSpan').hide();
                    $('#closeCallsRolesDiv').show();
                }
                else {
                    $('#closeCallsRolesSpan').show();
                    $('#closeCallsRolesDiv').hide();
                }
                initPermRoles("#closeCallsRoles", 16, function () { return $('#LockCloseCallToGroup').is(':checked'); });
                $('#LockCloseCallToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=16&perm=' + $('#CloseCall').val() + '&lockToGroup=' + $('#LockCloseCallToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                ////////////////////////////////////////////////////////

                // Add Call Data
                ////////////////////////////////////////////////////////
                $('#AddCallData').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=17&perm=' + val + '&lockToGroup=' + $('#LockAddCallDataToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#AddCallData").val() === "2") {
                        $('#addCallDataRolesSpan').hide();
                        $('#addCallDataRolesDiv').show();
                    }
                    else {
                        $('#addCallDataRolesSpan').show();
                        $('#addCallDataRolesDiv').hide();
                    }
                });
                if ($("#AddCallData").val() === "2") {
                    $('#addCallDataRolesSpan').hide();
                    $('#addCallDataRolesDiv').show();
                }
                else {
                    $('#addCallDataRolesSpan').show();
                    $('#addCallDataRolesDiv').hide();
                }
                initPermRoles("#addCallDataRoles", 17, function () { return $('#LockAddCallDataToGroup').is(':checked'); });
                $('#LockAddCallDataToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=17&perm=' + $('#AddCallData').val() + '&lockToGroup=' + $('#LockAddCallDataToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                ////////////////////////////////////////////////////////

                // View Groups Units
                ////////////////////////////////////////////////////////
                $('#ViewGroupsUnits').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=18&perm=' + val + '&lockToGroup=' + $('#LockViewGroupsUnitsToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ViewGroupsUnits").val() === "2") {
                        $('#viewUnitsRolesSpan').hide();
                        $('#viewUnitsRolesDiv').show();
                    }
                    else {
                        $('#viewUnitsRolesSpan').show();
                        $('#viewUnitsRolesDiv').hide();
                    }
                });
                if ($("#ViewGroupsUnits").val() === "2") {
                    $('#viewUnitsRolesSpan').hide();
                    $('#viewUnitsRolesDiv').show();
                }
                else {
                    $('#viewUnitsRolesSpan').show();
                    $('#viewUnitsRolesDiv').hide();
                }
                initPermRoles("#viewUnitsRoles", 18, function () { return $('#LockViewGroupsUnitsToGroup').is(':checked'); });
                $('#LockViewGroupsUnitsToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=18&perm=' + $('#ViewGroupsUnits').val() + '&lockToGroup=' + $('#LockViewGroupsUnitsToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                ////////////////////////////////////////////////////////


                // View Contacts (ContactView = 20)
                ////////////////////////////////////////////////////////
                $('#ViewContacts').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=20&perm=' + val + '&lockToGroup=false',
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ViewContacts").val() === "2") {
                        $('#viewContactsRolesSpan').hide();
                        $('#viewContactsRolesDiv').show();
                    }
                    else {
                        $('#viewContactsRolesSpan').show();
                        $('#viewContactsRolesDiv').hide();
                    }
                });
                if ($("#ViewContacts").val() === "2") {
                    $('#viewContactsRolesSpan').hide();
                    $('#viewContactsRolesDiv').show();
                }
                else {
                    $('#viewContactsRolesSpan').show();
                    $('#viewContactsRolesDiv').hide();
                }
                initPermRoles("#viewContactsRoles", 20);
                ////////////////////////////////////////////////////////


                // Edit Contacts (ContactEdit = 19)
                ////////////////////////////////////////////////////////
                $('#EditContacts').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=19&perm=' + val + '&lockToGroup=false',
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#EditContacts").val() === "2") {
                        $('#editContactsRolesSpan').hide();
                        $('#editContactsRolesDiv').show();
                    }
                    else {
                        $('#editContactsRolesSpan').show();
                        $('#editContactsRolesDiv').hide();
                    }
                });
                if ($("#EditContacts").val() === "2") {
                    $('#editContactsRolesSpan').hide();
                    $('#editContactsRolesDiv').show();
                }
                else {
                    $('#editContactsRolesSpan').show();
                    $('#editContactsRolesDiv').hide();
                }
                initPermRoles("#editContactsRoles", 19);
                ////////////////////////////////////////////////////////


                // Delete Contacts
                ////////////////////////////////////////////////////////
                $('#DeleteContacts').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=21&perm=' + val + '&lockToGroup=false',
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#DeleteContacts").val() === "2") {
                        $('#deleteContactsRolesSpan').hide();
                        $('#deleteContactsRolesDiv').show();
                    }
                    else {
                        $('#deleteContactsRolesSpan').show();
                        $('#deleteContactsRolesDiv').hide();
                    }
                });
                if ($("#DeleteContacts").val() === "2") {
                    $('#deleteContactsRolesSpan').hide();
                    $('#deleteContactsRolesDiv').show();
                }
                else {
                    $('#deleteContactsRolesSpan').show();
                    $('#deleteContactsRolesDiv').hide();
                }
                initPermRoles("#deleteContactsRoles", 21);
                ////////////////////////////////////////////////////////

                // Create/Edit Workflows
                ////////////////////////////////////////////////////////
                $('#CreateWorkflow').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=22&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) { }).fail(permissionNotSaved);
                    if (val === "2") {
                        $('#workflowCreateNoRolesSpan').hide();
                        $('#workflowCreateRolesDiv').show();
                    } else {
                        $('#workflowCreateNoRolesSpan').show();
                        $('#workflowCreateRolesDiv').hide();
                    }
                });
                if ($("#CreateWorkflow").val() === "2") {
                    $('#workflowCreateNoRolesSpan').hide();
                    $('#workflowCreateRolesDiv').show();
                } else {
                    $('#workflowCreateNoRolesSpan').show();
                    $('#workflowCreateRolesDiv').hide();
                }
                initPermRoles("#workflowCreateRoles", 22);
                ////////////////////////////////////////////////////////

                // Manage Workflow Credentials
                ////////////////////////////////////////////////////////
                $('#ManageWorkflowCredentials').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=23&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) { }).fail(permissionNotSaved);
                    if (val === "2") {
                        $('#workflowCredentialsNoRolesSpan').hide();
                        $('#workflowCredentialsRolesDiv').show();
                    } else {
                        $('#workflowCredentialsNoRolesSpan').show();
                        $('#workflowCredentialsRolesDiv').hide();
                    }
                });
                if ($("#ManageWorkflowCredentials").val() === "2") {
                    $('#workflowCredentialsNoRolesSpan').hide();
                    $('#workflowCredentialsRolesDiv').show();
                } else {
                    $('#workflowCredentialsNoRolesSpan').show();
                    $('#workflowCredentialsRolesDiv').hide();
                }
                initPermRoles("#workflowCredentialsRoles", 23);
                ////////////////////////////////////////////////////////

                // View Workflow Runs
                ////////////////////////////////////////////////////////
                $('#ViewWorkflowRuns').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=24&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) { }).fail(permissionNotSaved);
                    if (val === "2") {
                        $('#workflowRunsNoRolesSpan').hide();
                        $('#workflowRunsRolesDiv').show();
                    } else {
                        $('#workflowRunsNoRolesSpan').show();
                        $('#workflowRunsRolesDiv').hide();
                    }
                });
                if ($("#ViewWorkflowRuns").val() === "2") {
                    $('#workflowRunsNoRolesSpan').hide();
                    $('#workflowRunsRolesDiv').show();
                } else {
                    $('#workflowRunsNoRolesSpan').show();
                    $('#workflowRunsRolesDiv').hide();
                }
                initPermRoles("#workflowRunsRoles", 24);
                ////////////////////////////////////////////////////////

                // Use Calendar Sync
                ////////////////////////////////////////////////////////
                $('#UseCalendarSync').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=28&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#UseCalendarSync").val() === "2") {
                        $('#calSyncNoRolesSpan').hide();
                        $('#calSyncRolesDiv').show();
                    } else {
                        $('#calSyncNoRolesSpan').show();
                        $('#calSyncRolesDiv').hide();
                    }
                });
                if ($("#UseCalendarSync").val() === "2") {
                    $('#calSyncNoRolesSpan').hide();
                    $('#calSyncRolesDiv').show();
                } else {
                    $('#calSyncNoRolesSpan').show();
                    $('#calSyncRolesDiv').hide();
                }
                initPermRoles("#calSyncRoles", 28);
                ////////////////////////////////////////////////////////

                // Dispatch App Login
                ////////////////////////////////////////////////////////
                $('#DispatchAppLogin').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=29&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#DispatchAppLogin").val() === "2") {
                        $('#dispatchAppLoginNoRolesSpan').hide();
                        $('#dispatchAppLoginRolesDiv').show();
                    } else {
                        $('#dispatchAppLoginNoRolesSpan').show();
                        $('#dispatchAppLoginRolesDiv').hide();
                    }
                });
                if ($("#DispatchAppLogin").val() === "2") {
                    $('#dispatchAppLoginNoRolesSpan').hide();
                    $('#dispatchAppLoginRolesDiv').show();
                } else {
                    $('#dispatchAppLoginNoRolesSpan').show();
                    $('#dispatchAppLoginRolesDiv').hide();
                }
                initPermRoles("#dispatchAppLoginRoles", 29);
                ////////////////////////////////////////////////////////

                // Command App Login
                ////////////////////////////////////////////////////////
                $('#CommandAppLogin').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=30&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#CommandAppLogin").val() === "2") {
                        $('#commandAppLoginNoRolesSpan').hide();
                        $('#commandAppLoginRolesDiv').show();
                    } else {
                        $('#commandAppLoginNoRolesSpan').show();
                        $('#commandAppLoginRolesDiv').hide();
                    }
                });
                if ($("#CommandAppLogin").val() === "2") {
                    $('#commandAppLoginNoRolesSpan').hide();
                    $('#commandAppLoginRolesDiv').show();
                } else {
                    $('#commandAppLoginNoRolesSpan').show();
                    $('#commandAppLoginRolesDiv').hide();
                }
                initPermRoles("#commandAppLoginRoles", 30);
                ////////////////////////////////////////////////////////

                // Assign Training (assign and report)
                ////////////////////////////////////////////////////////
                $('#AssignTraining').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=126&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#AssignTraining").val() === "2") {
                        $('#trainingAssignNoRolesSpan').hide();
                        $('#trainingAssignRolesDiv').show();
                    } else {
                        $('#trainingAssignNoRolesSpan').show();
                        $('#trainingAssignRolesDiv').hide();
                    }
                });
                if ($("#AssignTraining").val() === "2") {
                    $('#trainingAssignNoRolesSpan').hide();
                    $('#trainingAssignRolesDiv').show();
                } else {
                    $('#trainingAssignNoRolesSpan').show();
                    $('#trainingAssignRolesDiv').hide();
                }
                initPermRoles("#trainingAssignRoles", 126);
                ////////////////////////////////////////////////////////
                // Delete Training (archive and delete)
                ////////////////////////////////////////////////////////
                $('#DeleteTraining').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=127&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#DeleteTraining").val() === "2") {
                        $('#trainingDeleteNoRolesSpan').hide();
                        $('#trainingDeleteRolesDiv').show();
                    } else {
                        $('#trainingDeleteNoRolesSpan').show();
                        $('#trainingDeleteRolesDiv').hide();
                    }
                });
                if ($("#DeleteTraining").val() === "2") {
                    $('#trainingDeleteNoRolesSpan').hide();
                    $('#trainingDeleteRolesDiv').show();
                } else {
                    $('#trainingDeleteNoRolesSpan').show();
                    $('#trainingDeleteRolesDiv').hide();
                }
                initPermRoles("#trainingDeleteRoles", 127);
                ////////////////////////////////////////////////////////
                // AuthorProtocols
                ////////////////////////////////////////////////////////
                $('#AuthorProtocols').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=128&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#AuthorProtocols").val() === "2") {
                        $('#protocolAuthorNoRolesSpan').hide();
                        $('#protocolAuthorRolesDiv').show();
                    } else {
                        $('#protocolAuthorNoRolesSpan').show();
                        $('#protocolAuthorRolesDiv').hide();
                    }
                });
                if ($("#AuthorProtocols").val() === "2") {
                    $('#protocolAuthorNoRolesSpan').hide();
                    $('#protocolAuthorRolesDiv').show();
                } else {
                    $('#protocolAuthorNoRolesSpan').show();
                    $('#protocolAuthorRolesDiv').hide();
                }
                initPermRoles("#protocolAuthorRoles", 128);
                ////////////////////////////////////////////////////////
                // ApproveProtocols
                ////////////////////////////////////////////////////////
                $('#ApproveProtocols').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=129&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ApproveProtocols").val() === "2") {
                        $('#protocolApproveNoRolesSpan').hide();
                        $('#protocolApproveRolesDiv').show();
                    } else {
                        $('#protocolApproveNoRolesSpan').show();
                        $('#protocolApproveRolesDiv').hide();
                    }
                });
                if ($("#ApproveProtocols").val() === "2") {
                    $('#protocolApproveNoRolesSpan').hide();
                    $('#protocolApproveRolesDiv').show();
                } else {
                    $('#protocolApproveNoRolesSpan').show();
                    $('#protocolApproveRolesDiv').hide();
                }
                initPermRoles("#protocolApproveRoles", 129);
                ////////////////////////////////////////////////////////
                // ManageProtocolAcknowledgments
                ////////////////////////////////////////////////////////
                $('#ManageProtocolAcknowledgments').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=130&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ManageProtocolAcknowledgments").val() === "2") {
                        $('#protocolAcknowledgeNoRolesSpan').hide();
                        $('#protocolAcknowledgeRolesDiv').show();
                    } else {
                        $('#protocolAcknowledgeNoRolesSpan').show();
                        $('#protocolAcknowledgeRolesDiv').hide();
                    }
                });
                if ($("#ManageProtocolAcknowledgments").val() === "2") {
                    $('#protocolAcknowledgeNoRolesSpan').hide();
                    $('#protocolAcknowledgeRolesDiv').show();
                } else {
                    $('#protocolAcknowledgeNoRolesSpan').show();
                    $('#protocolAcknowledgeRolesDiv').hide();
                }
                initPermRoles("#protocolAcknowledgeRoles", 130);
                ////////////////////////////////////////////////////////
                // ManageCourses
                ////////////////////////////////////////////////////////
                $('#ManageCourses').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=132&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ManageCourses").val() === "2") {
                        $('#manageCoursesNoRolesSpan').hide();
                        $('#manageCoursesRolesDiv').show();
                    } else {
                        $('#manageCoursesNoRolesSpan').show();
                        $('#manageCoursesRolesDiv').hide();
                    }
                });
                if ($("#ManageCourses").val() === "2") {
                    $('#manageCoursesNoRolesSpan').hide();
                    $('#manageCoursesRolesDiv').show();
                } else {
                    $('#manageCoursesNoRolesSpan').show();
                    $('#manageCoursesRolesDiv').hide();
                }
                initPermRoles("#manageCoursesRoles", 132);
                ////////////////////////////////////////////////////////
                // GradeAssessments
                ////////////////////////////////////////////////////////
                $('#GradeAssessments').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=133&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#GradeAssessments").val() === "2") {
                        $('#gradeAssessmentsNoRolesSpan').hide();
                        $('#gradeAssessmentsRolesDiv').show();
                    } else {
                        $('#gradeAssessmentsNoRolesSpan').show();
                        $('#gradeAssessmentsRolesDiv').hide();
                    }
                });
                if ($("#GradeAssessments").val() === "2") {
                    $('#gradeAssessmentsNoRolesSpan').hide();
                    $('#gradeAssessmentsRolesDiv').show();
                } else {
                    $('#gradeAssessmentsNoRolesSpan').show();
                    $('#gradeAssessmentsRolesDiv').hide();
                }
                initPermRoles("#gradeAssessmentsRoles", 133);
                ////////////////////////////////////////////////////////
                // ReviewDispatchCases (Protocols P5 QA)
                ////////////////////////////////////////////////////////
                $('#ReviewDispatchCases').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=134&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ReviewDispatchCases").val() === "2") {
                        $('#reviewDispatchCasesNoRolesSpan').hide();
                        $('#reviewDispatchCasesRolesDiv').show();
                    } else {
                        $('#reviewDispatchCasesNoRolesSpan').show();
                        $('#reviewDispatchCasesRolesDiv').hide();
                    }
                });
                if ($("#ReviewDispatchCases").val() === "2") {
                    $('#reviewDispatchCasesNoRolesSpan').hide();
                    $('#reviewDispatchCasesRolesDiv').show();
                } else {
                    $('#reviewDispatchCasesNoRolesSpan').show();
                    $('#reviewDispatchCasesRolesDiv').hide();
                }
                initPermRoles("#reviewDispatchCasesRoles", 134);
                ////////////////////////////////////////////////////////
                // RecordTrainingCompletions (round 7B, 135)
                ////////////////////////////////////////////////////////
                $('#RecordTrainingCompletions').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=135&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#RecordTrainingCompletions").val() === "2") {
                        $('#recordTrainingCompletionsNoRolesSpan').hide();
                        $('#recordTrainingCompletionsRolesDiv').show();
                    } else {
                        $('#recordTrainingCompletionsNoRolesSpan').show();
                        $('#recordTrainingCompletionsRolesDiv').hide();
                    }
                });
                if ($("#RecordTrainingCompletions").val() === "2") {
                    $('#recordTrainingCompletionsNoRolesSpan').hide();
                    $('#recordTrainingCompletionsRolesDiv').show();
                } else {
                    $('#recordTrainingCompletionsNoRolesSpan').show();
                    $('#recordTrainingCompletionsRolesDiv').hide();
                }
                initPermRoles("#recordTrainingCompletionsRoles", 135);
                ////////////////////////////////////////////////////////
                // ManageContentSets (round 10 A3, 136)
                ////////////////////////////////////////////////////////
                $('#ManageContentSets').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=136&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ManageContentSets").val() === "2") {
                        $('#manageContentSetsNoRolesSpan').hide();
                        $('#manageContentSetsRolesDiv').show();
                    } else {
                        $('#manageContentSetsNoRolesSpan').show();
                        $('#manageContentSetsRolesDiv').hide();
                    }
                });
                if ($("#ManageContentSets").val() === "2") {
                    $('#manageContentSetsNoRolesSpan').hide();
                    $('#manageContentSetsRolesDiv').show();
                } else {
                    $('#manageContentSetsNoRolesSpan').show();
                    $('#manageContentSetsRolesDiv').hide();
                }
                initPermRoles("#manageContentSetsRoles", 136);
                ////////////////////////////////////////////////////////
                // ManageFireProtection (Industrial ERT G3, 137)
                ////////////////////////////////////////////////////////
                $('#ManageFireProtection').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=137&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ManageFireProtection").val() === "2") {
                        $('#manageFireProtectionNoRolesSpan').hide();
                        $('#manageFireProtectionRolesDiv').show();
                    } else {
                        $('#manageFireProtectionNoRolesSpan').show();
                        $('#manageFireProtectionRolesDiv').hide();
                    }
                });
                if ($("#ManageFireProtection").val() === "2") {
                    $('#manageFireProtectionNoRolesSpan').hide();
                    $('#manageFireProtectionRolesDiv').show();
                } else {
                    $('#manageFireProtectionNoRolesSpan').show();
                    $('#manageFireProtectionRolesDiv').hide();
                }
                initPermRoles("#manageFireProtectionRoles", 137);
                ////////////////////////////////////////////////////////
                // RecordInventoryUsage (Industrial ERT G5 M4, 138)
                ////////////////////////////////////////////////////////
                $('#RecordInventoryUsage').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=138&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#RecordInventoryUsage").val() === "2") {
                        $('#recordInventoryUsageNoRolesSpan').hide();
                        $('#recordInventoryUsageRolesDiv').show();
                    } else {
                        $('#recordInventoryUsageNoRolesSpan').show();
                        $('#recordInventoryUsageRolesDiv').hide();
                    }
                });
                if ($("#RecordInventoryUsage").val() === "2") {
                    $('#recordInventoryUsageNoRolesSpan').hide();
                    $('#recordInventoryUsageRolesDiv').show();
                } else {
                    $('#recordInventoryUsageNoRolesSpan').show();
                    $('#recordInventoryUsageRolesDiv').hide();
                }
                initPermRoles("#recordInventoryUsageRoles", 138);
                ////////////////////////////////////////////////////////
                // UpdatePublicConditions (lifeguard use case G1, 140)
                ////////////////////////////////////////////////////////
                $('#UpdatePublicConditions').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=140&perm=' + val + '&lockToGroup=' + $('#LockUpdatePublicConditionsToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#UpdatePublicConditions").val() === "2") {
                        $('#updatePublicConditionsNoRolesSpan').hide();
                        $('#updatePublicConditionsRolesDiv').show();
                    } else {
                        $('#updatePublicConditionsNoRolesSpan').show();
                        $('#updatePublicConditionsRolesDiv').hide();
                    }
                });
                if ($("#UpdatePublicConditions").val() === "2") {
                    $('#updatePublicConditionsNoRolesSpan').hide();
                    $('#updatePublicConditionsRolesDiv').show();
                } else {
                    $('#updatePublicConditionsNoRolesSpan').show();
                    $('#updatePublicConditionsRolesDiv').hide();
                }
                initPermRoles("#updatePublicConditionsRoles", 140, function () { return $('#LockUpdatePublicConditionsToGroup').is(':checked'); });
                $('#LockUpdatePublicConditionsToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=140&perm=' + $('#UpdatePublicConditions').val() + '&lockToGroup=' + $('#LockUpdatePublicConditionsToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                ////////////////////////////////////////////////////////
                // RecordPeopleCounts (People Counts, 141)
                ////////////////////////////////////////////////////////
                $('#RecordPeopleCounts').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=141&perm=' + val + '&lockToGroup=' + $('#LockRecordPeopleCountsToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#RecordPeopleCounts").val() === "2") {
                        $('#recordPeopleCountsNoRolesSpan').hide();
                        $('#recordPeopleCountsRolesDiv').show();
                    } else {
                        $('#recordPeopleCountsNoRolesSpan').show();
                        $('#recordPeopleCountsRolesDiv').hide();
                    }
                });
                if ($("#RecordPeopleCounts").val() === "2") {
                    $('#recordPeopleCountsNoRolesSpan').hide();
                    $('#recordPeopleCountsRolesDiv').show();
                } else {
                    $('#recordPeopleCountsNoRolesSpan').show();
                    $('#recordPeopleCountsRolesDiv').hide();
                }
                initPermRoles("#recordPeopleCountsRoles", 141, function () { return $('#LockRecordPeopleCountsToGroup').is(':checked'); });
                $('#LockRecordPeopleCountsToGroup').change(function () {
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=141&perm=' + $('#RecordPeopleCounts').val() + '&lockToGroup=' + $('#LockRecordPeopleCountsToGroup').is(':checked'),
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                });
                ////////////////////////////////////////////////////////
                // View Command Boards
                ////////////////////////////////////////////////////////
                $('#ViewCommandBoards').change(function () {
                    var val = this.value;
                    savePermission({
                        url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=125&perm=' + val,
                        type: 'POST',
                        headers: { 'RequestVerificationToken': antiForgeryToken() }
                    }).done(function (results) {
                    }).fail(permissionNotSaved);
                    if ($("#ViewCommandBoards").val() === "2") {
                        $('#viewCommandBoardsNoRolesSpan').hide();
                        $('#viewCommandBoardsRolesDiv').show();
                    } else {
                        $('#viewCommandBoardsNoRolesSpan').show();
                        $('#viewCommandBoardsRolesDiv').hide();
                    }
                });
                if ($("#ViewCommandBoards").val() === "2") {
                    $('#viewCommandBoardsNoRolesSpan').hide();
                    $('#viewCommandBoardsRolesDiv').show();
                } else {
                    $('#viewCommandBoardsNoRolesSpan').show();
                    $('#viewCommandBoardsRolesDiv').hide();
                }
                initPermRoles("#viewCommandBoardsRoles", 125);
                ////////////////////////////////////////////////////////

                // Advanced Data Protection permissions: only 32 and 38 are on the screen (31, 33-37 and 39 are enforced nowhere)
                ////////////////////////////////////////////////////////
                var adpPermissions = [
                    { sel: '#ViewProtectedCallData', type: 32, roles: '#adpViewCallRoles', span: '#adpViewCallNoRolesSpan', div: '#adpViewCallRolesDiv' },
                    { sel: '#ConfigureProtectedDataEgress', type: 38, roles: '#adpEgressRoles', span: '#adpEgressNoRolesSpan', div: '#adpEgressRolesDiv' },
                ];
                adpPermissions.forEach(function (p) {
                    var toggleRoles = function () {
                        if ($(p.sel).val() === "2") {
                            $(p.span).hide();
                            $(p.div).show();
                        } else {
                            $(p.span).show();
                            $(p.div).hide();
                        }
                    };
                    $(p.sel).change(function () {
                        savePermission({
                            url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=' + p.type + '&perm=' + this.value,
                            type: 'POST',
                            headers: { 'RequestVerificationToken': antiForgeryToken() }
                        }).done(function (results) {
                        }).fail(permissionNotSaved);
                        toggleRoles();
                    });
                    toggleRoles();
                    initPermRoles(p.roles, p.type);
                });
                ////////////////////////////////////////////////////////

                // Records (RMS) permissions (PermissionTypes 50-67). Rows are rendered from
                // RecordPermissionCatalog, so the wiring reads each row's data attributes instead of a
                // fixed list. Values 2 and 4 both take selected roles; rows with a lock checkbox send it
                // on every write so a dropdown or role change never resets the group lock, and
                // SetPermission keeps the saved roles when only the action changes.
                ////////////////////////////////////////////////////////
                $('tr[data-record-perm]').each(function () {
                    var row = $(this);
                    var type = row.data('record-perm');
                    var el = row.data('record-el');
                    var sel = '#' + el;
                    var lock = '#Lock_' + el;
                    var roles = '#' + el + 'Roles';
                    var span = '#' + el + 'NoRolesSpan';
                    var div = '#' + el + 'RolesDiv';
                    var lockValue = function () { return $(lock).length ? $(lock).is(':checked') : false; };
                    var toggleRoles = function () {
                        var v = $(sel).val();
                        if (v === "2" || v === "4") {
                            $(span).hide();
                            $(div).show();
                        } else {
                            $(span).show();
                            $(div).hide();
                        }
                    };
                    var postAction = function () {
                        return savePermission({
                            url: resgrid.absoluteBaseUrl + '/User/Security/SetPermission?type=' + type + '&perm=' + $(sel).val() + '&lockToGroup=' + lockValue(),
                            type: 'POST',
                            headers: { 'RequestVerificationToken': antiForgeryToken() }
                        });
                    };
                    var postRoles = function () {
                        return savePermission({
                            url: resgrid.absoluteBaseUrl + '/User/Security/SetPermissionData?type=' + type + '&data=' + encodeURIComponent(($(roles).val() || []).join(',')) + '&lockToGroup=' + lockValue(),
                            type: 'POST',
                            headers: { 'RequestVerificationToken': antiForgeryToken() }
                        });
                    };
                    $(sel).change(function () {
                        postAction().fail(permissionNotSaved);
                        toggleRoles();
                    });
                    $(lock).change(function () { postRoles().fail(permissionNotSaved); });
                    toggleRoles();
                    initPermRoles(roles, type, lockValue);
                });
                ////////////////////////////////////////////////////////

            });
        })(permissions = security.permissions || (security.permissions = {}));
    })(security = resgrid.security || (resgrid.security = {}));
})(resgrid || (resgrid = {}));
