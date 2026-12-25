var resgrid;
(function (resgrid) {
    var commands;
    (function (commands) {
        var newcommand;
        (function (newcommand) {
            newcommand.assignmentCount = 0;

            $(document).ready(function () {
                resgrid.common.analytics.track('Command - Board Definition');
                $('#SelectedType').select2();
                var anyUnitType = resgrid.text('Command.AnyUnitType', 'Any unit type');
                var anyPersonnel = resgrid.text('Command.AnyPersonnel', 'Any personnel');
                $('#assignment-unittypes').select2({ placeholder: anyUnitType, allowClear: true });
                $('#assignment-personnelroles').select2({ placeholder: anyPersonnel, allowClear: true });
                $('.assignment-unittypes-inline').select2({ placeholder: anyUnitType, allowClear: true, width: '100%' });
                $('.assignment-personnelroles-inline').select2({ placeholder: anyPersonnel, allowClear: true, width: '100%' });

                // Continue numbering after any server-rendered lane rows (Edit page).
                newcommand.assignmentCount = parseInt($('#assignments').data('next-index'), 10) || 0;

                $('#newAssignmentModal').on('show.bs.modal', function () {
                    $('#assignment-name').val('');
                    $('#description-text').val('');
                    $('#assignment-lanetype').val('0');
                    $('#assignment-color').val('');
                    $('#assignment-minunits, #assignment-maxunits, #assignment-minunitpersonnel, #assignment-maxunitpersonnel, #assignment-mintimeinrole, #assignment-maxtimeinrole').val('');
                    $('#forceRequirements').prop('checked', false);
                    $('#assignment-unittypes, #assignment-personnelroles').val(null).trigger('change');
                });
            });

            function addAssignment() {
                var name = $.trim($('#assignment-name').val());
                if (!name) {
                    return;
                }

                $('#newAssignmentModal').modal('hide');

                var index = newcommand.assignmentCount++;
                var description = $('#description-text').val();
                var laneType = $('#assignment-lanetype').val() || '0';
                var laneColor = $('#assignment-color').val() || '';
                var limits = {
                    minUnits: $('#assignment-minunits').val() || '',
                    maxUnits: $('#assignment-maxunits').val() || '',
                    minUnitPersonnel: $('#assignment-minunitpersonnel').val() || '',
                    maxUnitPersonnel: $('#assignment-maxunitpersonnel').val() || '',
                    minTimeInRole: $('#assignment-mintimeinrole').val() || '',
                    maxTimeInRole: $('#assignment-maxtimeinrole').val() || ''
                };
                const forceRequirements = $('#forceRequirements').is(':checked') ? 'true' : 'false';

                const unitTypeIds = $('#assignment-unittypes').val() || [];
                const roleIds = $('#assignment-personnelroles').val() || [];

                var row = $('<tr></tr>');

                var nameCell = $('<td style="max-width: 215px;"></td>');
                nameCell.append($('<input type="hidden">').attr('name', 'assignmentId_' + index).val('0'));
                nameCell.append($('<input type="text" class="form-control">').attr({
                    name: 'assignmentName_' + index,
                    'aria-label': resgrid.text('Command.LaneName', 'Lane name')
                }).val(name));

                var laneCell = $('<td></td>');
                var laneSelect = $('#assignment-lanetype').clone().removeAttr('id').attr({
                    name: 'assignmentLaneType_' + index,
                    'aria-label': resgrid.text('Command.LaneType', 'Lane type')
                }).val(laneType);
                laneCell.append(laneSelect);

                var descriptionCell = $('<td></td>');
                descriptionCell.append($('<textarea class="form-control" rows="2"></textarea>')
                    .attr({ name: 'assignmentDescription_' + index, 'aria-label': resgrid.text('Command.LaneDescription', 'Lane description') }).val(description));

                var colorCell = $('<td></td>');
                var colorSelect = $('#assignment-color').clone().removeAttr('id').attr({
                    name: 'assignmentColor_' + index,
                    'aria-label': resgrid.text('Command.LaneColor', 'Lane color'),
                    'class': 'form-control assignment-color-inline'
                }).val(laneColor);
                colorCell.append(colorSelect);

                var limitsCell = $('<td></td>');
                var limitsWrap = $('<div style="display:flex;flex-wrap:wrap;gap:3px;"></div>');
                function limitInput(name, value, placeholder, title) {
                    return $('<input type="number" min="0" class="form-control" style="width:76px;display:inline-block;">')
                        .attr({ name: name + '_' + index, placeholder: placeholder, title: title, 'aria-label': title }).val(value);
                }
                limitsWrap.append(limitInput('assignmentMinUnits', limits.minUnits, resgrid.text('Command.MinUnitsShort', 'Min U'), resgrid.text('Command.MinUnitsTitle', 'Minimum units this lane should have (advisory under-filled indicator)')));
                limitsWrap.append(limitInput('assignmentMaxUnits', limits.maxUnits, resgrid.text('Command.MaxUnitsShort', 'Max U'), resgrid.text('Command.MaxUnitsTitle', 'Maximum units in this lane at once (blocks or warns per Force Requirements)')));
                limitsWrap.append(limitInput('assignmentMinUnitPersonnel', limits.minUnitPersonnel, resgrid.text('Command.MinPersonnelShort', 'Min P'), resgrid.text('Command.MinPersonnelTitle', 'Minimum personnel riding a unit for it to fit this lane')));
                limitsWrap.append(limitInput('assignmentMaxUnitPersonnel', limits.maxUnitPersonnel, resgrid.text('Command.MaxPersonnelShort', 'Max P'), resgrid.text('Command.MaxPersonnelTitle', 'Maximum personnel riding a unit for it to fit this lane')));
                limitsWrap.append(limitInput('assignmentMinTimeInRole', limits.minTimeInRole, resgrid.text('Command.MinTimeShort', 'Min T'), resgrid.text('Command.MinTimeTitle', 'Minimum minutes before rotating out (early rotation is flagged, never blocked)')));
                limitsWrap.append(limitInput('assignmentMaxTimeInRole', limits.maxTimeInRole, resgrid.text('Command.MaxTimeShort', 'Max T'), resgrid.text('Command.MaxTimeTitle', 'Minutes before a resource shows rotation-due on the board')));
                limitsCell.append(limitsWrap);

                const requirementsCell = $('<td></td>');
                var unitTypeSelect = $('<select class="form-control assignment-unittypes-inline" multiple="multiple"></select>').attr({
                    name: 'assignmentUnitTypes_' + index,
                    'aria-label': resgrid.text('Command.RequiredUnitTypes', 'Required unit types')
                }).append($('#assignment-unittypes option').clone().removeAttr('data-select2-id')).val(unitTypeIds);
                var roleSelect = $('<select class="form-control assignment-personnelroles-inline" multiple="multiple"></select>').attr({
                    name: 'assignmentRoles_' + index,
                    'aria-label': resgrid.text('Command.RequiredPersonnelRoles', 'Required personnel roles')
                }).append($('#assignment-personnelroles option').clone().removeAttr('data-select2-id')).css('margin-top', '5px').val(roleIds);
                var enforceContainer = $('<div style="margin-top:5px;"></div>');
                enforceContainer.append($('<input type="hidden">').attr('name', 'assignmentLock_' + index).val('false'));
                var enforceLabel = $('<label style="font-weight:normal; margin:0;"></label>');
                enforceLabel.append($('<input type="checkbox" value="true">').attr('name', 'assignmentLock_' + index).prop('checked', forceRequirements === 'true'));
                enforceLabel.append(document.createTextNode(' ' + resgrid.text('Command.EnforceRequirements', 'Enforce requirements')));
                enforceContainer.append(enforceLabel);
                requirementsCell.append(unitTypeSelect).append(roleSelect).append(enforceContainer);

                var actionCell = $('<td style="text-align:center;"></td>');
                actionCell.append($('<a class="tip-top"><i class="fa fa-minus" style="color: red;"></i></a>').attr('data-original-title', resgrid.text('Command.RemoveLane', 'Remove this lane')).on('click', function () {
                    row.remove();
                }));

                row.append(nameCell).append(laneCell).append(descriptionCell).append(colorCell).append(limitsCell).append(requirementsCell).append(actionCell);
                $('#assignments tbody').first().append(row);
                unitTypeSelect.select2({ placeholder: resgrid.text('Command.AnyUnitType', 'Any unit type'), allowClear: true, width: '100%' });
                roleSelect.select2({ placeholder: resgrid.text('Command.AnyPersonnel', 'Any personnel'), allowClear: true, width: '100%' });
            }
            newcommand.addAssignment = addAssignment;
        })(newcommand = commands.newcommand || (commands.newcommand = {}));
    })(commands = resgrid.commands || (resgrid.commands = {}));
})(resgrid || (resgrid = {}));
