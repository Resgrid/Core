using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// Training time to the timecard (LMS R-C10, shifts plan SM7): the LMS offers an attendee's class hours at sign-off, and Workforce Pro puts
	/// them on the member's open card for the class date as a Training line. The line is a manual line like any other: the member sees it and
	/// submits the card, and an approver approves it. The LMS knows only <see cref="ITrainingTimecardOffers"/>; this side reads no course data.
	/// </summary>
	public sealed partial class WorkforcePayService : ITrainingTimecardOffers
	{
		/// <summary>Licensed, Workforce.Timecards on and pay set up.</summary>
		public async Task<bool> IsAvailableAsync(int departmentId)
		{
			if (departmentId <= 0) return false;
			var access = await WorkforceProAsync(departmentId);
			if (!access.Offered || !access.Licensed) return false;
			if (!await FlagAsync(FeatureFlagKeys.WorkforceTimecards, departmentId)) return false;
			return IsConfigured(await SetupAsync(departmentId));
		}

		/// <summary>The line's reference: one offer per source (a class session), so a repeat offer finds the line already there.</summary>
		public static string TrainingRef(TrainingTimeOffer offer) =>
			$"training:{offer.SourceKind.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{(offer.SourceRefId ?? string.Empty).Trim()}";

		/// <summary>
		/// Puts the hours on the member's card for the class date while that card is open (created if the period has none yet). False when the
		/// member holds no seat, pay is not set up, or the card is already submitted, approved or locked: the LMS keeps the hours unoffered and
		/// the supervisor adds them by hand (a later card's adjustment line, as for any frozen card).
		/// </summary>
		public async Task<bool> OfferAsync(TrainingTimeOffer offer, CancellationToken cancellationToken = default)
		{
			if (offer == null || offer.DepartmentId <= 0 || string.IsNullOrWhiteSpace(offer.UserId) || string.IsNullOrWhiteSpace(offer.SourceRefId)) return false;
			var hours = Round(offer.Hours);
			if (hours <= 0m || hours > 48m) return false;
			var departmentId = offer.DepartmentId;
			var access = await WorkforceProAsync(departmentId);
			if (!access.Offered || !access.Licensed || !access.HoldsSeat(offer.UserId)) return false;
			if (!await FlagAsync(FeatureFlagKeys.WorkforceTimecards, departmentId)) return false;
			var setup = await SetupAsync(departmentId);
			if (!IsConfigured(setup)) return false;
			var book = await BookAsync(departmentId, access, null, setup);

			var date = book.ToLocal(offer.StartUtc).Date;
			WorkforcePayCalendar calendar;
			PayPeriod period;
			try
			{
				(calendar, period, _) = PeriodFor(book, offer.UserId, date);
			}
			catch (WorkforcePayException)
			{
				return false;
			}
			// The department's Training pay code when it has one (hourly, active); else the line pays as worked time at the member's rate.
			var code = setup.PayCodes.Where(c => c != null && !c.IsArchived && c.Category == (int)PayCodeCategories.Training && c.Basis == (int)PayCodeBases.Hourly)
				.OrderBy(c => c.Code ?? string.Empty, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id, StringComparer.Ordinal).FirstOrDefault();
			var reference = TrainingRef(offer);

			return await WriteAsync(departmentId, async after =>
			{
				var (card, _) = await EnsureCardAsync(book, offer.UserId, calendar, period, SystemUserId, false);
				if (card == null || card.State != (int)TimecardStates.Open) return false;
				var entries = await _rows.ListAsync<WorkforceTimeEntry>(departmentId, new { TimecardId = card.Id }, 0, 5000);
				if (entries.Any(e => string.Equals(e.SourceRef, reference, StringComparison.Ordinal))) return true;

				var row = new WorkforceTimeEntry
				{
					Id = NewId(), DepartmentId = departmentId, CreatedOn = Now, CreatedBy = SystemUserId, TimecardId = card.Id, UserId = card.UserId, WorkDate = date,
					StartsOnUtc = offer.EndUtc > offer.StartUtc ? offer.StartUtc : (DateTime?)null, EndsOnUtc = offer.EndUtc > offer.StartUtc ? offer.EndUtc : (DateTime?)null,
					Hours = hours, PayCodeId = code?.Id, Source = (int)TimeEntrySources.Training, SourceRef = reference, IsSystem = false
				};
				// The class title as the line's private note, so the member knows the line; the line stands without it when it cannot be sealed.
				var title = Text(offer.Title, MaxText);
				if (title != null)
				{
					row.Content = Encode(new TimeEntryContent { Note = title });
					try { await SealAsync(null, row, true); }
					catch (WorkforcePayException) { row.Content = null; row.IsProtected = false; }
				}
				Stamp(row, SystemUserId, null);
				await _rows.InsertAsync(row);
				await EventAsync(null, card, TimecardEventKinds.EntryAdded, SystemUserId, entryId: row.Id);

				var before = card.BlockingCount;
				var revision = card.Revision;
				await RecalculateAsync(book, card, SystemUserId, false);
				Stamp(card, SystemUserId, revision);
				if (!await _rows.UpdateAsync(card, revision)) throw Fail(409, "Conflict");
				if (before == 0 && card.BlockingCount > 0) PublishFlagged(access, card, SystemUserId, after);
				return true;
			}, cancellationToken);
		}
	}
}
