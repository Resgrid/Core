using Newtonsoft.Json;
using Resgrid.Chatbot.Interfaces;
using Resgrid.Chatbot.Models;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Providers.NumberProvider;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Services;

namespace Resgrid.Web.Services.Controllers
{
	[ApiController]
	[Route("api/[controller]")]
	[Produces("application/xml")]
	[ApiExplorerSettings(IgnoreApi = true)]
	public class SignalWireController : ControllerBase
	{
		#region Private Readonly Properties and Constructors
		private readonly IDepartmentSettingsService _departmentSettingsService;
		private readonly INumbersService _numbersService;
		private readonly ILimitsService _limitsService;
		private readonly ICallsService _callsService;
		private readonly IQueueService _queueService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserProfileService _userProfileService;
		private readonly ITextCommandService _textCommandService;
		private readonly IActionLogsService _actionLogsService;
		private readonly IUserStateService _userStateService;
		private readonly ICommunicationService _communicationService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly ICustomStateService _customStateService;
		private readonly IUnitsService _unitsService;
		private readonly ICommunicationTestService _communicationTestService;
	private readonly IChatbotIngressService _chatbotIngressService;
	private readonly IUsersService _usersService;
	private readonly ITextDepartmentSwitchService _textDepartmentSwitchService;
	private readonly IDispatchRecommendationService _dispatchRecommendationService;
	private readonly IFeatureToggleService _featureToggleService;
	private readonly Resgrid.Web.Services.Twilio.IDispatcherInboundTextHandler _dispatcherInboundTextHandler;

	public SignalWireController(IDepartmentSettingsService departmentSettingsService, INumbersService numbersService,
		ILimitsService limitsService, ICallsService callsService, IQueueService queueService, IDepartmentsService departmentsService,
		IUserProfileService userProfileService, ITextCommandService textCommandService, IActionLogsService actionLogsService,
		IUserStateService userStateService, ICommunicationService communicationService, IGeoLocationProvider geoLocationProvider,
		IDepartmentGroupsService departmentGroupsService, ICustomStateService customStateService, IUnitsService unitsService,
		ICommunicationTestService communicationTestService, IChatbotIngressService chatbotIngressService, IUsersService usersService,
		ITextDepartmentSwitchService textDepartmentSwitchService, IDispatchRecommendationService dispatchRecommendationService,
		IFeatureToggleService featureToggleService, Resgrid.Web.Services.Twilio.IDispatcherInboundTextHandler dispatcherInboundTextHandler)
	{
		_dispatcherInboundTextHandler = dispatcherInboundTextHandler;
		_departmentSettingsService = departmentSettingsService;
		_numbersService = numbersService;
		_limitsService = limitsService;
		_callsService = callsService;
		_queueService = queueService;
		_departmentsService = departmentsService;
		_userProfileService = userProfileService;
		_textCommandService = textCommandService;
		_actionLogsService = actionLogsService;
		_userStateService = userStateService;
		_communicationService = communicationService;
		_geoLocationProvider = geoLocationProvider;
		_departmentGroupsService = departmentGroupsService;
		_customStateService = customStateService;
		_unitsService = unitsService;
		_communicationTestService = communicationTestService;
		_chatbotIngressService = chatbotIngressService;
		_usersService = usersService;
		_textDepartmentSwitchService = textDepartmentSwitchService;
		_dispatchRecommendationService = dispatchRecommendationService;
		_featureToggleService = featureToggleService;
	}
	#endregion Private Readonly Properties and Constructors

	[HttpGet]
	public ActionResult Test()
	{

		return Ok();
	}


		/// <summary>
		/// Validates the public URL and all form fields with the SignalWire project signing key.
		/// Older installations may already supply their signing key through SignalWireApiKey.
		/// </summary>
		private bool ValidateSignalWireRequest(IFormCollection form)
		{
			var signingToken = Config.NumberProviderConfig.SignalWireWebhookSigningKey;
			if (string.IsNullOrWhiteSpace(signingToken))
				signingToken = Config.NumberProviderConfig.SignalWireApiKey;
			if (string.IsNullOrWhiteSpace(signingToken))
				return false;

			var signature = Request.Headers["X-SignalWire-Signature"].ToString();
			if (string.IsNullOrWhiteSpace(signature))
				signature = Request.Headers["X-Twilio-Signature"].ToString();
			if (string.IsNullOrWhiteSpace(signature))
				return false;

			var baseUrl = Config.SystemBehaviorConfig.ResgridApiBaseUrl;
			var url = !string.IsNullOrWhiteSpace(baseUrl)
				? baseUrl.TrimEnd('/') + Request.Path + Request.QueryString
				: $"{Request.Scheme}://{Request.Host}{Request.Path}{Request.QueryString}";

			var validator = new global::Twilio.Security.RequestValidator(signingToken);
			return validator.Validate(url, form.ToDictionary(field => field.Key, field => field.Value.ToString()), signature);
		}

