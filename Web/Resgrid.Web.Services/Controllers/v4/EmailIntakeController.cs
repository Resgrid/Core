using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Intake;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Hands email received by the SMTP relay to the department's email intake channels, where it becomes a pending call exactly as
	/// email received through Postmark does.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class EmailIntakeController : V4AuthenticatedApiControllerbaseSystemAuth
	{
		/// <summary>The longest message id kept as it is; the intake claim stores 256 characters, and a cut id could match another email's.</summary>
		private const int MaxMessageIdLength = 200;

		private readonly IIntakeChannelsService _channels;
		private readonly IIntakeService _intake;
		private readonly IEmailSender _emailSender;
		private readonly IDepartmentAbuseLimiter _departmentAbuseLimiter;

		public EmailIntakeController(IIntakeChannelsService channels, IIntakeService intake, IEmailSender emailSender, IDepartmentAbuseLimiter departmentAbuseLimiter)
		{
			_channels = channels;
			_intake = intake;
			_emailSender = emailSender;
			_departmentAbuseLimiter = departmentAbuseLimiter;
		}

		/// <summary>
		/// Finds the email intake channel an address on the dispatch domain belongs to. A switched-off channel is found too: its email
		/// is refused, and logged as refused, by the channel itself.
		/// </summary>
		/// <param name="code">The part of the address before the @.</param>
		/// <returns>The channel and its department, or a not-found response. 401 when it belongs to a department the caller cannot act for.</returns>
		[HttpGet("GetChannelByCode")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<EmailIntakeChannelResult>> GetChannelByCode(string code)
		{
			var result = new EmailIntakeChannelResult();
			var channel = await FindAsync(code);
			if (channel == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (!CanActFor(channel))
				return Unauthorized();

			result.Data.IntakeChannelId = channel.IntakeChannelId;
			result.Data.DepartmentId = channel.DepartmentId.ToString();
			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>Gives an email to the intake channel it was addressed to.</summary>
		/// <param name="input">The email.</param>
		/// <param name="cancellationToken">Request cancellation.</param>
		/// <returns>
		/// 200 with the outcome, a refusal included, since sending the email again would not change it; 200 with a not-found status when
		/// no channel has the address; 401 when the channel belongs to a department the caller cannot act for; 409 while an earlier
		/// delivery of the same email is still creating its call (retry); 503 when creating the call failed (retry).
		/// </returns>
		[HttpPost("Receive")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		[ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
		[Authorize(Policy = ResgridResources.Call_Create)]
		public async Task<ActionResult<EmailIntakeResult>> Receive([FromBody] EmailIntakeInput input, CancellationToken cancellationToken)
		{
			if (input == null || String.IsNullOrWhiteSpace(input.Code) || String.IsNullOrWhiteSpace(input.MessageId))
				return BadRequest();

			var result = new EmailIntakeResult();
			var channel = await FindAsync(input.Code);
			if (channel == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (!CanActFor(channel))
				return Unauthorized();

			var intake = await _intake.ReceiveAsync(new IntakeEnvelope
			{
				ChannelType = IntakeChannelTypes.Email,
				IntakeChannelId = channel.IntakeChannelId,
				ChannelAddress = channel.Address,
				ProviderMessageId = "smtp:" + StableId(input.MessageId.Trim()),
				Sender = input.Sender?.Trim(),
				SenderName = input.SenderName?.Trim(),
				Subject = input.Subject,
				Body = input.Body,
				ReceivedOnUtc = DateTime.UtcNow,
				SentOnUtc = input.SentOnUtc.HasValue ? DateTime.SpecifyKind(input.SentOnUtc.Value.Kind == DateTimeKind.Local ? input.SentOnUtc.Value.ToUniversalTime() : input.SentOnUtc.Value, DateTimeKind.Utc) : null
			}, cancellationToken);

			// The channel (or intake itself) went away after the lookup above.
			if (intake == null || intake.State == IntakeMessageStates.Refused && (intake.Reason == "NoChannel" || intake.Reason == "IntakeDisabled"))
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (intake.State == IntakeMessageStates.Failed)
				return StatusCode(StatusCodes.Status503ServiceUnavailable);
			if (intake.State == IntakeMessageStates.Duplicate && intake.Reason == IntakeResultReasons.DuplicateInProgress)
				return StatusCode(StatusCodes.Status409Conflict);

			if (intake.State == IntakeMessageStates.CallCreated && !String.IsNullOrWhiteSpace(intake.Acknowledgement))
				await IntakeEmailAcknowledgement.SendAsync(_emailSender, _departmentAbuseLimiter, input.Sender, intake.Acknowledgement, intake.DepartmentId,
					input.AutoSubmitted, input.Precedence, cancellationToken);

			result.Data.State = intake.State.ToString();
			result.Data.CallId = intake.CallId?.ToString();
			result.Data.Reason = intake.Reason;
			result.PageSize = 1;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private async Task<IntakeChannel> FindAsync(string code) =>
			IntakeConfig.Enabled && !String.IsNullOrWhiteSpace(code) ? await _channels.FindChannelAsync(IntakeChannelTypes.Email, code) : null;

		/// <summary>The system key acts for every department, any other caller only for its own.</summary>
		private bool CanActFor(IntakeChannel channel) => IsSystemApiKeyRequest || channel.DepartmentId == DepartmentId;

		private static string StableId(string messageId) => messageId.Length <= MaxMessageIdLength
			? messageId
			: "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(messageId)));
	}
}
