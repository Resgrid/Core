using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Public conditions page (lifeguard use case G1): department admins set up the board (on/off, title, level set, locations, staffing,
	/// weather alerts, embedding, link); members holding <see cref="PermissionTypes.UpdatePublicConditions"/> set each location's condition
	/// and publish notices; anyone with the link reads the page. Everything answers only while <see cref="FeatureFlagKeys.PublicConditions"/>
	/// is on for the department.
	/// </summary>
	public interface IPublicConditionsService
	{
		/// <summary>The feature flag is on for the department (cached evaluation; the staff screens and the public page check it).</summary>
		Task<bool> IsAvailableAsync(int departmentId);

		/// <summary>The staff screen: the board, its locations with their station names, active notices, recent changes and what the member may do.</summary>
		/// <exception cref="PublicConditionsException">404 when the feature is off; 403 when the member is not an active member.</exception>
		Task<PublicConditionsStaffView> GetStaffViewAsync(int departmentId, string userId);

		/// <exception cref="PublicConditionsException">403 unless a department admin; 400 for invalid input (code = resx key).</exception>
		Task<PublicConditionBoard> SaveBoardAsync(int departmentId, string userId, PublicConditionBoardInput input, CancellationToken cancellationToken = default);

		/// <summary>A new link token; the old link stops working at once (shared caches keep a page for a minute at most).</summary>
		Task<PublicConditionBoard> ReplaceLinkAsync(int departmentId, string userId, CancellationToken cancellationToken = default);

		/// <summary>Which station groups are on the page, their public names, order and visibility (department admins).</summary>
		Task SaveLocationsAsync(int departmentId, string userId, IReadOnlyList<PublicConditionLocationInput> locations, CancellationToken cancellationToken = default);

		/// <summary>Sets a location's level, hazards and note and logs the change.</summary>
		/// <exception cref="PublicConditionsException">403 without the permission (or outside the member's station when locked to group); 400 for an unknown level.</exception>
		Task<PublicConditionLocation> UpdateConditionAsync(int departmentId, string userId, int locationId, string level, IEnumerable<string> hazards, string note, CancellationToken cancellationToken = default);

		Task<PublicConditionNotice> PublishNoticeAsync(int departmentId, string userId, PublicConditionNoticeInput input, CancellationToken cancellationToken = default);

		Task RemoveNoticeAsync(int departmentId, string userId, int noticeId, CancellationToken cancellationToken = default);

		/// <summary>A location's condition log, newest first (members who may update that location, and department admins).</summary>
		Task<List<PublicConditionChangeView>> GetChangesAsync(int departmentId, string userId, int locationId, int take = 100);

		/// <summary>The anonymous page for a token, or null (unknown token, board off, feature off). Cached in-process for a few seconds.</summary>
		Task<PublicConditionsPage> GetPublicPageAsync(string token);

		/// <summary>The embed route's policy for a token (disabled when unknown, off or not embeddable).</summary>
		Task<PublicConditionsEmbedPolicy> GetEmbedPolicyAsync(string token);
	}

	public sealed class PublicConditionBoardInput
	{
		public bool IsEnabled { get; set; }
		public string Title { get; set; }
		public string Intro { get; set; }
		public string LevelSet { get; set; }
		public int StaffingWording { get; set; }
		public string StaffingUnitTypes { get; set; }
		public int StaffingMaxAgeHours { get; set; }
		public int WeatherAlertMode { get; set; }
		public string WeatherAlertEvents { get; set; }
		public bool EmbedEnabled { get; set; }
		public string EmbedOrigins { get; set; }
		public bool ShowMarineConditions { get; set; }
	}

	public sealed class PublicConditionLocationInput
	{
		public int DepartmentGroupId { get; set; }
		public bool Included { get; set; }
		public bool IsVisible { get; set; } = true;
		public string PublicName { get; set; }
		public int SortOrder { get; set; }
	}

	public sealed class PublicConditionNoticeInput
	{
		/// <summary>Null = the whole page.</summary>
		public int? LocationId { get; set; }
		public int Severity { get; set; }
		public string Title { get; set; }
		public string Body { get; set; }
		/// <summary>UTC; null = now.</summary>
		public DateTime? StartsOnUtc { get; set; }
		/// <summary>UTC; null = until removed.</summary>
		public DateTime? ExpiresOnUtc { get; set; }
	}

	public sealed class PublicConditionsStaffView
	{
		public Department Department { get; set; }
		/// <summary>Null until a department admin first saves the board.</summary>
		public PublicConditionBoard Board { get; set; }
		public List<PublicConditionStaffLocation> Locations { get; set; } = new List<PublicConditionStaffLocation>();
		/// <summary>Every station group, for the settings page.</summary>
		public List<DepartmentGroup> Stations { get; set; } = new List<DepartmentGroup>();
		/// <summary>The department's unit type names, for the staffing setting.</summary>
		public List<string> UnitTypes { get; set; } = new List<string>();
		public List<PublicConditionNoticeView> Notices { get; set; } = new List<PublicConditionNoticeView>();
		public bool CanConfigure { get; set; }
		/// <summary>The member may update at least one location and publish whole-page notices only when not locked to a station.</summary>
		public bool CanPublishPageNotices { get; set; }
		/// <summary>What the public sees now (null while the board is off or not set up).</summary>
		public PublicConditionsPage Preview { get; set; }
		/// <summary>Suggested settings for a board not set up yet (beach flags and coastal weather events for a lifeguard department).</summary>
		public PublicConditionBoardInput Defaults { get; set; }
	}

	public sealed class PublicConditionStaffLocation
	{
		public PublicConditionLocation Location { get; set; }
		public string StationName { get; set; }
		public string DisplayName { get; set; }
		public bool CanUpdate { get; set; }
		public string UpdatedByName { get; set; }
		public bool? Staffed { get; set; }
		public int StaffedPosts { get; set; }
		public int Posts { get; set; }
	}

	public sealed class PublicConditionNoticeView
	{
		public PublicConditionNotice Notice { get; set; }
		public string LocationName { get; set; }
		public string CreatedByName { get; set; }
		public bool CanRemove { get; set; }
		/// <summary>Starts later (scheduled), not yet on the page.</summary>
		public bool Scheduled { get; set; }
	}

	public sealed class PublicConditionChangeView
	{
		public PublicConditionChange Change { get; set; }
		public string ChangedByName { get; set; }
	}
}