		[HttpPost("Receive")]
		[Consumes("application/x-www-form-urlencoded")]
		[Produces("application/xml")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status500InternalServerError)]
		public async Task<ActionResult> Receive(CancellationToken cancellationToken)
		{
			if (!HttpMethods.IsPost(Request.Method))
				return StatusCode(StatusCodes.Status405MethodNotAllowed);
			if (!Request.HasFormContentType)
				return StatusCode(StatusCodes.Status415UnsupportedMediaType);

			var form = await Request.ReadFormAsync(cancellationToken);
			if (!ValidateSignalWireRequest(form))
				return Unauthorized();

			var to = form["To"].ToString();
			var from = form["From"].ToString();
			var account = form["AccountSid"].ToString();
			var messageId = form["MessageSid"].ToString();
			var configuredAccount = Config.NumberProviderConfig.SignalWireAccountSid;
			if (string.IsNullOrWhiteSpace(to) || string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(account) ||
				string.IsNullOrWhiteSpace(messageId) || (!string.IsNullOrWhiteSpace(configuredAccount) &&
					!string.Equals(account, configuredAccount, StringComparison.OrdinalIgnoreCase)))
				return BadRequest();

			var body = form["Body"].ToString();
			if (string.IsNullOrWhiteSpace(body))
				return new ContentResult
				{
					Content = LaMLResponse.Message.Respond("Resgrid can only receive text here. Please send your report as a text message or call the dispatcher."),
					ContentType = "application/xml",
					StatusCode = StatusCodes.Status200OK
				};

			var textMessage = new TextMessage
			{
				To = to.Replace("+", ""),
				Msisdn = from.Replace("+", ""),
				NetworkCode = account,
				MessageId = messageId,
				Timestamp = DateTime.UtcNow.ToLongDateString(),
				Data = body,
				Text = body
			};

			var messageEvent = new InboundMessageEvent();
			messageEvent.MessageType = (int)InboundMessageTypes.TextMessage;
			messageEvent.RecievedOn = DateTime.UtcNow;
			messageEvent.Type = typeof(InboundMessageEvent).FullName;
			messageEvent.Data = JsonConvert.SerializeObject(textMessage);
			messageEvent.Processed = false;
			messageEvent.CustomerId = "";

			string response = "";

			if (IsMasterNumber(to) && CommunicationTestService.ReadSmsRunCode(body) is { } runCode &&
				await _communicationTestService.RecordSmsResponseAsync(runCode, textMessage.Msisdn))
			{
				messageEvent.Processed = true;

				response = LaMLResponse.Message.Respond("Resgrid received your communication test response. Thank you.");

				await _numbersService.SaveInboundMessageEventAsync(messageEvent);
				return new ContentResult
				{
					Content = response,
					ContentType = "application/xml",
					StatusCode = 200
				};
			}

			try
			{
				// Parity with TwilioController: the sender's profile identifies them and their ACTIVE
				// department drives routing. The TextToCallNumber lookup is a legacy path used only when no
				// profile matched (dispatch centers sending text-to-call imports, unknown senders).
				UserProfile profile = await _userProfileService.GetProfileByMobileNumberAsync(textMessage.Msisdn);

				// SECURITY: an unverified mobile number may be used for ROUTING (department resolution,
				// plan gate) so the sender lands in their real department, but it must never authorize
				// ACTIONS. Downstream handling blocks commands for unverified senders and prompts them to
				// verify. The single exception is STOP (handled below): opting out must always work.
				bool senderNumberUnverified = profile != null && profile.MobileNumberVerified != true;
				if (senderNumberUnverified)
					Framework.Logging.LogInfo($"[SignalWire SMS] MessageSid={textMessage.MessageId} From={Framework.StringHelpers.MaskPhoneNumber(textMessage.Msisdn)} matched a profile but the mobile number is not verified; using profile for routing only, actions blocked until verified.");

				int? departmentId = null;
				if (profile != null)
				{
					var activeDepartment = await _departmentsService.GetActiveSmsDepartmentForUserAsync(profile.UserId);
					if (activeDepartment != null)
						departmentId = activeDepartment.DepartmentId;
				}
				else
				{
					departmentId = await _departmentSettingsService.GetDepartmentIdByTextToCallNumberAsync(textMessage.To);
				}

				// Dispatcher desk (plan D9): no profile, to a department number whose desk takes texts (or a reply to a desk conversation).
				// No department means "the master number" to the handler (join the sender's open conversation in any department): only
				// a text sent to the SignalWire master number may do that, never one to a number whose department mapping is gone.
				if (profile == null && (departmentId.HasValue || IsMasterNumber(textMessage.To)) && await _dispatcherInboundTextHandler.HandleAsync(departmentId,
					textMessage.Msisdn, textMessage.To, textMessage.Text, textMessage.MessageId, cancellationToken))
				{
					messageEvent.Processed = true;
					return new ContentResult { Content = response, ContentType = "application/xml", StatusCode = 200 };
				}

				// STOP from an unverified sender: honor the opt-out immediately — turning off messages must
				// always work, regardless of verification, plan or department state.
				if (senderNumberUnverified && _textCommandService.DetermineType(textMessage.Text).Type == TextCommandTypes.Stop)
				{
					Framework.Logging.LogInfo($"[SignalWire SMS] MessageSid={textMessage.MessageId} unverified sender texted STOP; disabling SMS messaging on the matched profile.");
					await _userProfileService.DisableTextMessagesForUserAsync(profile.UserId, cancellationToken);
					messageEvent.Processed = true;
					response = LaMLResponse.Message.Respond("Text messages are now turned off for this user, to enable again log in to Resgrid and update your profile.");
				}
				else if (departmentId.HasValue)
				{
					var department = await _departmentsService.GetDepartmentByIdAsync(departmentId.Value);
					var textToCallEnabled = await _departmentSettingsService.GetDepartmentIsTextCallImportEnabledAsync(departmentId.Value);
					var textCommandEnabled = await _departmentSettingsService.GetDepartmentIsTextCommandEnabledAsync(departmentId.Value);
					var dispatchNumbers = await _departmentSettingsService.GetTextToCallSourceNumbersForDepartmentAsync(departmentId.Value);
					var authroized = await _limitsService.CanDepartmentProvisionNumberAsync(departmentId.Value);
					var customStates = await _customStateService.GetAllActiveCustomStatesForDepartmentAsync(departmentId.Value);

					messageEvent.CustomerId = departmentId.Value.ToString();

					if (authroized)
					{
						bool isDispatchSource = false;

						if (!String.IsNullOrWhiteSpace(dispatchNumbers))
							isDispatchSource = _numbersService.DoesNumberMatchAnyPattern(dispatchNumbers.Split(Char.Parse(",")).ToList(), textMessage.Msisdn);

						var routing = TextIntakeRouting.Decide(TextIntakePath.SignalWire, isDispatchSource, textToCallEnabled, textCommandEnabled);

						if (routing.CallBranch)
						{
							var users = await _departmentsService.GetAllUsersForDepartmentAsync(departmentId.Value, true);
							var c = await BuildTextToCallAsync(department, textMessage, users);

							var savedCall = await _callsService.SaveCallAsync(c, cancellationToken);

							// Run card auto-dispatch for text-to-call: additively merge
							// recommended units/personnel when auto-dispatch resolves on.
							try
							{
								if (await _featureToggleService.IsEnabledAsync(FeatureFlagKeys.DispatchRunCards, savedCall.DepartmentId))
								{
									var recommendation = await _dispatchRecommendationService.EnrichCallForDispatchAsync(savedCall, 1, true, cancellationToken);

									if (recommendation.MatchedRunCardId.HasValue && recommendation.AutoDispatch && recommendation.HasRecommendations)
									{
										savedCall = await _callsService.SaveCallAsync(savedCall, cancellationToken);
										await _dispatchRecommendationService.RecordActivationAsync(savedCall, recommendation, null, cancellationToken);
									}
								}
							}
							catch (Exception ex)
							{
								// A recommendation failure must never block the text-to-call dispatch itself.
								Logging.LogException(ex);
							}

							var cqi = new CallQueueItem();
							cqi.Call = savedCall;
							cqi.Profiles = await _userProfileService.GetSelectedUserProfilesAsync(users.Select(x => x.UserId).ToList());
							cqi.DepartmentTextNumber = await _departmentSettingsService.GetTextToCallNumberForDepartmentAsync(cqi.Call.DepartmentId);

							await _queueService.EnqueueCallBroadcastAsync(cqi, cancellationToken);

							messageEvent.Processed = true;
						}

						if (routing.CommandBranch && profile != null)
						{
							var request = new ChatbotMessage
							{
								Platform = ChatbotPlatform.SmsSignalWire,
								From = textMessage.Msisdn,
								Text = textMessage.Text,
								MessageId = textMessage.MessageId,
								Timestamp = DateTime.UtcNow
							};

							var result = await _chatbotIngressService.ProcessMessageAsync(request);

							messageEvent.Processed = true;
							if (result != null && !string.IsNullOrWhiteSpace(result.Text))
								response = LaMLResponse.Message.Respond(result.Text);
						}
					}
					else if (senderNumberUnverified)
					{
						// Checked BEFORE the switch offer: switching departments is an action, and an
						// unverified sender may not act as the matched user (parity with TwilioController).
						Framework.Logging.LogInfo($"[SignalWire SMS] DepartmentId={departmentId.Value} not authorized for inbound text (plan gate) and sender is unverified; replying with verify-number message.");
						messageEvent.Processed = true;
						response = LaMLResponse.Message.Respond("Resgrid: This mobile number matches a Resgrid profile but hasn't been verified. Please verify your mobile number on your Resgrid profile page to use text commands.");
					}
					else if (profile != null)
					{
						// The user's ACTIVE department doesn't support inbound text. STOP is honored, a
						// SWITCH command is processed, and other texts get the switch options (or the plan
						// message when no supported alternatives exist). Shared with Twilio via the switch service.
						messageEvent.Processed = true;
						response = LaMLResponse.Message.Respond(await _textDepartmentSwitchService.BuildUnsupportedActiveDepartmentResponseAsync(
							textMessage.Text, departmentId.Value, profile, "[SignalWire SMS]", cancellationToken));
					}
					else
					{
						Framework.Logging.LogInfo($"[SignalWire SMS] DepartmentId={departmentId.Value} not authorized for inbound text (plan gate); replying with unsupported message.");
						messageEvent.Processed = true;
						response = LaMLResponse.Message.Respond("Resgrid: Inbound text messaging isn't available on your department's current plan. Please upgrade to a paid plan to enable text commands.");
					}
				}
				else if (textMessage.To == Config.NumberProviderConfig.SignalWireResgridNumber.Replace("+", "")) // Resgrid master text number
				{
					var payload = _textCommandService.DetermineType(textMessage.Text);

					// A sender whose profile mobile number is unverified can't be identified, so commands
					// can't be acted on — direct them to verify instead of replying "unknown command". HELP
					// and STOP still work below: neither needs a trusted identity, and STOP must always opt out.
					if (profile != null && profile.MobileNumberVerified != true
						&& payload.Type != TextCommandTypes.Help && payload.Type != TextCommandTypes.Stop)
					{
						Framework.Logging.LogInfo($"[SignalWire SMS] Master number: sender {Framework.StringHelpers.MaskPhoneNumber(textMessage.Msisdn)} matched a profile but the mobile number is not verified; replying with verify-number message.");
						messageEvent.Processed = true;
						response = LaMLResponse.Message.Respond("Resgrid: This mobile number matches a Resgrid profile but hasn't been verified. Please verify your mobile number on your Resgrid profile page to use text commands.");
					}
					else
					{
						switch (payload.Type)
						{
							case TextCommandTypes.None:
								response = LaMLResponse.Message.Respond("Resgrid (https://resgrid.com) Automated Text System. Unknown command, text help for supported commands.");
								break;
							case TextCommandTypes.Help:
								messageEvent.Processed = true;

								var help = new StringBuilder();
								help.Append("Resgrid Text Commands" + Environment.NewLine);
								help.Append("---------------------" + Environment.NewLine);
								help.Append("This is the Resgrid system for first responders (https://resgrid.com) automated text system. Your department isn't signed up for inbound text messages, but you can send the following commands." + Environment.NewLine);
								help.Append("---------------------" + Environment.NewLine);
								help.Append("STOP: To turn off all text messages" + Environment.NewLine);
								help.Append("HELP: This help text" + Environment.NewLine);

								response = LaMLResponse.Message.Respond(help.ToString());

								break;
							case TextCommandTypes.Stop:
								messageEvent.Processed = true;

								if (profile == null)
								{
									response = LaMLResponse.Message.Respond("Unable to locate your profile. Please log in to Resgrid to manage your text message settings.");
									break;
								}

								await _userProfileService.DisableTextMessagesForUserAsync(profile.UserId, cancellationToken);

								response = LaMLResponse.Message.Respond("Text messages are now turned off for this user, to enable again log in to Resgrid and update your profile.");
								break;
						}
					}
				}
				else if (senderNumberUnverified)
				{
					// No department resolved and this isn't the master number, but the sender did match a
					// profile with an unverified mobile number — tell them the actionable fix.
					Framework.Logging.LogInfo($"[SignalWire SMS] No department resolved for sender {Framework.StringHelpers.MaskPhoneNumber(textMessage.Msisdn)} (unverified profile match); replying with verify-number message.");
					messageEvent.Processed = true;
					response = LaMLResponse.Message.Respond("Resgrid: This mobile number matches a Resgrid profile but hasn't been verified. Please verify your mobile number on your Resgrid profile page to use text commands.");
				}

				//return Ok(new StringContent(response, Encoding.UTF8, "application/xml"));
				return new ContentResult
				{
					Content = response,
					ContentType = "application/xml",
					StatusCode = 200
				};
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
			}
			finally
			{
				await _numbersService.SaveInboundMessageEventAsync(messageEvent);
			}


			return Ok();
		}


