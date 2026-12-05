using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.PublicConditions;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Public Conditions (lifeguard use case G1). Index: every member sees the board as staff; members holding Update Public Conditions set a
	/// location's level, hazards and note and publish notices (a group admin, by default, for their own station). Settings: department admins
	/// turn the public page on, choose its locations, level set, staffing and weather alerts, allow embedding and replace the link. Everything is
	/// a 404 while the Public.Conditions flag is off for the department.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Department_View)]
	public class PublicConditionsController : SecureBaseController
	{
		private const string MessageKey = "PublicConditionsMessage";
		private const string ErrorKey = "PublicConditionsError";

		private readonly IPublicConditionsService _conditions;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.PublicConditions.PublicConditions> _text;

		public PublicConditionsController(IPublicConditionsService conditions, IDepartmentsService departments,
			IStringLocalizer<Resgrid.Localization.Areas.User.PublicConditions.PublicConditions> text)
		{
			_conditions = conditions;
			_departments = departments;
			_text = text;
		}

		private static string BaseUrl => (Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/');

		public static string PublicUrlFor(PublicConditionBoard board) => board == null ? null : BaseUrl + "/public/conditions/" + board.Token;

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			PublicConditionsStaffView staff;
			try
			{
				staff = await _conditions.GetStaffViewAsync(DepartmentId, UserId);
			}
			catch (PublicConditionsException ex)
			{
				return Refuse(ex);
			}

			var department = staff.Department ?? await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			return View(new PublicConditionsIndexView
			{
				Staff = staff,
				PublicUrl = staff.Board != null && staff.Board.IsEnabled ? PublicUrlFor(staff.Board) : null,
				Message = TempData?[MessageKey] as string,
				Error = TempData?[ErrorKey] as string,
				LocalNow = DateTime.UtcNow.TimeConverter(department ?? new Department())
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> UpdateCondition(int locationId, string level, string[] hazards, string note, CancellationToken cancellationToken = default)
		{
			return await RunAsync(async () =>
			{
				await _conditions.UpdateConditionAsync(DepartmentId, UserId, locationId, level, hazards ?? Array.Empty<string>(), note, cancellationToken);
				return "ConditionSaved";
			}, "Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> PublishNotice(int? locationId, int severity, string title, string body, DateTime? startsOn, DateTime? expiresOn,
			CancellationToken cancellationToken = default)
		{
			return await RunAsync(async () =>
			{
				// A start or expiry that did not parse binds as null, and the notice would then start now or never expire. A blank one is valid.
				// With the module off the answer is the 404 every action gives then, not an input error.
				if (!ModelState.IsValid)
				{
					if (!await _conditions.IsAvailableAsync(DepartmentId))
						throw new PublicConditionsException(404, "NotAvailable");
					throw new PublicConditionsException(400, "InvalidInput");
				}

				// The form's times are department-local wall-clock times.
				var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false) ?? new Department();
				await _conditions.PublishNoticeAsync(DepartmentId, UserId, new PublicConditionNoticeInput
				{
					LocationId = locationId > 0 ? locationId : null,
					Severity = severity,
					Title = title,
					Body = body,
					StartsOnUtc = startsOn.HasValue ? DateTime.SpecifyKind(startsOn.Value, DateTimeKind.Unspecified).DepartmentLocalToUtc(department) : (DateTime?)null,
					ExpiresOnUtc = expiresOn.HasValue ? DateTime.SpecifyKind(expiresOn.Value, DateTimeKind.Unspecified).DepartmentLocalToUtc(department) : (DateTime?)null
				}, cancellationToken);
				return "NoticePublished";
			}, "Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RemoveNotice(int id, CancellationToken cancellationToken = default)
		{
			return await RunAsync(async () =>
			{
				await _conditions.RemoveNoticeAsync(DepartmentId, UserId, id, cancellationToken);
				return "NoticeRemoved";
			}, "Index");
		}

		[HttpGet]
		public async Task<IActionResult> History(int id)
		{
			try
			{
				var staff = await _conditions.GetStaffViewAsync(DepartmentId, UserId);
				var location = staff.Locations.FirstOrDefault(l => l.Location.PublicConditionLocationId == id);
				if (location == null)
					return NotFound();
				return View(new PublicConditionsHistoryView
				{
					LocationName = location.DisplayName,
					LevelSet = staff.Board?.LevelSet,
					Department = staff.Department,
					Changes = await _conditions.GetChangesAsync(DepartmentId, UserId, id)
				});
			}
			catch (PublicConditionsException ex)
			{
				return Refuse(ex);
			}
		}

		[HttpGet]
		public async Task<IActionResult> Settings()
		{
			PublicConditionsStaffView staff;
			try
			{
				staff = await _conditions.GetStaffViewAsync(DepartmentId, UserId);
			}
			catch (PublicConditionsException ex)
			{
				return Refuse(ex);
			}
			if (!staff.CanConfigure)
				return Forbid();

			var board = staff.Board;
			var input = board == null ? staff.Defaults ?? new PublicConditionBoardInput() : new PublicConditionBoardInput
			{
				IsEnabled = board.IsEnabled,
				Title = board.Title,
				Intro = board.Intro,
				LevelSet = board.LevelSet,
				StaffingWording = board.StaffingWording,
				StaffingUnitTypes = board.StaffingUnitTypes,
				StaffingMaxAgeHours = board.StaffingMaxAgeHours,
				WeatherAlertMode = board.WeatherAlertMode,
				WeatherAlertEvents = board.WeatherAlertEvents,
				EmbedEnabled = board.EmbedEnabled,
				EmbedOrigins = board.EmbedOrigins,
				ShowMarineConditions = board.ShowMarineConditions
			};
			if (input.StaffingMaxAgeHours <= 0)
				input.StaffingMaxAgeHours = PublicConditionBoard.DefaultStaffingMaxAgeHours;

			var included = staff.Locations.ToDictionary(l => l.Location.DepartmentGroupId);
			var rows = staff.Stations.Select(s =>
			{
				var on = included.TryGetValue(s.DepartmentGroupId, out var location) && location.Location.IsVisible;
				return new PublicConditionsLocationRow
				{
					DepartmentGroupId = s.DepartmentGroupId,
					StationName = s.Name,
					Included = on,
					PublicName = location?.Location.PublicName,
					SortOrder = location?.Location.SortOrder ?? 0
				};
			}).OrderByDescending(r => r.Included).ThenBy(r => r.Included ? r.SortOrder : 0).ThenBy(r => r.StationName, StringComparer.CurrentCultureIgnoreCase).ToList();

			var url = PublicUrlFor(board);
			return View(new PublicConditionsSettingsView
			{
				Staff = staff,
				Input = input,
				Rows = rows,
				PublicUrl = url,
				EmbedUrl = url == null ? null : url + "/embed",
				FeedUrl = url == null ? null : url + "/feed.json",
				Message = TempData?[MessageKey] as string,
				Error = TempData?[ErrorKey] as string
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Settings(PublicConditionBoardInput input, CancellationToken cancellationToken = default)
		{
			return await RunAsync(async () =>
			{
				await _conditions.SaveBoardAsync(DepartmentId, UserId, input, cancellationToken);
				return "SettingsSaved";
			}, "Settings");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Locations(List<PublicConditionsLocationRow> rows, CancellationToken cancellationToken = default)
		{
			return await RunAsync(async () =>
			{
				var inputs = (rows ?? new List<PublicConditionsLocationRow>()).Select(r => new PublicConditionLocationInput
				{
					DepartmentGroupId = r.DepartmentGroupId, Included = r.Included, IsVisible = true, PublicName = r.PublicName, SortOrder = r.SortOrder
				}).ToList();
				await _conditions.SaveLocationsAsync(DepartmentId, UserId, inputs, cancellationToken);
				return "LocationsSaved";
			}, "Settings");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ReplaceLink(CancellationToken cancellationToken = default)
		{
			return await RunAsync(async () =>
			{
				await _conditions.ReplaceLinkAsync(DepartmentId, UserId, cancellationToken);
				return "LinkReplaced";
			}, "Settings");
		}

		/// <summary>Runs a change, reports its outcome on the next page and redirects (404 when the feature is off).</summary>
		private async Task<IActionResult> RunAsync(Func<Task<string>> change, string redirectTo)
		{
			try
			{
				Say(_text[await change()].Value);
			}
			catch (PublicConditionsException ex)
			{
				if (ex.Status == 404 && ex.Code == "NotAvailable")
					return NotFound();
				Fail(_text[ex.Code].Value);
			}
			return RedirectToAction(redirectTo);
		}

		private IActionResult Refuse(PublicConditionsException ex) => ex.Status == 403 ? Forbid() : NotFound();

		private void Say(string message) { if (TempData != null) TempData[MessageKey] = message; }

		private void Fail(string message) { if (TempData != null) TempData[ErrorKey] = message; }
	}
}
