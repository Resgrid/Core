
var resgrid;
(function (resgrid) {
    var profile;
    (function (profile) {
        var yourDepartments;
        (function (yourDepartments) {
            $(document).ready(function () {
                resgrid.common.analytics.track('Your Departments');
                $("#submit-button").click(function (event) {
                    var deparmentId = $('#deparmentId').val();
                    var departmentCode = $('#departmentCode').val();
                    if (deparmentId && departmentCode) {
                        $('#submit-button').attr("disabled", "disabled");
                        $.ajax({
                            url: resgrid.absoluteBaseUrl + '/User/Profile/JoinDepartment?id=' + deparmentId + '&code=' + departmentCode,
                            contentType: 'application/json; charset=utf-8',
                            type: 'GET'
                        }).done(function (result) {
                            if (result) {
                                $("#submit-button").removeAttr("disabled");
                                $('#errorMessage').show();
                                $('#errorMessage').text(result);
                            }
                            else {
                                $('#errorMessage').hide();
                                var form$ = $("#joinDepartmentForm");
                                form$.submit();
                            }
                        }).fail(function (jqXHR, textStatus, errorThrown) {
                            $("#submit-button").removeAttr("disabled");
                            $('#errorMessage').show();
                            $('#errorMessage').text(resgrid.text('YourDepartments.NotFound', 'Unknown department id or department code. Please reach out to an administrator of the department you want to join and ensure the values are correct.'));
                        });
                    }
                    else {
                        $('#errorMessage').show();
                        $('#errorMessage').text(resgrid.text('YourDepartments.IdAndCodeRequired', 'Department Id and Code are both required to attempt to join the department.'));
                    }
                    // prevent the form from submitting with the default action
                    return false;
                });
            });
            function switchActiveDepartment(departmentId) {
                $.ajax({
                    url: resgrid.absoluteBaseUrl + '/User/Profile/SetActiveDepartment',
                    data: JSON.stringify({
                        DepartmentId: departmentId
                    }),
					contentType: 'application/json',
					headers: { 'RequestVerificationToken': $('input[name="__RequestVerificationToken"]').first().val() },
                    type: 'POST'
                }).done(function () {
					window.location.href = resgrid.absoluteBaseUrl + '/User/Home/Dashboard';
				}).fail(function (xhr) {
					if (xhr.status === 403 && xhr.responseJSON && xhr.responseJSON.error === 'step_up_required' && xhr.responseJSON.redirectUrl) {
						// The department requires MFA this session has not completed: verify, then come back and switch.
						window.location.href = xhr.responseJSON.redirectUrl;
					} else if (xhr.status === 403 && xhr.responseJSON && xhr.responseJSON.error === 'sso_required' && xhr.responseJSON.redirectUrl) {
						// The department requires its own single sign-on: sign in through its provider.
						window.location.href = xhr.responseJSON.redirectUrl;
					} else if (xhr.status === 403) {
						window.alert(resgrid.text('YourDepartments.SsoRequired', 'This department requires its own SSO sign-in. Sign out, then sign in through that department\'s identity provider.'));
					}
				});
            }
            yourDepartments.switchActiveDepartment = switchActiveDepartment;
        })(yourDepartments = profile.yourDepartments || (profile.yourDepartments = {}));
    })(profile = resgrid.profile || (resgrid.profile = {}));
})(resgrid || (resgrid = {}));
