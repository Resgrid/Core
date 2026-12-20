using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Moq;
using NUnit.Framework;
using PostmarkDotNet;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.CallEmailTemplates;
using Resgrid.Tests.Mocks;
using Resgrid.Web.Services.Controllers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Postmark redelivers an inbound email for about 10.5 hours after any answer but a 200 (a 403 stops it) and after waiting 2
	/// minutes for one. The call row commits before its dispatch rows and broadcast, so every retry after a late failure used to
	/// create another call. With the M0271 receipt a redelivery is acknowledged, held off, or finishes the call the earlier attempt
	/// saved; and the answers a retry cannot change are 403s.
	/// </summary>
	[TestFixture]
	public class EmailControllerRedeliveryTests
	{
		private const int DepartmentId = 10;
		private const string DispatchCode = "dept10";
		private const string MessageCode = "station2msg";

		private const string Active911Body = @"CALL: Structure Fire
ADDR1: 100 OAK ST
ID: 2026-000777-FIRE
NARR: SMOKE SHOWING";

		private Department _department;
		private List<Call> _saved;
		private List<Message> _messages;
		private int _broadcastFailures;
		private int _broadcastAttempts;
		private Action _onBroadcast;
		private bool _failNextSaveAfterRow;
		private bool _unreadable;
		private int _sendFailures;
		private int _sendAttempts;
		private MockInboundEmailReceiptsRepository _receipts;
		private Mock<IQueueService> _queue;
		private EmailController _controller;
		private FakeCallEmailUpdatesRepository _ledger;
		private EmailCallUpdateConfig _storedCad;
		private Mock<IDroppedDispatchEmailsService> _dropped;

		[SetUp]
		public void SetUp()
		{
			_department = new Department { DepartmentId = DepartmentId, ManagingUserId = "manager", TimeZone = "Eastern Standard Time" };
			_saved = new List<Call>();
			_messages = new List<Message>();
			_broadcastFailures = 0;
			_broadcastAttempts = 0;
			_onBroadcast = null;
			_failNextSaveAfterRow = false;
			_unreadable = false;
			_sendFailures = 0;
			_sendAttempts = 0;
			_receipts = new MockInboundEmailReceiptsRepository();
			_ledger = new FakeCallEmailUpdatesRepository();
			_ledger.Calls = () => _saved;

			_storedCad = null;
			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetDepartmentIdForDispatchEmailAsync(DispatchCode)).ReturnsAsync(DepartmentId);
			settings.Setup(s => s.GetEmailCallUpdateConfigAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<bool>()))
				.ReturnsAsync((int d, int? format, bool b) => _storedCad ?? (format.HasValue ? EmailCallUpdatePresets.ForFormat(format.Value) : null) ?? new EmailCallUpdateConfig());

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetAllUsersForDepartmentAsync(DepartmentId, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new List<IdentityUser> { new IdentityUser { Id = "member" } });
			departments.Setup(d => d.GetDepartmentEmailSettingsAsync(DepartmentId))
				.ReturnsAsync(new DepartmentCallEmail { DepartmentId = DepartmentId, FormatType = (int)CallEmailTypes.Active911 });
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);

			var factory = new CallEmailFactory();
			var calls = new Mock<ICallsService>();
			calls.Setup(c => c.GetLatest10ActiveCallsByDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Call>());
			calls.Setup(c => c.GetCallTypesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<CallType>());
			calls.Setup(c => c.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new List<DepartmentCallPriority>());
			calls.Setup(c => c.GenerateCallFromEmail(It.IsAny<int>(), It.IsAny<CallEmail>(), It.IsAny<string>(), It.IsAny<List<IdentityUser>>(), It.IsAny<Department>(),
					It.IsAny<List<Call>>(), It.IsAny<List<Unit>>(), It.IsAny<int>(), It.IsAny<List<DepartmentCallPriority>>(), It.IsAny<List<CallType>>()))
				.Returns((int type, CallEmail email, string manager, List<IdentityUser> users, Department department, List<Call> active, List<Unit> units, int priority,
					List<DepartmentCallPriority> priorities, List<CallType> types) => _unreadable
					? Task.FromResult<Call>(null)
					: factory.GenerateCallFromEmailText((CallEmailTypes)type, email, manager, users, department, active, units, priority, priorities, types, Mock.Of<IGeoLocationProvider>()));
			calls.Setup(c => c.SaveCallAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Call call, CancellationToken ct) =>
				{
					if (call.CallId <= 0)
					{
						call.CallId = 900 + _saved.Count;
						_saved.Add(call);
					}

					if (_failNextSaveAfterRow)
					{
						// The call row is in; a dispatch row insert after it failed.
						_failNextSaveAfterRow = false;
						throw new InvalidOperationException("dispatch row insert failed");
					}

					return call;
				});
			calls.Setup(c => c.GetCallByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((int id, bool bypass) => _saved.SingleOrDefault(c => c.CallId == id));
			calls.Setup(c => c.PopulateCallData(It.IsAny<Call>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
					It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync((Call call, bool a, bool b, bool c, bool d, bool e, bool f, bool g, bool h, bool i, bool j) => call);

			var units = new Mock<IUnitsService>();
			units.Setup(u => u.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<Unit>());
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetSelectedUserProfilesAsync(It.IsAny<List<string>>())).ReturnsAsync(new List<UserProfile>());

			_queue = new Mock<IQueueService>();
			_queue.Setup(q => q.EnqueueCallBroadcastAsync(It.IsAny<CallQueueItem>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((CallQueueItem item, CancellationToken ct) =>
				{
					_broadcastAttempts++;
					_onBroadcast?.Invoke();
					if (_broadcastFailures > 0)
					{
						_broadcastFailures--;
						throw new TimeoutException("bus unavailable");
					}

					return true;
				});

			var group = new DepartmentGroup { DepartmentGroupId = 5, DepartmentId = DepartmentId, MessageEmail = MessageCode };
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetGroupByMessageEmailCodeAsync(MessageCode)).ReturnsAsync(group);
			groups.Setup(g => g.GetAllMembersForGroupAndChildGroups(group)).Returns(new List<DepartmentGroupMember> { new DepartmentGroupMember { UserId = "member" } });

			var messages = new Mock<IMessageService>();
			messages.Setup(m => m.SaveMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Message message, CancellationToken ct) =>
				{
					if (message.MessageId <= 0)
					{
						message.MessageId = 500 + _messages.Count;
						_messages.Add(message);
					}

					return message;
				});
			messages.Setup(m => m.GetMessageByIdAsync(It.IsAny<int>())).ReturnsAsync((int id) => _messages.SingleOrDefault(m => m.MessageId == id));
			messages.Setup(m => m.SendMessageAsync(It.IsAny<Message>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((Message message, string sender, int department, bool single, CancellationToken ct) =>
				{
					_sendAttempts++;
					if (_sendFailures > 0)
					{
						_sendFailures--;
						throw new TimeoutException("bus unavailable");
					}

					return true;
				});

			_dropped = new Mock<IDroppedDispatchEmailsService>();
			_dropped.Setup(d => d.RecordAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CallEmailUpdateSources>(), It.IsAny<int>(),
				It.IsAny<DroppedDispatchEmailReasons>(), It.IsAny<CallEmail>())).ReturnsAsync(true);

			_controller = new EmailController(settings.Object, Mock.Of<INumbersService>(), Mock.Of<ILimitsService>(), calls.Object, _queue.Object,
				departments.Object, profiles.Object, Mock.Of<ITextCommandService>(), Mock.Of<IActionLogsService>(), Mock.Of<IUserStateService>(),
				Mock.Of<ICommunicationService>(), Mock.Of<IDistributionListsService>(), Mock.Of<IUsersService>(), Mock.Of<IEmailService>(), groups.Object,
				messages.Object, Mock.Of<IFileService>(), units.Object, Mock.Of<IGeoLocationProvider>(), Mock.Of<ICallDispatchStatusService>(),
				Mock.Of<IDispatchRecommendationService>(), Mock.Of<IFeatureToggleService>(), Mock.Of<Resgrid.Model.AiDispatch.IAiDispatchAdminService>(),
				new InboundEmailReceiptsService(_receipts, TimeProvider.System), Mock.Of<IIntakeService>(), Mock.Of<Resgrid.Model.Providers.IEmailSender>(), Mock.Of<IDispatcherEmailCallService>(),
				new UnreadableAwareEmailCallUpdates(EmailCallUpdateServices.Create(calls.Object, _ledger, () => _storedCad, departments: departments.Object), () => _unreadable), Mock.Of<IEmailCallUnitDispatchService>(), _dropped.Object, Resgrid.Tests.Mocks.AllowingAbuseLimiter.Instance);
		}

		/// <summary>The engine, except that it finds no call while the test marks the email unreadable (the format cannot read it).</summary>
		private sealed class UnreadableAwareEmailCallUpdates : IEmailCallUpdateService
		{
			private readonly IEmailCallUpdateService _inner;
			private readonly Func<bool> _unreadable;

			public UnreadableAwareEmailCallUpdates(IEmailCallUpdateService inner, Func<bool> unreadable)
			{
				_inner = inner;
				_unreadable = unreadable;
			}

			public Task<CallEmailParseResult> ParseAsync(int formatType, CallEmail email, string managingUserId, List<IdentityUser> users, Department department,
				List<Unit> units, int priority, List<DepartmentCallPriority> priorities, List<CallType> callTypes, CancellationToken cancellationToken = default) =>
				_unreadable() ? Task.FromResult<CallEmailParseResult>(null) : _inner.ParseAsync(formatType, email, managingUserId, users, department, units, priority, priorities, callTypes, cancellationToken);

			public Task<EmailCallUpdateResult> ProcessAsync(EmailCallUpdateRequest request, Func<Call, Task<Call>> createCall, CancellationToken cancellationToken = default) =>
				_inner.ProcessAsync(request, createCall, cancellationToken);

			public Task RecordCreatedAsync(EmailCallUpdateRequest request, Call saved, string cadCallId) => _inner.RecordCreatedAsync(request, saved, cadCallId);

			public Task<EmailCallUpdatePreview> PreviewAsync(int departmentId, int formatType, string subject, string body, EmailCallUpdateConfig config = null,
				EmailLabeledFieldsConfig labeledFields = null, CancellationToken cancellationToken = default) =>
				_inner.PreviewAsync(departmentId, formatType, subject, body, config, labeledFields, cancellationToken);
		}

		private static PostmarkInboundMessage Email(string messageId, string to = null)
		{
			return new PostmarkInboundMessage
			{
				MessageID = messageId,
				Subject = "ACTIVE 9-1-1",
				TextBody = Active911Body,
				FromFull = new FromFull { Email = "cad@county.example", Name = "County CAD" },
				ToFull = new List<ToFull> { new ToFull { Email = to ?? DispatchCode + "@" + Resgrid.Config.InboundEmailConfig.DispatchDomain, Name = "Dispatch" } },
				Attachments = new List<Attachment>()
			};
		}

		private Task<int?> ReceiveAsync(PostmarkInboundMessage email) => StatusOf(_controller.Receive(email, CancellationToken.None));

		private static async Task<int?> StatusOf(Task<ActionResult> result) => ((await result) as IStatusCodeActionResult)?.StatusCode;

		[Test]
		public async Task A_redelivered_email_creates_one_call_and_pages_once()
		{
			var id = Guid.NewGuid().ToString();

			(await ReceiveAsync(Email(id))).Should().Be(200, "Postmark counts only a 200 as delivered");
			(await ReceiveAsync(Email(id))).Should().Be(200, "the email was already handled");

			_saved.Should().ContainSingle();
			_broadcastAttempts.Should().Be(1);
			var receipt = _receipts.Find(id);
			receipt.State.Should().Be((int)InboundEmailReceiptStates.Completed);
			receipt.Kind.Should().Be((int)InboundEmailKinds.Dispatch);
			receipt.EntityId.Should().Be(_saved[0].CallId);
			receipt.Deliveries.Should().Be(2);
		}

		[Test]
		public async Task A_retry_after_the_broadcast_failed_pages_the_saved_call_instead_of_creating_another()
		{
			var id = Guid.NewGuid().ToString();
			_broadcastFailures = 1;

			(await ReceiveAsync(Email(id))).Should().Be(400, "the page never went out, so Postmark must try again");
			_receipts.Find(id).State.Should().Be((int)InboundEmailReceiptStates.Saved);
			_receipts.Find(id).ClaimedOn.Should().BeNull("a failed attempt gives its claim back for the next delivery");

			(await ReceiveAsync(Email(id))).Should().Be(200);

			_saved.Should().ContainSingle("the retry finished the first call");
			_broadcastAttempts.Should().Be(2);
			_receipts.Find(id).State.Should().Be((int)InboundEmailReceiptStates.Completed);

			(await ReceiveAsync(Email(id))).Should().Be(200);
			_broadcastAttempts.Should().Be(2);
		}

		[Test]
		public async Task A_retry_after_the_save_failed_part_way_finishes_that_call()
		{
			var id = Guid.NewGuid().ToString();
			_failNextSaveAfterRow = true;

			(await ReceiveAsync(Email(id))).Should().Be(400);
			_receipts.Find(id).EntityId.Should().Be(900, "the call row was written before the failure");
			_broadcastAttempts.Should().Be(0);

			(await ReceiveAsync(Email(id))).Should().Be(200);

			_saved.Should().ContainSingle();
			_broadcastAttempts.Should().Be(1);
		}

		[Test]
		public async Task A_delivery_while_another_attempt_holds_the_email_is_asked_to_come_back()
		{
			var id = Guid.NewGuid().ToString();
			_receipts.Seed(new InboundEmailReceipt
			{
				InboundEmailReceiptId = Guid.NewGuid().ToString(),
				ProviderMessageId = id,
				Kind = (int)InboundEmailKinds.Dispatch,
				State = (int)InboundEmailReceiptStates.Processing,
				Deliveries = 1,
				ReceivedOn = DateTime.UtcNow.AddSeconds(-30),
				ClaimedOn = DateTime.UtcNow.AddSeconds(-30)
			});

			(await ReceiveAsync(Email(id))).Should().Be(409);

			_saved.Should().BeEmpty();
			_broadcastAttempts.Should().Be(0);
		}

		[Test]
		public async Task A_saved_call_closed_before_the_retry_is_not_paged()
		{
			var id = Guid.NewGuid().ToString();
			_broadcastFailures = 1;
			await ReceiveAsync(Email(id));
			_saved[0].State = (int)CallStates.Closed;

			(await ReceiveAsync(Email(id))).Should().Be(200);

			_broadcastAttempts.Should().Be(1, "only the failed first attempt");
			_receipts.Find(id).State.Should().Be((int)InboundEmailReceiptStates.Completed);
		}

		[Test]
		public async Task An_email_the_format_cannot_read_is_refused_so_postmark_stops()
		{
			var id = Guid.NewGuid().ToString();
			_unreadable = true;

			(await ReceiveAsync(Email(id))).Should().Be(403);
			(await ReceiveAsync(Email(id))).Should().Be(200);

			_saved.Should().BeEmpty();
		}

		[Test]
		public async Task A_close_email_the_format_cannot_read_still_closes_the_open_call()
		{
			// Saved CAD update settings: the call ID after "ID", and "CLOSED" closes. An Active911 close page has no "active" in its
			// subject, so the format reads no call from it; the engine must still see it before the 403.
			_storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ID", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody,
				ClosePhrases = "CLOSED", NotifyOnClose = true
			};

			(await ReceiveAsync(Email(Guid.NewGuid().ToString()))).Should().Be(200);
			_saved.Should().ContainSingle();
			_saved[0].State = (int)CallStates.Active;

			_unreadable = true;
			var close = Email(Guid.NewGuid().ToString());
			close.Subject = "CLOSED 9-1-1";
			close.TextBody = "ID: 2026-000777-FIRE";

			(await ReceiveAsync(close)).Should().Be(200, "the close was applied, so Postmark must stop");

			_saved.Should().ContainSingle("a close never creates a call");
			_saved[0].State.Should().Be((int)CallStates.Closed);
			_ledger.Rows.Should().Contain(r => r.CallId == _saved[0].CallId && r.Outcome == (int)CallEmailUpdateOutcomes.Closed);
		}

		[Test]
		public async Task A_call_whose_first_page_failed_still_gets_its_cad_baseline_once()
		{
			_storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ID", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody
			};
			var id = Guid.NewGuid().ToString();
			_broadcastFailures = 1;

			(await ReceiveAsync(Email(id))).Should().Be(400, "the page never went out");
			(await ReceiveAsync(Email(id))).Should().Be(200, "the retry resumes the saved call");

			_saved.Should().ContainSingle();
			_ledger.Rows.Should().ContainSingle(r => r.CallId == _saved[0].CallId && r.Outcome == (int)CallEmailUpdateOutcomes.Created,
				"the baseline is recorded from the call as first saved, even though the engine never saw the create path return, and the resume adds no second one");
			_ledger.Rows.Single().CadCallId.Should().Be("2026-000777-FIRE");
			_ledger.Rows.Single().FieldHashes.Should().NotBeNullOrWhiteSpace("later CAD emails compare against these values");
		}

		[Test]
		public async Task A_call_whose_save_threw_after_its_row_still_gets_its_cad_baseline_once()
		{
			_storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ID", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody
			};
			var id = Guid.NewGuid().ToString();
			_failNextSaveAfterRow = true;

			(await ReceiveAsync(Email(id))).Should().Be(400, "the save threw after the call row was in");
			(await ReceiveAsync(Email(id))).Should().Be(200, "the retry resumes the saved call");

			_saved.Should().ContainSingle();
			_ledger.Rows.Should().ContainSingle(r => r.CallId == _saved[0].CallId && r.Outcome == (int)CallEmailUpdateOutcomes.Created,
				"the call SaveCallAsync left behind gets its baseline before the failure goes to the retry, which resumes without the engine");
			_ledger.Rows.Single().CadCallId.Should().Be("2026-000777-FIRE");
		}

		[Test]
		public async Task A_settings_change_during_a_failed_first_page_does_not_link_the_call_to_another_cad_id()
		{
			_storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ID", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody
			};
			// An administrator switches the ID label to ADDR1 while the first page is failing: the baseline keeps the ID this delivery used.
			_onBroadcast = () => _storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ADDR1", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody
			};
			_broadcastFailures = 1;

			(await ReceiveAsync(Email(Guid.NewGuid().ToString()))).Should().Be(400, "the page never went out");

			_ledger.Rows.Should().ContainSingle(r => r.CallId == _saved[0].CallId && r.Outcome == (int)CallEmailUpdateOutcomes.Created)
				.Which.CadCallId.Should().Be("2026-000777-FIRE", "the ID the engine chose for this delivery, not one read from the changed settings");
		}

		[Test]
		public async Task A_close_email_for_a_call_resgrid_never_had_creates_nothing()
		{
			_storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ID", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody, ClosePhrases = "CLOSED"
			};
			_unreadable = true;
			var close = Email(Guid.NewGuid().ToString());
			close.Subject = "CLOSED 9-1-1";
			close.TextBody = "ID: 2026-999999-FIRE";

			(await ReceiveAsync(close)).Should().Be(200);

			_saved.Should().BeEmpty();
			_ledger.Rows.Should().Contain(r => r.Outcome == (int)CallEmailUpdateOutcomes.CloseUnmatched);
		}

		[Test]
		public async Task An_email_the_format_finds_no_call_in_is_recorded_for_the_department_and_still_refused()
		{
			// Brady Twp. (2026-12-13): an Active911 department's CAD mail had no "active" in its subject, so every email was dropped with
			// a 403 and the department never knew. The answer stays the 403; the department now sees the email on its CAD updates page.
			var id = Guid.NewGuid().ToString();
			_unreadable = true;
			var email = Email(id);
			email.Subject = "Dispatch 9-1-1";

			(await ReceiveAsync(email)).Should().Be(403, "the answer that stops Postmark is unchanged");
			(await ReceiveAsync(email)).Should().Be(200, "the receipt is completed as before, so a redelivery is only acknowledged");

			_saved.Should().BeEmpty();
			_dropped.Verify(d => d.RecordAsync(DepartmentId, null, CallEmailUpdateSources.DispatchAddress, (int)CallEmailTypes.Active911,
				DroppedDispatchEmailReasons.FormatFoundNoCall,
				It.Is<CallEmail>(e => e.Subject == "Dispatch 9-1-1" && e.From == "cad@county.example" && e.MessageId == id && e.TextBody == Active911Body)),
				Times.Once, "recorded once, on the delivery that was turned away");
		}

		[Test]
		public async Task A_dropped_email_record_that_fails_never_changes_the_answer()
		{
			_dropped.Setup(d => d.RecordAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CallEmailUpdateSources>(), It.IsAny<int>(),
				It.IsAny<DroppedDispatchEmailReasons>(), It.IsAny<CallEmail>())).ThrowsAsync(new TimeoutException("database unavailable"));
			var id = Guid.NewGuid().ToString();
			_unreadable = true;

			(await ReceiveAsync(Email(id))).Should().Be(403, "a failed record is never a 400, which Postmark would retry for hours");
			(await ReceiveAsync(Email(id))).Should().Be(200, "the receipt was still completed");
		}

		[Test]
		public async Task An_email_that_becomes_a_call_is_not_recorded_as_dropped()
		{
			(await ReceiveAsync(Email(Guid.NewGuid().ToString()))).Should().Be(200);

			_saved.Should().ContainSingle();
			_dropped.Verify(d => d.RecordAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CallEmailUpdateSources>(), It.IsAny<int>(),
				It.IsAny<DroppedDispatchEmailReasons>(), It.IsAny<CallEmail>()), Times.Never);
		}

		[Test]
		public async Task A_close_the_format_cannot_read_is_not_recorded_as_dropped()
		{
			_storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ID", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody, ClosePhrases = "CLOSED"
			};
			_unreadable = true;
			var close = Email(Guid.NewGuid().ToString());
			close.Subject = "CLOSED 9-1-1";
			close.TextBody = "ID: 2026-999999-FIRE";

			(await ReceiveAsync(close)).Should().Be(200, "the update engine handled it (no open call to close)");

			_dropped.Verify(d => d.RecordAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CallEmailUpdateSources>(), It.IsAny<int>(),
				It.IsAny<DroppedDispatchEmailReasons>(), It.IsAny<CallEmail>()), Times.Never);
		}

		[Test]
		public async Task An_email_to_an_address_no_department_owns_is_not_recorded()
		{
			// Out of scope: there is no department to show it to.
			var email = Email(Guid.NewGuid().ToString(), "nobody@" + Resgrid.Config.InboundEmailConfig.DispatchDomain);

			(await ReceiveAsync(email)).Should().Be(403);

			_dropped.Verify(d => d.RecordAsync(It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CallEmailUpdateSources>(), It.IsAny<int>(),
				It.IsAny<DroppedDispatchEmailReasons>(), It.IsAny<CallEmail>()), Times.Never);
		}

		[Test]
		public async Task An_unreadable_email_that_is_not_a_close_is_still_refused()
		{
			_storedCad = new EmailCallUpdateConfig
			{
				Enabled = true, IdSource = (int)CadCallIdSources.Label, IdLabel = "ID", IdSearchIn = (int)CadCallIdSearchAreas.SubjectThenBody, ClosePhrases = "CLOSED"
			};
			_unreadable = true;

			(await ReceiveAsync(Email(Guid.NewGuid().ToString()))).Should().Be(403);

			_saved.Should().BeEmpty();
			_ledger.Rows.Should().BeEmpty("the engine never saw it");
		}

		[Test]
		public async Task Addresses_no_department_owns_are_refused_so_postmark_stops()
		{
			(await ReceiveAsync(Email(Guid.NewGuid().ToString(), "nobody@" + Resgrid.Config.InboundEmailConfig.DispatchDomain))).Should().Be(403);
			(await ReceiveAsync(Email(Guid.NewGuid().ToString(), "someone@example.com"))).Should().Be(403);

			_receipts.Receipts.Should().BeEmpty("nothing is claimed for an address nobody owns");
		}

		[Test]
		public async Task Without_a_provider_message_id_every_delivery_is_processed_and_the_repeat_updates_the_call()
		{
			(await ReceiveAsync(Email(null))).Should().Be(200);
			(await ReceiveAsync(Email(null))).Should().Be(200);

			// Both deliveries are processed (no receipt to dedupe them), but the second carries the same CAD call ID, so the
			// Active911 format's built-in CAD update behaviour updates the first call instead of creating another.
			_saved.Should().HaveCount(1);
			_receipts.Receipts.Should().BeEmpty();
		}

		[Test]
		public async Task A_group_message_saved_but_not_sent_is_sent_once_by_the_retry()
		{
			var id = Guid.NewGuid().ToString();
			var to = MessageCode + "@" + Resgrid.Config.InboundEmailConfig.GroupMessageDomain;
			_sendFailures = 1;

			(await ReceiveAsync(Email(id, to))).Should().Be(400);
			(await ReceiveAsync(Email(id, to))).Should().Be(200);
			(await ReceiveAsync(Email(id, to))).Should().Be(200);

			_messages.Should().ContainSingle();
			_sendAttempts.Should().Be(2);
			_receipts.Find(id).Kind.Should().Be((int)InboundEmailKinds.GroupMessage);
		}
	}
}
