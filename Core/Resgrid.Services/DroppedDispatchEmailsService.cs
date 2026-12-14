using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Dispatch emails that did not become a call (M0503). Written inline by the inbound email endpoint just before it answers
	/// 403, so the email is on the department's CAD updates page within seconds; a failure here is logged and never reaches
	/// that answer.
	/// </summary>
	public class DroppedDispatchEmailsService : IDroppedDispatchEmailsService
	{
		/// <summary>Long enough to look back over a fortnight of CAD mail when an import stops working.</summary>
		public static readonly TimeSpan Retention = TimeSpan.FromDays(DroppedDispatchEmailsDefaults.RetentionDays);

		private readonly IDroppedDispatchEmailsRepository _droppedDispatchEmailsRepository;
		private readonly IDepartmentDataProtectionService _departmentDataProtectionService;
		private readonly TimeProvider _clock;

		public DroppedDispatchEmailsService(IDroppedDispatchEmailsRepository droppedDispatchEmailsRepository,
			IDepartmentDataProtectionService departmentDataProtectionService, TimeProvider clock)
		{
			_droppedDispatchEmailsRepository = droppedDispatchEmailsRepository;
			_departmentDataProtectionService = departmentDataProtectionService;
			_clock = clock;
		}

		public async Task<bool> RecordAsync(int departmentId, int? departmentGroupId, CallEmailUpdateSources source, int formatType,
			DroppedDispatchEmailReasons reason, CallEmail email)
		{
			try
			{
				if (departmentId <= 0)
					return false;

				email ??= new CallEmail();
				var row = new DroppedDispatchEmail
				{
					DroppedDispatchEmailId = Guid.NewGuid().ToString(),
					DepartmentId = departmentId,
					DepartmentGroupId = departmentGroupId,
					Source = (int)source,
					ReceivedOn = _clock.GetUtcNow().UtcDateTime,
					Sender = Cap(email.From?.Trim(), DroppedDispatchEmail.SenderMaxLength),
					Subject = Cap(email.Subject?.Trim(), DroppedDispatchEmail.SubjectMaxLength),
					FormatType = formatType,
					Reason = (int)reason,
					ProviderMessageId = Cap(email.MessageId?.Trim(), DroppedDispatchEmail.ProviderMessageIdMaxLength)
				};

				// The plain-text part when there is one: the test box reads one body as both, and the formats that need the text part
				// (Active911, R&R...) never read the HTML. An HTML-only email keeps the HTML, which is what those formats were given.
				var body = !string.IsNullOrWhiteSpace(email.TextBody) ? email.TextBody : email.Body;
				if (string.IsNullOrWhiteSpace(body))
					row.BodyState = (int)DroppedDispatchEmailBodyStates.Empty;
				else if (!await KeepsBodyAsync(departmentId))
					row.BodyState = (int)DroppedDispatchEmailBodyStates.Withheld;
				else if (body.Length > DroppedDispatchEmail.BodyMaxLength)
				{
					row.Body = body.Substring(0, DroppedDispatchEmail.BodyMaxLength);
					row.BodyState = (int)DroppedDispatchEmailBodyStates.Shortened;
				}
				else
				{
					row.Body = body;
					row.BodyState = (int)DroppedDispatchEmailBodyStates.Kept;
				}

				// Not the request's token: Postmark dropping the connection must not cost the department the record.
				await _droppedDispatchEmailsRepository.InsertAsync(row, CancellationToken.None);
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Recording a dispatch email department {departmentId}'s format found no call in (the email was still answered as before).");
				return false;
			}
		}

		public async Task<List<DroppedDispatchEmail>> GetRecentForDepartmentAsync(int departmentId, int take = DroppedDispatchEmailsDefaults.PageSize,
			CancellationToken cancellationToken = default)
		{
			try
			{
				var rows = await _droppedDispatchEmailsRepository.GetRecentForDepartmentAsync(departmentId, Math.Clamp(take, 1, 200), cancellationToken);
				return rows?.ToList() ?? new List<DroppedDispatchEmail>();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading department {departmentId}'s dropped dispatch emails.");
				return null;
			}
		}

		public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
		{
			return _droppedDispatchEmailsRepository.PurgeReceivedBeforeAsync(_clock.GetUtcNow().UtcDateTime - Retention, cancellationToken);
		}

		/// <summary>
		/// A CAD email body can carry caller identity or a patient narrative, which Advanced Data Protection treats as private. Only a
		/// department that has nothing to do with ADP (no policy, or fully offboarded) keeps it; every other state, and a state that
		/// cannot be read, withholds it. A department that enrolls later keeps the bodies already stored only until the retention purge.
		/// </summary>
		private async Task<bool> KeepsBodyAsync(int departmentId)
		{
			try
			{
				return await _departmentDataProtectionService.GetStateAsync(departmentId) == DepartmentDataProtectionState.Disabled;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading department {departmentId}'s data protection state for a dropped dispatch email; its body is not kept.");
				return false;
			}
		}

		private static string Cap(string value, int length)
		{
			if (string.IsNullOrEmpty(value))
				return null;
			return value.Length > length ? value.Substring(0, length) : value;
		}
	}
}
