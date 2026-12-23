using Newtonsoft.Json.Linq;
using Resgrid.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Departments;
using Resgrid.Web.Areas.User.Models.Groups;
using Resgrid.Web.Helpers;
using Microsoft.AspNetCore.Authorization;
using Newtonsoft.Json;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class GroupsController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly ILimitsService _limitsService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IDeleteService _deleteService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IUserProfileService _userProfileService;
		private readonly IUnitsService _unitsService;
		private readonly IShiftsService _shiftsService;
		private readonly ITypeIconsService _typeIconsService;
		private readonly Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Icons.IconUpload> _iconLocalizer;

		public GroupsController(IDepartmentsService departmentsService, IUsersService usersService, IDepartmentGroupsService departmentGroupsService,
			Model.Services.IAuthorizationService authorizationService, ILimitsService limitsService, IGeoLocationProvider geoLocationProvider, IDeleteService deleteService,
			IEventAggregator eventAggregator, IUserProfileService userProfileService, IUnitsService unitsService, IShiftsService shiftsService,
			ITypeIconsService typeIconsService, Microsoft.Extensions.Localization.IStringLocalizer<Resgrid.Localization.Areas.User.Icons.IconUpload> iconLocalizer)
		{
			_typeIconsService = typeIconsService;
			_iconLocalizer = iconLocalizer;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_departmentGroupsService = departmentGroupsService;
			_authorizationService = authorizationService;
			_limitsService = limitsService;
			_geoLocationProvider = geoLocationProvider;
			_deleteService = deleteService;
			_eventAggregator = eventAggregator;
			_userProfileService = userProfileService;
			_unitsService = unitsService;
			_shiftsService = shiftsService;
		}
		#endregion Private Members and Constructors

		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_View)]
		public async Task<IActionResult> Index()
		{
			DepartmentGroupsModel model = new DepartmentGroupsModel();
			model.Users = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentUnlimitedAsync(DepartmentId);

			model.CanAddNewGroup = await _limitsService.CanDepartmentAddNewGroup(DepartmentId);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_Create)]
		public async Task<IActionResult> NewGroup()
		{
			NewGroupView model = new NewGroupView();
			model.Users = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentUnlimitedAsync(DepartmentId);


			List<DepartmentGroup> groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup { DepartmentGroupId = -1, Name = "None" });
			//groups.AddRange(model.Groups.Where(x => x.Type.HasValue && x.Type.Value == (int)DepartmentGroupTypes.Station));
			groups.AddRange(model.Groups.Where(x => x.ParentDepartmentGroupId.HasValue == false));

			model.StationGroups = new SelectList(groups, "DepartmentGroupId", "Name");
			model.DefaultStationIconUrl = (await GetStationIconsAsync()).DefaultUrl;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.GenericGroup_Create)]
		public async Task<IActionResult> NewGroup(NewGroupView model, IFormCollection collection, CancellationToken cancellationToken)
		{
			var isStation = model.NewGroup.Type.HasValue && model.NewGroup.Type.Value == (int)DepartmentGroupTypes.Station;

			// Only a station has a map icon; a file posted with an organizational group is ignored.
			var iconData = isStation ? await ReadIconUploadAsync(model.IconFile, cancellationToken) : null;

			model.Users = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);

			var groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup { DepartmentGroupId = -1, Name = "None" });
			groups.AddRange(model.Groups.Where(x => x.ParentDepartmentGroupId.HasValue == false));

			model.StationGroups = new SelectList(groups, "DepartmentGroupId", "Name");

			// Either group type can sit under a parent (e.g. stations under a service area),
			// but only a group of this department.
			if (model.NewGroup.ParentDepartmentGroupId.HasValue && model.NewGroup.ParentDepartmentGroupId.Value > 0
				&& !DepartmentGroupHierarchy.IsValidParent(model.Groups, 0, model.NewGroup.ParentDepartmentGroupId.Value))
				ModelState.AddModelError("NewGroup.ParentDepartmentGroupId", "The selected parent group is not valid.");

			var groupAdmins = new List<string>();
			var groupUsers = new List<string>();
			var allUsers = new List<string>();

			if (collection.ContainsKey("groupAdmins"))
				groupAdmins.AddRange(collection["groupAdmins"].ToString().Split(char.Parse(",")));

			if (collection.ContainsKey("groupUsers"))
				groupUsers.AddRange(collection["groupUsers"].ToString().Split(char.Parse(",")));

			groupAdmins = await KeepDepartmentMembersAsync(groupAdmins, null);
			groupUsers = await KeepDepartmentMembersAsync(groupUsers, null);

			allUsers.AddRange(groupAdmins);
			allUsers.AddRange(groupUsers);

			// Check for users appearing in both admin and member lists
			var duplicateUsers = groupAdmins.Intersect(groupUsers).ToList();
			foreach (var duplicateUser in duplicateUsers)
			{
				var profile = await _userProfileService.GetProfileByUserIdAsync(duplicateUser);
				ModelState.AddModelError("", string.Format("{0} cannot be both a Group Admin and a Group Member. Please add them to only one list.", profile.FullName.AsFirstNameLastName));
			}

			foreach (var groupUser in allUsers.Distinct())
			{
				if (await _departmentGroupsService.IsUserInAGroupAsync(groupUser, DepartmentId))
				{
					var profile = await _userProfileService.GetProfileByUserIdAsync(groupUser);

					ModelState.AddModelError("", string.Format("{0} is already in a group. Cannot add to another.", profile.FullName.AsFirstNameLastName));
				}
			}

			if (model.NewGroup.Type.HasValue && model.NewGroup.Type.Value == (int)DepartmentGroupTypes.Station)
			{
				if (String.IsNullOrWhiteSpace(model.What3Word))
				{
					if (String.IsNullOrEmpty(model.Latitude) && String.IsNullOrEmpty(model.Longitude))
					{
						if (String.IsNullOrEmpty(model.Address1))
							ModelState.AddModelError("Address1", string.Format("The Address field is required for station groups"));

						if (String.IsNullOrEmpty(model.City))
							ModelState.AddModelError("City", string.Format("The City field is required for station groups"));

						if (String.IsNullOrEmpty(model.Country))
							ModelState.AddModelError("Country", string.Format("The Country field is required for station groups"));

						if (String.IsNullOrEmpty(model.PostalCode))
							ModelState.AddModelError("PostalCode", string.Format("The Postal Code field is required for station groups"));

						if (String.IsNullOrEmpty(model.State))
							ModelState.AddModelError("State", string.Format("The State field is required for station groups"));
					}
				}
				else
				{
					var result = await _geoLocationProvider.GetCoordinatesFromW3W(model.What3Word);

					if (result == null)
						ModelState.AddModelError("What3Word", string.Format("The What3Words address entered was incorrect."));
					else
					{
						model.Latitude = result.Latitude.ToString();
						model.Longitude = result.Longitude.ToString();
					}

				}

			}

			if (ModelState.IsValid)
			{
				// A new group is always a new row: a posted id would make the save update another row by key.
				model.NewGroup.DepartmentGroupId = 0;
				model.NewGroup.DepartmentId = DepartmentId;
				var users = new List<DepartmentGroupMember>();

				foreach (var user in allUsers)
				{
					if (users.All(x => x.UserId != user))
					{
						var dgm = new DepartmentGroupMember();
						dgm.DepartmentId = DepartmentId;
						dgm.UserId = user;

						if (groupAdmins.Contains(user))
							dgm.IsAdmin = true;

						users.Add(dgm);
					}
				}

				if (model.NewGroup.Type.HasValue && model.NewGroup.Type.Value == (int)DepartmentGroupTypes.Station)
				{
					if (String.IsNullOrEmpty(model.Latitude) && String.IsNullOrEmpty(model.Longitude))
					{
						model.NewGroup.Address = new Address();
						model.NewGroup.Address.Address1 = model.Address1;
						model.NewGroup.Address.City = model.City;
						model.NewGroup.Address.Country = model.Country;
						model.NewGroup.Address.PostalCode = model.PostalCode;
						model.NewGroup.Address.State = model.State;
					}
					else
					{
						model.NewGroup.Address = null;
						model.NewGroup.Latitude = StringHelpers.SanitizeCoordinatesString(model.Latitude);
						model.NewGroup.Longitude = StringHelpers.SanitizeCoordinatesString(model.Longitude);
					}

					if (!String.IsNullOrWhiteSpace(model.What3Word))
						model.NewGroup.What3Words = model.What3Word;
				}
				else
				{
					model.NewGroup.Address = null;
				}

				if (model.NewGroup.ParentDepartmentGroupId <= 0)
					model.NewGroup.ParentDepartmentGroupId = null;

				if (!String.IsNullOrWhiteSpace(model.PrinterApiKey) && int.TryParse(model.PrinterId, out var printerId))
				{
					var printer = new DepartmentGroupPrinter();
					printer.PrinterId = printerId;
					printer.PrinterName = model.PrinterName;
					printer.ApiKey = PrinterKeyProtection.Protect(model.PrinterApiKey);

					model.NewGroup.DispatchToPrinter = true;
					model.NewGroup.PrinterData = JsonConvert.SerializeObject(printer);
				}

				model.NewGroup.Members = users;
				model.NewGroup.DispatchEmail = RandomGenerator.GenerateRandomString(6, 6, false, true, false, true, true, false, null);
				model.NewGroup.MessageEmail = RandomGenerator.GenerateRandomString(6, 6, false, true, false, true, true, false, null);

				if (!String.IsNullOrWhiteSpace(model.NewGroup.Latitude))
					model.NewGroup.Latitude = StringHelpers.SanitizeCoordinatesString(model.NewGroup.Latitude.Replace(" ", ""));

				if (!String.IsNullOrWhiteSpace(model.NewGroup.Longitude))
					model.NewGroup.Longitude = StringHelpers.SanitizeCoordinatesString(model.NewGroup.Longitude.Replace(" ", ""));

				var savedGroup = await _departmentGroupsService.SaveAsync(model.NewGroup, cancellationToken);

				// After the save, which gives the station its id; the icon is kept in TypeIcons, never on the group row.
				var savedGroupId = savedGroup?.DepartmentGroupId ?? model.NewGroup.DepartmentGroupId;
				if (iconData != null && savedGroupId > 0)
					await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.Station, savedGroupId, UserId, iconData, cancellationToken);

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.GroupAdded;
				auditEvent.After = AuditJson(model.NewGroup);
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				return RedirectToAction("Index", "Groups", new { Area = "User" });
			}

			model.DefaultStationIconUrl = (await GetStationIconsAsync()).DefaultUrl;

			return View("NewGroup", model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_Delete)]
		public async Task<IActionResult> DeleteGroup(int departmentGroupId)
		{
			DeleteGroupView model = new DeleteGroupView();
			model.Group = await _departmentGroupsService.GetGroupByIdAsync(departmentGroupId, true);

			if (model.Group == null || model.Group.DepartmentId != DepartmentId || !await _authorizationService.CanUserEditDepartmentGroupAsync(UserId, departmentGroupId))
				return Unauthorized();

			var users = _departmentGroupsService.GetAllUsersForGroup(departmentGroupId);
			var childGroups = await _departmentGroupsService.GetAllChildDepartmentGroupsAsync(departmentGroupId);
			var units = await _unitsService.GetAllUnitsForGroupAsync(departmentGroupId);
			var shifts = await _shiftsService.GetShiftGroupsByGroupIdAsync(departmentGroupId);

			if (users != null)
				model.UserCount = users.Count;
			else
				model.UserCount = 0;

			if (childGroups != null)
				model.ChildGroupCount = childGroups.Count;
			else
				model.ChildGroupCount = 0;

			if (units != null)
				model.UnitsCount = units.Count;
			else
				model.UnitsCount = 0;

			if (shifts != null)
				model.ShiftsCount = shifts.Count;
			else
				model.ShiftsCount = 0;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.GenericGroup_Delete)]
		public async Task<IActionResult> DeleteGroup(DeleteGroupView model, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditDepartmentGroupAsync(UserId, model.Group.DepartmentGroupId))
				return Unauthorized();

			var group = await _departmentGroupsService.GetGroupByIdAsync(model.Group.DepartmentGroupId, true);

			if (group == null)
				return RedirectToAction("Index", "Groups", new { Area = "User" });

			if (group.DepartmentId != DepartmentId)
				return Unauthorized();

			var users = _departmentGroupsService.GetAllUsersForGroup(model.Group.DepartmentGroupId);
			var childGroups = await _departmentGroupsService.GetAllChildDepartmentGroupsAsync(model.Group.DepartmentGroupId);
			var units = await _unitsService.GetAllUnitsForGroupAsync(model.Group.DepartmentGroupId);
			var shifts = await _shiftsService.GetShiftGroupsByGroupIdAsync(model.Group.DepartmentGroupId);

			if (childGroups.Count > 0 || users.Count > 0 || units.Count > 0 || shifts.Count > 0)
			{
				model.Group = group;

				if (users != null)
					model.UserCount = users.Count;
				else
					model.UserCount = 0;

				if (childGroups != null)
					model.ChildGroupCount = childGroups.Count;
				else
					model.ChildGroupCount = 0;

				if (units != null)
					model.UnitsCount = units.Count;
				else
					model.UnitsCount = 0;

				if (shifts != null)
					model.ShiftsCount = shifts.Count;
				else
					model.ShiftsCount = 0;

				model.Message = string.Format("Cannot delete the {0} group because it is the parent to other groups, has users or units in it or has shifts assigned to it.", model.Group.Name);

				return View(model);
			}

			var department = await _departmentsService.GetDepartmentByIdAsync(group.DepartmentId);

			if (department.IsUserAnAdmin(UserId) || group.IsUserGroupAdmin(UserId))
			{
				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.Type = AuditLogTypes.GroupRemoved;
				auditEvent.Before = AuditJson(group);
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				try { await _deleteService.DeleteGroupAsync(group.DepartmentGroupId, DepartmentId, UserId, cancellationToken); }
				catch (Resgrid.Model.Inventories.InventoryException ex) when (ex.Code == "HolderHistoryRetained")
				{ model.Group = group; model.Message = "This group is referenced by inventory history and must be retained."; return View(model); }
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);
			}

			return RedirectToAction("Index", "Groups", new { Area = "User" });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_Update)]
		public async Task<IActionResult> EditGroup(int departmentGroupId)
		{
			if (!await _authorizationService.CanUserEditDepartmentGroupAsync(UserId, departmentGroupId))
				return Unauthorized();

			EditGroupView model = new EditGroupView();
			model.Users = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			model.EditGroup = await _departmentGroupsService.GetGroupByIdAsync(departmentGroupId);
			model.InternalDispatchEmail = $"{model.EditGroup.DispatchEmail}@{Config.InboundEmailConfig.GroupsDomain}";
			model.Latitude = StringHelpers.SanitizeCoordinatesString(model.EditGroup.Latitude);
			model.Longitude = StringHelpers.SanitizeCoordinatesString(model.EditGroup.Longitude);
			model.What3Word = model.EditGroup.What3Words;

			List<DepartmentGroup> groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup { DepartmentGroupId = -1, Name = "None" });
			groups.AddRange(model.Groups.Where(x => x.ParentDepartmentGroupId.HasValue == false && x.DepartmentGroupId != departmentGroupId));
			model.StationGroups = new SelectList(groups, "DepartmentGroupId", "Name");

			if (model.EditGroup.Address != null && model.EditGroup.Type.HasValue && model.EditGroup.Type.Value == (int)DepartmentGroupTypes.Station)
			{
				model.Address1 = model.EditGroup.Address.Address1;
				model.City = model.EditGroup.Address.City;
				model.Country = model.EditGroup.Address.Country;
				model.PostalCode = model.EditGroup.Address.PostalCode;
				model.State = model.EditGroup.Address.State;
			}

			if (!String.IsNullOrWhiteSpace(model.EditGroup.PrinterData))
			{
				var printer = JsonConvert.DeserializeObject<DepartmentGroupPrinter>(model.EditGroup.PrinterData);

				model.PrinterId = printer.PrinterId.ToString();
				model.PrinterName = printer.PrinterName;
			}

			await SetStationIconsAsync(model, model.EditGroup);

			return View(model);
		}

		/// <summary>The group for an audit entry, without the stored printer key: audit entries are shown and exported.</summary>
		private static string AuditJson(DepartmentGroup group)
		{
			var json = JObject.Parse(group.CloneJsonToString());
			if (!String.IsNullOrWhiteSpace(group.PrinterData))
			{
				var printer = JsonConvert.DeserializeObject<DepartmentGroupPrinter>(group.PrinterData);
				json[nameof(DepartmentGroup.PrinterData)] = JsonConvert.SerializeObject(new { printer?.PrinterId, printer?.PrinterName });
			}

			return json.ToString(Formatting.None);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.GenericGroup_Update)]
		public async Task<IActionResult> EditGroup(EditGroupView model, IFormCollection collection, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserEditDepartmentGroupAsync(UserId, model.EditGroup.DepartmentGroupId))
				return Unauthorized();

			model.Users = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId);
			model.Groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);

			List<DepartmentGroup> groups = new List<DepartmentGroup>();
			groups.Add(new DepartmentGroup { DepartmentGroupId = -1, Name = "None" });
			groups.AddRange(model.Groups.Where(x => x.ParentDepartmentGroupId.HasValue == false && x.DepartmentGroupId != model.EditGroup.DepartmentGroupId));
			model.StationGroups = new SelectList(groups, "DepartmentGroupId", "Name");

			// Not itself, not one of its own descendants (a cycle), and only a group of this department.
			if (model.EditGroup.ParentDepartmentGroupId.HasValue && model.EditGroup.ParentDepartmentGroupId.Value > 0
				&& !DepartmentGroupHierarchy.IsValidParent(model.Groups, model.EditGroup.DepartmentGroupId, model.EditGroup.ParentDepartmentGroupId.Value))
				ModelState.AddModelError("EditGroup.ParentDepartmentGroupId", "The selected parent group is not valid.");

			var group = await _departmentGroupsService.GetGroupByIdAsync(model.EditGroup.DepartmentGroupId);

			// The stored type decides, not the posted hidden field: only a station has a map icon.
			var isStation = group.Type.HasValue && group.Type.Value == (int)DepartmentGroupTypes.Station;
			var iconData = isStation ? await ReadIconUploadAsync(model.IconFile, cancellationToken) : null;

			if (String.IsNullOrWhiteSpace(group.DispatchEmail))
				group.DispatchEmail = RandomGenerator.GenerateRandomString(6, 6, false, true, false, true, true, false, null);

			if (String.IsNullOrWhiteSpace(group.MessageEmail))
				group.MessageEmail = RandomGenerator.GenerateRandomString(6, 6, false, true, false, true, true, false, null);

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Type = AuditLogTypes.GroupChanged;
			auditEvent.Before = AuditJson(group);
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";

			group.Name = model.EditGroup.Name;

			var groupAdmins = new List<string>();
			var groupUsers = new List<string>();
			var allUsers = new List<string>();

			if (collection.ContainsKey("groupAdmins"))
				groupAdmins.AddRange(collection["groupAdmins"].ToString().Split(char.Parse(",")));

			if (collection.ContainsKey("groupUsers"))
				groupUsers.AddRange(collection["groupUsers"].ToString().Split(char.Parse(",")));

			groupAdmins = await KeepDepartmentMembersAsync(groupAdmins, group.Members);
			groupUsers = await KeepDepartmentMembersAsync(groupUsers, group.Members);

			allUsers.AddRange(groupAdmins);
			allUsers.AddRange(groupUsers);

			// Check for users appearing in both admin and member lists
			var duplicateUsers = groupAdmins.Intersect(groupUsers).ToList();
			foreach (var duplicateUser in duplicateUsers)
			{
				var profile = await _userProfileService.GetProfileByUserIdAsync(duplicateUser);
				ModelState.AddModelError("", string.Format("{0} cannot be both a Group Admin and a Group Member. Please add them to only one list.", profile.FullName.AsFirstNameLastName));
			}

			// Check newly added users are not in a *different* group � exclude the group being edited
			foreach (var groupUser in allUsers.Distinct())
			{
				if (await _departmentGroupsService.IsUserInAGroupAsync(groupUser, model.EditGroup.DepartmentGroupId, DepartmentId))
				{
					var profile = await _userProfileService.GetProfileByUserIdAsync(groupUser);
					ModelState.AddModelError("", string.Format("{0} is already in another group. Cannot add to this group.", profile.FullName.AsFirstNameLastName));
				}
			}

			if (model.EditGroup.Type.HasValue && model.EditGroup.Type.Value == (int)DepartmentGroupTypes.Station)
			{
				if (String.IsNullOrWhiteSpace(model.What3Word))
				{
					if (String.IsNullOrEmpty(model.Latitude) && String.IsNullOrEmpty(model.Longitude))
					{
						if (String.IsNullOrEmpty(model.Address1))
							ModelState.AddModelError("Address1", string.Format("The Address field is required for station groups"));

						if (String.IsNullOrEmpty(model.City))
							ModelState.AddModelError("City", string.Format("The City field is required for station groups"));

						if (String.IsNullOrEmpty(model.Country))
							ModelState.AddModelError("Country", string.Format("The Country field is required for station groups"));

						if (String.IsNullOrEmpty(model.PostalCode))
							ModelState.AddModelError("PostalCode", string.Format("The Postal Code field is required for station groups"));

						if (String.IsNullOrEmpty(model.State))
							ModelState.AddModelError("State", string.Format("The State field is required for station groups"));
					}
				}
				else
				{
					var result = await _geoLocationProvider.GetCoordinatesFromW3W(model.What3Word);

					if (result == null)
						ModelState.AddModelError("What3Word", string.Format("The What3Words address entered was incorrect."));
					else
					{
						model.Latitude = result.Latitude.ToString();
						model.Longitude = result.Longitude.ToString();
					}

				}
			}

			if (ModelState.IsValid)
			{
				model.EditGroup.DepartmentId = DepartmentId;

				// Build desired member list from submitted values � UpdateAsync handles insert/delete/update against the DB
				var desiredMembers = allUsers.Distinct().Select(user => new DepartmentGroupMember
				{
					DepartmentId = DepartmentId,
					UserId = user,
					IsAdmin = groupAdmins.Contains(user)
				}).ToList();

				group.Members = desiredMembers;

				if (model.EditGroup.Type.HasValue && model.EditGroup.Type.Value == (int)DepartmentGroupTypes.Station)
				{
					if (group.Address == null)
						group.Address = new Address();

					if (String.IsNullOrEmpty(model.Latitude) && String.IsNullOrEmpty(model.Longitude))
					{
						group.Address.Address1 = model.Address1;
						group.Address.City = model.City;
						group.Address.Country = model.Country;
						group.Address.PostalCode = model.PostalCode;
						group.Address.State = model.State;
					}
					else
					{
						group.Address = null;
						group.Latitude = StringHelpers.SanitizeCoordinatesString(model.Latitude);
						group.Longitude = StringHelpers.SanitizeCoordinatesString(model.Longitude);
					}

					if (!String.IsNullOrWhiteSpace(model.What3Word))
						group.What3Words = model.What3Word;
				}
				else
				{
					group.Address = null;
				}

				if (model.EditGroup.ParentDepartmentGroupId <= 0)
					group.ParentDepartmentGroupId = null;
				else
					group.ParentDepartmentGroupId = model.EditGroup.ParentDepartmentGroupId;

				if (!String.IsNullOrWhiteSpace(model.PrinterApiKey) && int.TryParse(model.PrinterId, out var printerId))
				{
					var printer = new DepartmentGroupPrinter();
					printer.PrinterId = printerId;
					printer.PrinterName = model.PrinterName;
					printer.ApiKey = PrinterKeyProtection.Protect(model.PrinterApiKey);

					group.PrinterData = JsonConvert.SerializeObject(printer);
				}
				group.DispatchToPrinter = model.EditGroup.DispatchToPrinter;

				if (!String.IsNullOrWhiteSpace(group.Latitude))
					group.Latitude = StringHelpers.SanitizeCoordinatesString(group.Latitude.Replace(" ", ""));

				if (!String.IsNullOrWhiteSpace(group.Longitude))
					group.Longitude = StringHelpers.SanitizeCoordinatesString(group.Longitude.Replace(" ", ""));

				await _departmentGroupsService.UpdateAsync(group, cancellationToken);

				// The icon lives in TypeIcons, not on the group row, so the group save above cannot touch it.
				if (isStation && iconData != null)
					await _typeIconsService.UploadIconAsync(DepartmentId, TypeIconKinds.Station, group.DepartmentGroupId, UserId, iconData, cancellationToken);
				else if (isStation && model.RemoveCustomIcon)
					await _typeIconsService.RemoveIconAsync(DepartmentId, TypeIconKinds.Station, group.DepartmentGroupId, cancellationToken);

				auditEvent.After = AuditJson(group);
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				return RedirectToAction("Index", "Groups", new { Area = "User" });
			}

			model.EditGroup = group;
			await SetStationIconsAsync(model, group);

			return View(model);
		}

		/// <summary>
		/// The department's station icons: each station's own (by group id) and what a station without one shows, as web URLs
		/// (the department's station icon, else the bundled Station.png).
		/// </summary>
		private async Task<(Dictionary<int, string> OwnUrls, string DefaultUrl)> GetStationIconsAsync()
		{
			var stationIcons = await _typeIconsService.GetStationIconsAsync(DepartmentId) ?? new List<TypeIconVariant>();
			var resolver = new MapIconResolver(DepartmentId, null, null, null, null, null, null, stationIcons: stationIcons);

			var departmentKey = resolver.DepartmentStationIconKey;
			var own = stationIcons
				.Where(x => x != null && x.TypeId != TypeIcons.DepartmentStationTypeId && resolver.StationIconKey(x.TypeId) != null)
				.Select(x => x.TypeId).Distinct()
				.ToDictionary(id => id, id => TypeIcons.WebIconUrl(resolver.StationIconKey(id)));

			return (own, departmentKey != null ? TypeIcons.WebIconUrl(departmentKey) : $"/images/Mapping/{TypeIcons.StationImage}.png");
		}

		private async Task SetStationIconsAsync(EditGroupView model, DepartmentGroup group)
		{
			if (group == null || !group.Type.HasValue || group.Type.Value != (int)DepartmentGroupTypes.Station)
				return;

			var icons = await GetStationIconsAsync();
			model.StationIconUrl = icons.OwnUrls.TryGetValue(group.DepartmentGroupId, out var url) ? url : null;
			model.DefaultStationIconUrl = icons.DefaultUrl;
		}

		/// <summary>
		/// The posted station icon's bytes, or null when none was posted. A file that cannot be an icon adds a model error on
		/// IconFile and returns null, so nothing is saved.
		/// </summary>
		private Task<byte[]> ReadIconUploadAsync(IFormFile iconFile, CancellationToken cancellationToken) =>
			TypeIconUploads.ReadAsync(iconFile, _typeIconsService, ModelState, _iconLocalizer, cancellationToken);

		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_Update)]
		public async Task<IActionResult> Geofence(int departmentGroupId)
		{
			var model = new GeofenceView();
			model.Group = await _departmentGroupsService.GetGroupByIdAsync(departmentGroupId, true);

			if (model.Group == null)
				return Unauthorized();

			if (model.Group.DepartmentId != DepartmentId)
				return Unauthorized();

			// The save already required this; the editor itself did not.
			if (!await _authorizationService.CanUserEditDepartmentGroupAsync(UserId, departmentGroupId))
				return Unauthorized();

			// Re-serialized from the parsed polygon, never echoed raw: the stored text is written into a
			// script block, and ParseGeofence tolerates extra keys that could carry markup.
			model.GeofenceJson = SerializeGeofence(GeoMath.ParseGeofence(model.Group.Geofence));

			model.Coordinates = await _departmentGroupsService.GetMapCenterCoordinatesForGroupAsync(departmentGroupId)
				?? new Coordinates { Latitude = 39.8283, Longitude = -98.5795 };

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.GenericGroup_Update)]
		public async Task<IActionResult> SaveGeofence([FromBody]SaveGeofenceModel model, CancellationToken cancellationToken)
		{
			// Not an [ApiController]; a body that fails to bind leaves model null instead of auto-400ing
			if (model == null)
				return new StatusCodeResult((int)HttpStatusCode.BadRequest);

			var group = await _departmentGroupsService.GetGroupByIdAsync(model.DepartmentGroupId);

			if (group == null)
				return new StatusCodeResult((int)HttpStatusCode.BadRequest);

			if (group.DepartmentId != DepartmentId)
				return Unauthorized();

			if (!await _authorizationService.CanUserEditDepartmentGroupAsync(UserId, model.DepartmentGroupId))
				return Unauthorized();

			// An empty fence clears the boundary; anything else must parse as a
			// polygon (>= 3 vertices) or downstream dispatch containment silently skips it.
			var polygon = string.IsNullOrWhiteSpace(model.GeoFence) ? null : GeoMath.ParseGeofence(model.GeoFence);
			if (!string.IsNullOrWhiteSpace(model.GeoFence) && polygon == null)
			{
				model.Success = false;
				model.Message = "The geofence is not a valid polygon. Draw an area with at least three points and try again.";

				return Json(model);
			}

			// Both Station (response area) and Organizational (service area) groups can own a boundary.
			// Stored in canonical form so nothing but coordinates is ever persisted.
			group.GeofenceColor = !string.IsNullOrWhiteSpace(model.Color) && HexColorPattern.IsMatch(model.Color) ? model.Color : null;
			group.Geofence = polygon == null ? null : SerializeGeofence(polygon);

			await _departmentGroupsService.SaveAsync(group, cancellationToken);
			model.Success = true;
			model.Message = "The group boundary has been saved.";

			return Json(model);
		}

		/// <summary>
		/// Only people who belong to this department can be put in one of its groups, so a posted id that is not a current member
		/// (removed, disabled, or another department's user) is dropped. The pickers only ever offer current members; a disabled
		/// member already in the group being edited keeps their place rather than being dropped by an unrelated edit.
		/// </summary>
		private async Task<List<string>> KeepDepartmentMembersAsync(IEnumerable<string> userIds, ICollection<DepartmentGroupMember> currentGroupMembers)
		{
			var kept = new List<string>();

			foreach (var userId in userIds.Where(x => !String.IsNullOrWhiteSpace(x)).Distinct())
			{
				var member = await _departmentsService.GetDepartmentMemberAsync(userId, DepartmentId);

				if (member == null || member.DepartmentId != DepartmentId || member.IsDeleted)
					continue;

				if (member.IsDisabled.GetValueOrDefault() && (currentGroupMembers == null || currentGroupMembers.All(x => !String.Equals(x.UserId, userId, StringComparison.OrdinalIgnoreCase))))
					continue;

				kept.Add(userId);
			}

			return kept;
		}

		private static readonly System.Text.RegularExpressions.Regex HexColorPattern =
			new System.Text.RegularExpressions.Regex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$");

		private static string SerializeGeofence(List<GeoMath.GeoPoint> polygon)
		{
			if (polygon == null)
				return "[]";

			return JsonConvert.SerializeObject(polygon.Select(p => new { lat = p.Latitude, lng = p.Longitude }));
		}


		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_View)]

		public async Task<IActionResult> GetMembersForGroup(int groupId, bool includeAdmins = true, bool includeNormal = true)
		{
			var ownerGroup = await _departmentGroupsService.GetGroupByIdAsync(groupId);

			if (ownerGroup == null || ownerGroup.DepartmentId != DepartmentId)
				return Unauthorized();

			var groupsJson = new List<GroupMemberJson>();
			var groups = await _departmentGroupsService.GetAllMembersForGroupAsync(groupId);

			foreach (var group in groups)
			{
				var isAdmin = group.IsAdmin.GetValueOrDefault();

				if ((isAdmin && includeAdmins) || (!isAdmin && includeNormal))
				{
					var groupJson = new GroupMemberJson();
					groupJson.GroupMemberId = group.DepartmentGroupMemberId;
					groupJson.DepartmentGroupId = group.DepartmentGroupId;
					groupJson.UserId = group.UserId;
					groupJson.IsAdmin = isAdmin;
					groupJson.Name = await UserHelper.GetFullNameForUser(group.UserId);

					groupsJson.Add(groupJson);
				}
			}

			return Json(groupsJson);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_View)]
		public async Task<IActionResult> GetAllGroups()
		{
			var stations = new List<StationJson>();

			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);

			foreach (var group in groups)
			{
				var station = new StationJson();
				station.GroupId = group.DepartmentGroupId;
				station.Name = group.Name;

				stations.Add(station);
			}

			return Json(stations);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.GenericGroup_View)]

		public async Task<IActionResult> GetGroupsForCallGrid()
		{
			List<StationJson> groupsJson = new List<StationJson>();
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);

			foreach (var group in groups)
			{
				StationJson groupJson = new StationJson();
				groupJson.GroupId = group.DepartmentGroupId;
				groupJson.Name = group.Name;

				if (group.Members != null)
					groupJson.Count = group.Members.Count;
				else
					groupJson.Count = 0;

				groupsJson.Add(groupJson);
			}

			return Json(groupsJson);
		}
	}
}
