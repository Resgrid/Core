using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Resgrid.Model.ShiftSharing
{
	/// <summary>What a roster share token opens. Persisted in <see cref="RosterShareToken.Kind"/>; never renumber.</summary>
	public enum RosterShareKinds
	{
		/// <summary>A member's own shift calendar feed (iCal, VS49, SM1): the shift days they work. One active token per member and department.</summary>
		MemberCalendar = 1,

		/// <summary>A department shift calendar feed (iCal, VS49, SM1), created by a shift admin and scoped to groups or shifts.</summary>
		DepartmentCalendar = 2,

		/// <summary>A revocable, read-only live roster link (VS7, SM2), scoped to groups or shifts and a number of days.</summary>
		RosterLink = 3,

		/// <summary>A station display panel (SM2): the current and next shift for a station, shown full screen on a wall display.</summary>
		StationDisplay = 4
	}

	/// <summary>
	/// What a share token shows (JSON in <see cref="RosterShareToken.ScopeJson"/>). Empty lists mean every group or shift the department has.
	/// Never contact data: a token shows names (when <see cref="IncludeNames"/>), shift names, times, groups, roles and positions only.
	/// </summary>
	public sealed class RosterShareScope
	{
		public const int MaxDaysAhead = 90;
		public const int MaxDaysBack = 31;
		public const int MaxIds = 200;

		public List<int> GroupIds { get; set; } = new List<int>();

		public List<int> ShiftIds { get; set; } = new List<int>();

		/// <summary>Members' names are shown. Off shows "Filled" / "Open" counts only.</summary>
		public bool IncludeNames { get; set; } = true;

		/// <summary>Static (unit) shift crews are included.</summary>
		public bool IncludeStatic { get; set; }

		/// <summary>How many days ahead the token shows (calendar feeds and links).</summary>
		public int DaysAhead { get; set; } = 30;

		/// <summary>How many past days a calendar feed keeps.</summary>
		public int DaysBack { get; set; } = 7;

		/// <summary>Station display: the station (group) whose shifts are shown.</summary>
		public int? StationGroupId { get; set; }

		/// <summary>Live roster link: the optional roster map (VS6) is shown.</summary>
		public bool ShowMap { get; set; }

		public RosterShareScope Normalized()
		{
			return new RosterShareScope
			{
				GroupIds = (GroupIds ?? new List<int>()).Where(x => x > 0).Distinct().Take(MaxIds).ToList(),
				ShiftIds = (ShiftIds ?? new List<int>()).Where(x => x > 0).Distinct().Take(MaxIds).ToList(),
				IncludeNames = IncludeNames,
				IncludeStatic = IncludeStatic,
				DaysAhead = Math.Clamp(DaysAhead, 1, MaxDaysAhead),
				DaysBack = Math.Clamp(DaysBack, 0, MaxDaysBack),
				StationGroupId = StationGroupId.HasValue && StationGroupId.Value > 0 ? StationGroupId : null,
				ShowMap = ShowMap
			};
		}

		public bool CoversGroup(int? groupId) => GroupIds == null || GroupIds.Count == 0 || (groupId.HasValue && GroupIds.Contains(groupId.Value));

		public bool CoversShift(int? shiftId) => ShiftIds == null || ShiftIds.Count == 0 || (shiftId.HasValue && ShiftIds.Contains(shiftId.Value));

		public string ToJson() => JsonConvert.SerializeObject(Normalized());

		public static RosterShareScope FromJson(string json)
		{
			if (String.IsNullOrWhiteSpace(json))
				return new RosterShareScope().Normalized();

			try
			{
				return (JsonConvert.DeserializeObject<RosterShareScope>(json) ?? new RosterShareScope()).Normalized();
			}
			catch (JsonException)
			{
				// An unreadable scope shows nothing rather than everything.
				return new RosterShareScope { GroupIds = new List<int> { -1 }, ShiftIds = new List<int> { -1 }, IncludeNames = false };
			}
		}
	}

	/// <summary>
	/// A bearer token that opens a read-only shift view without signing in (M0454; shifts plan VS49 calendar feeds, VS7 live roster links,
	/// SM2 station displays). Only the SHA-256 hash of the token is stored; the token itself is shown once, when it is created or rotated.
	/// Revocable and optionally expiring. Every token belongs to one department and never shows contact data.
	/// </summary>
	public class RosterShareToken : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		public int RosterShareTokenId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>A <see cref="RosterShareKinds"/> value.</summary>
		public int Kind { get; set; }

		/// <summary>The member whose calendar a <see cref="RosterShareKinds.MemberCalendar"/> token opens; null for department tokens.</summary>
		public string UserId { get; set; }

		/// <summary>Lower-case hex SHA-256 of the token.</summary>
		public string TokenHash { get; set; }

		/// <summary>The first characters of the token, shown in lists so an admin can tell links apart.</summary>
		public string TokenPrefix { get; set; }

		/// <summary>A label chosen by whoever made the token (e.g. "Station 2 lobby").</summary>
		public string Name { get; set; }

		/// <summary>A <see cref="RosterShareScope"/> as JSON.</summary>
		public string ScopeJson { get; set; }

		public string CreatedByUserId { get; set; }

		public DateTime CreatedOnUtc { get; set; }

		public DateTime? ExpiresOnUtc { get; set; }

		public DateTime? RevokedOnUtc { get; set; }

		public string RevokedByUserId { get; set; }

		public DateTime? LastUsedOnUtc { get; set; }

		public int UseCount { get; set; }

		[NotMapped]
		[JsonIgnore]
		public RosterShareScope Scope => RosterShareScope.FromJson(ScopeJson);

		/// <summary>Not revoked and not expired at <paramref name="nowUtc"/>.</summary>
		public bool IsActiveAt(DateTime nowUtc) => !RevokedOnUtc.HasValue && (!ExpiresOnUtc.HasValue || ExpiresOnUtc.Value > nowUtc);

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return RosterShareTokenId; }
			set { RosterShareTokenId = (int)value; }
		}

		[NotMapped]
		public string TableName => "RosterShareTokens";

		[NotMapped]
		public string IdName => "RosterShareTokenId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "Scope" };
	}

	/// <summary>Token helpers for <see cref="RosterShareToken"/>: new tokens, hashing and default expiry.</summary>
	public static class RosterShareTokens
	{
		public const int PrefixLength = 6;

		/// <summary>Default expiry of a live roster link (plan recommendation, owner list): 90 days; calendar feeds and station displays never expire.</summary>
		public const int DefaultLinkExpiryDays = 90;

		/// <summary>A new random token: 32 bytes, URL-safe base64 without padding.</summary>
		public static string NewToken()
		{
			var bytes = RandomNumberGenerator.GetBytes(32);
			return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		}

		/// <summary>Lower-case hex SHA-256 of a token; null for an empty token.</summary>
		public static string Hash(string token)
		{
			if (String.IsNullOrWhiteSpace(token))
				return null;

			var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()));
			return Convert.ToHexString(hash).ToLowerInvariant();
		}

		public static string PrefixOf(string token) => String.IsNullOrEmpty(token) ? String.Empty : token.Substring(0, Math.Min(PrefixLength, token.Length));

		/// <summary>The default expiry for a new token of <paramref name="kind"/> made at <paramref name="nowUtc"/>; null = never.</summary>
		public static DateTime? DefaultExpiry(RosterShareKinds kind, DateTime nowUtc) =>
			kind == RosterShareKinds.RosterLink ? nowUtc.AddDays(DefaultLinkExpiryDays) : (DateTime?)null;

		/// <summary>A token only opens views of its own kind.</summary>
		public static bool Opens(RosterShareToken token, RosterShareKinds kind, DateTime nowUtc) =>
			token != null && token.Kind == (int)kind && token.IsActiveAt(nowUtc);
	}
}