		/// <summary>
		/// The text was sent to the SignalWire master Resgrid number (digits compared, as the master-number branch of
		/// <see cref="Receive"/> does).
		/// </summary>
		internal static bool IsMasterNumber(string calledNumber)
		{
			var to = Resgrid.Web.Services.Twilio.DeskPhoneNumbers.DigitsOnly(calledNumber);
			var master = Resgrid.Web.Services.Twilio.DeskPhoneNumbers.DigitsOnly(Config.NumberProviderConfig.SignalWireResgridNumber);
			return to.Length > 0 && master.Length > 0 && string.Equals(to, master, StringComparison.Ordinal);
		}

		/// <summary>
		/// Builds the call for an inbound Text-To-Call message. When the department has a
		/// Text-To-Call import format configured the message is run through that call
		/// template, which is what lets the text supply values like the Call Type and Call
		/// Priority. Without a configured format, or when the template can't make a call out
		/// of the message, the text is imported as the nature of the call the way
		/// Text-To-Call has always done it.
		/// </summary>
		private async Task<Call> BuildTextToCallAsync(Department department, TextMessage textMessage,
			List<Resgrid.Model.Identity.IdentityUser> users)
		{
			var priorities = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(department.DepartmentId);

			// The department default, not a hardcoded High. High is priority identifier 2,
			// which for a department running Custom Call Priorities is either the wrong
			// priority or one the department doesn't own at all, and dispatch then has no
			// priority to resolve for tones, colors and the notify-all flags.
			// The default priority, else the department's High priority, else the built-in High (CallPriorityMatch).
			int defaultPriority = CallPriorityMatch.DefaultForImport(priorities);

			Call call = null;
			var formatType = await _departmentSettingsService.GetTextToCallImportFormatForDepartmentAsync(department.DepartmentId);

			if (formatType.HasValue && Enum.IsDefined(typeof(CallEmailTypes), formatType.Value))
			{
				var callEmail = new CallEmail();
				callEmail.MessageId = textMessage.MessageId;
				callEmail.Subject = String.Format("TTC {0}", DateTime.UtcNow.TimeConverter(department).ToString("g"));
				callEmail.Body = textMessage.Text;
				callEmail.TextBody = textMessage.Text;

				var activeCalls = await _callsService.GetLatest10ActiveCallsByDepartmentAsync(department.DepartmentId);
				var units = await _unitsService.GetUnitsForDepartmentAsync(department.DepartmentId);
				var callTypes = await _callsService.GetCallTypesForDepartmentAsync(department.DepartmentId);

				call = await _callsService.GenerateCallFromEmail(formatType.Value, callEmail, department.ManagingUserId, users,
					department, activeCalls, units, defaultPriority, priorities, callTypes);
			}

			if (call == null)
			{
				call = new Call();
				call.Notes = textMessage.Text;
				call.NatureOfCall = textMessage.Text;
				call.ReportingUserId = department.ManagingUserId;
				call.SourceIdentifier = textMessage.MessageId;
				call.Priority = defaultPriority;
				call.Dispatches = new Collection<CallDispatch>();

				foreach (var u in users)
				{
					var cd = new CallDispatch();
					cd.UserId = u.UserId;

					call.Dispatches.Add(cd);
				}
			}

			if (call.LoggedOn == DateTime.MinValue)
				call.LoggedOn = DateTime.UtcNow;

			if (String.IsNullOrWhiteSpace(call.Name))
				call.Name = String.Format("TTC {0}", call.LoggedOn.TimeConverter(department).ToString("g"));

			call.CallSource = (int)CallSources.EmailImport;
			call.DepartmentId = department.DepartmentId;

			return call;
		}

	}
}
