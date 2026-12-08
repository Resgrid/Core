using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Core;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	public partial class GdprExportProtectedDataTests
	{
		// Workforce Pro SM7: the time and pay section of the member's GDPR export ("time_and_pay.json"). The member's own pay settings, timecards
		// (lines, findings, input lines, history), punches and leave ledger only; private values resolve as time off's reason does (the member's own
		// grant, which the unattended export never has), so a protected department's values are REDACTED and declared in withheld.json.

		private const string PayPeer = "peer-2";
		private const string PayApprover = "boss-3";
		private const string MemberGrant = "member-grant";
		private const string ApproverGrant = "approver-grant";

		private static readonly DateTime PayDay = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);

		/// <summary>Each private Content as an envelope and the plaintext a grant-holding read resolves it to.</summary>
		private static readonly Dictionary<string, string> PaySealed = new Dictionary<string, string>(StringComparer.Ordinal);

		private static string Content(object value, bool sealedContent)
		{
			var json = JsonConvert.SerializeObject(value);
			if (!sealedContent)
				return json;
			var envelope = "rgdp:1:3:" + Convert.ToBase64String(Guid.NewGuid().ToByteArray());
			lock (PaySealed)
				PaySealed[envelope] = json;
			return envelope;
		}

		private static ShiftLogRows PayStore(bool sealedContent)
		{
			var rows = new ShiftLogRows();
			void Add(WorkforceRow row)
			{
				row.DepartmentId = row.DepartmentId == 0 ? DeptId : row.DepartmentId;
				if (row.CreatedOn == default) row.CreatedOn = PayDay;
				rows.All.Add(row);
			}

			Add(new WorkforcePayCode { Id = "pc-ot", Code = "OT", Name = "Overtime", Category = (int)PayCodeCategories.Overtime, Multiplier = 1.5m });
			Add(new WorkforcePayRuleSet { Id = "rs-1", Name = "Kelly 24/48", TimeClockMode = (int)TimeClockModes.RosterWithPunchExtensions });
			Add(new WorkforceAccrualBank { Id = "bank-vac", Name = "Vacation", Code = "VAC", Kind = (int)AccrualBankKinds.Vacation });

			Add(new WorkforcePayMember { Id = "pm-1", UserId = UserId, RuleSetId = "rs-1", CostCenter = "Station 4", ServiceStartDate = new DateTime(2019, 3, 1),
				Content = Content(new WorkforcePayMemberContent { ExternalEmployeeId = "EMP-0042" }, sealedContent), IsProtected = sealedContent });
			Add(new WorkforcePayMember { Id = "pm-peer", UserId = PayPeer, Content = Content(new WorkforcePayMemberContent { ExternalEmployeeId = "PEER-CANARY" }, sealedContent) });

			Add(new WorkforceTimecard
			{
				Id = "tc-1", UserId = UserId, PeriodStart = new DateTime(2026, 10, 19), PeriodEnd = new DateTime(2026, 11, 1), RuleSetId = "rs-1", RuleSetVersion = 3,
				State = (int)TimecardStates.Exported, TotalHours = 98m, RegularHours = 96m, OvertimeHours = 2m, FindingCount = 1,
				SubmittedOn = PayDay, SubmittedByUserId = UserId, ApprovedOn = PayDay, ApprovedByUserId = PayApprover, LockedOn = PayDay, LockedByUserId = PayApprover,
				ExportBatchId = "batch-9", ExportedOn = PayDay.AddHours(4),
				PayLinesJson = JsonConvert.SerializeObject(new[] { new PayLine { Date = new DateTime(2026, 10, 25), PayCodeId = "pc-ot", Category = (int)PayCodeCategories.Overtime, Kind = (int)PayLineKinds.Overtime, Hours = 2m, EntryId = "te-1" } }),
				FindingsJson = JsonConvert.SerializeObject(new[] { new PayFinding { Key = "102:20261025", RuleKind = (int)PayRuleKinds.MinRestBetweenShifts, Severity = (int)PayRuleSeverities.RequireReason,
					Date = new DateTime(2026, 10, 25), Value = 6m, Limit = 8m, Label = "Rest between shifts", Overridden = true, OverriddenByUserId = PayApprover, OverriddenOn = PayDay } }),
				// Stored before 2026-12-08: the estimate under its old name, with the component, employer and loaded totals the export never carries.
				Content = Content(new
				{
					Money = new { Currency = "USD", BaseRate = 30m, GrossPay = 812.5m, PayComponents = 40m, EmployerCost = 60m, LoadedCost = 912.5m },
					Lines = new[] { new { Index = 0, Rate = 45m, Amount = 90m } }
				}, sealedContent),
				IsProtected = sealedContent
			});
			Add(new WorkforceTimecard { Id = "tc-peer", UserId = PayPeer, PeriodStart = new DateTime(2026, 10, 19), PeriodEnd = new DateTime(2026, 11, 1), ExportBatchId = "batch-peer",
				Content = Content(new { Money = new WorkforceTimecardMoney { EstimatedLaborCost = 1234567m } }, sealedContent) });

			Add(new WorkforceTimeEntry { Id = "te-1", TimecardId = "tc-1", UserId = UserId, WorkDate = new DateTime(2026, 10, 25), Hours = 2m, PayCodeId = "pc-ot", Source = (int)TimeEntrySources.Holdover,
				Content = Content(new TimeEntryContent { Note = "Held over on the Main St fire" }, sealedContent), IsProtected = sealedContent });
			Add(new WorkforceTimeEntry { Id = "te-peer", TimecardId = "tc-peer", UserId = PayPeer, WorkDate = new DateTime(2026, 10, 25), Hours = 5m,
				Content = Content(new TimeEntryContent { Note = "PEER-CANARY" }, sealedContent) });

			Add(new WorkforceTimecardEvent { Id = "ev-1", TimecardId = "tc-1", UserId = PayApprover, Kind = (int)TimecardEventKinds.Approved, FromState = (int)TimecardStates.Submitted,
				ToState = (int)TimecardStates.Approved, Content = Content(new { Note = "Looks right" }, sealedContent), IsProtected = sealedContent });
			// The member acted on the peer's card: the row names the member as its actor, but it is the peer's card, so never in the member's export.
			Add(new WorkforceTimecardEvent { Id = "ev-peer", TimecardId = "tc-peer", UserId = UserId, Kind = (int)TimecardEventKinds.Returned, Content = Content(new { Note = "PEER-CANARY" }, sealedContent) });

			Add(new WorkforceTimePunch { Id = "pu-1", UserId = UserId, Kind = (int)TimePunchKinds.In, PunchedOn = PayDay.AddHours(7), Source = (int)TimePunchSources.Supervisor,
				Latitude = 45.52m, Longitude = -122.68m, AccuracyMeters = 12m, GeofenceResult = (int)PunchGeofenceResults.Outside, DistanceMeters = 140m, CreatedBy = PayApprover, Content = Content(new { Note = "Forgot to clock in" }, sealedContent), IsProtected = sealedContent });
			Add(new WorkforceTimePunch { Id = "pu-peer", UserId = PayPeer, PunchedOn = PayDay, Content = Content(new { Note = "PEER-CANARY" }, sealedContent) });

			Add(new WorkforceAccrualEntry { Id = "ac-1", BankId = "bank-vac", UserId = UserId, Kind = (int)AccrualEntryKinds.Accrual, Hours = 8m, EffectiveOn = new DateTime(2026, 10, 1), SourceKind = (int)AccrualSourceKinds.Grant });
			Add(new WorkforceAccrualEntry { Id = "ac-2", BankId = "bank-vac", UserId = UserId, Kind = (int)AccrualEntryKinds.Payout, Hours = -4m, EffectiveOn = new DateTime(2026, 10, 15),
				SourceKind = (int)AccrualSourceKinds.Manual, Content = Content(new AccrualEntryContent { Reason = "Buyback", PayoutAmount = 180m }, sealedContent), IsProtected = sealedContent });
			Add(new WorkforceAccrualEntry { Id = "ac-peer", BankId = "bank-vac", UserId = PayPeer, Kind = (int)AccrualEntryKinds.Adjustment, Hours = 999m, EffectiveOn = new DateTime(2026, 10, 1),
				Content = Content(new AccrualEntryContent { Reason = "PEER-CANARY" }, sealedContent) });
			return rows;
		}

		/// <summary>The protected read as the service behaves: an envelope resolves only for a grant bound to its holder, otherwise REDACTED.</summary>
		private static void PayReads<T>(Mock<IProtectedReadService> read, Exception failure = null) where T : WorkforceRow
		{
			var setup = read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(T Entity, string RowKey)>>(),
				It.IsAny<IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()));
			if (failure != null)
			{
				setup.ThrowsAsync(failure);
				return;
			}
			setup.Callback((int _, IReadOnlyList<(T Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)> fields, string grant, string user, CancellationToken _) =>
				{
					foreach (var row in rows)
						foreach (var field in fields.Values)
						{
							var value = field.Get(row.Entity);
							if (!ProtectedDataEnvelope.HasEnvelopePrefix(value)) continue;
							var bound = grant == MemberGrant && user == UserId || grant == ApproverGrant && user == PayApprover;
							field.Set(row.Entity, bound && PaySealed.TryGetValue(value, out var plaintext) ? plaintext : ProtectedDataEnvelope.RedactionValue);
						}
				})
				.ReturnsAsync(new ProtectedReadResult());
		}

		private static Mock<IProtectedReadService> PayRead(Exception failure = null)
		{
			var read = new Mock<IProtectedReadService>();
			PayReads<WorkforcePayMember>(read, failure);
			PayReads<WorkforceTimecard>(read, failure);
			PayReads<WorkforceTimeEntry>(read, failure);
			PayReads<WorkforceTimecardEvent>(read, failure);
			PayReads<WorkforceTimePunch>(read, failure);
			PayReads<WorkforceAccrualEntry>(read, failure);
			return read;
		}

		private static IProtectedGrantContext PayGrant(string token, string user) =>
			Mock.Of<IProtectedGrantContext>(g => g.GrantToken == token && g.UserId == user && g.IsWorkloadCaller == (user == null));

		private WorkforcePayGdprExportSection PaySection(IWorkforceRowRepository rows, Mock<IProtectedReadService> read, IProtectedGrantContext grant = null)
		{
			_departmentsService.Setup(x => x.GetAllPersonnelNamesForDepartmentAsync(DeptId)).ReturnsAsync(new List<PersonName>
			{
				new PersonName { UserId = UserId, FirstName = "Dana", LastName = "Reed" },
				new PersonName { UserId = PayApprover, FirstName = "Pat", LastName = "Chief" },
				new PersonName { UserId = PayPeer, FirstName = "Sam", LastName = "Other" }
			});
			return new WorkforcePayGdprExportSection(rows, _departmentsService.Object, new Lazy<IProtectedReadService>(() => read.Object), grant ?? PayGrant(null, null));
		}

		private static JObject PayJson(object section) => JObject.Parse(JsonConvert.SerializeObject(section));

		private static void NoPeerRows(string json)
		{
			json.Should().NotContain("PEER-CANARY").And.NotContain("tc-peer").And.NotContain("te-peer").And.NotContain("ev-peer").And.NotContain("pu-peer")
				.And.NotContain("ac-peer").And.NotContain("pm-peer").And.NotContain("batch-peer").And.NotContain("1234567").And.NotContain("rgdp:");
		}

		[Test]
		public async Task Time_and_pay_section_carries_the_members_own_pay_rows_and_never_another_members()
		{
			var read = PayRead();
			var section = PaySection(PayStore(sealedContent: false), read);
			section.EntryName.Should().Be("time_and_pay.json");

			var json = JsonConvert.SerializeObject(await section.BuildAsync(UserId, DeptId));

			NoPeerRows(json);
			var data = JObject.Parse(json);
			data["PayProfile"]["ExternalEmployeeId"].Value<string>().Should().Be("EMP-0042", "the member's own payroll id, as their pay page shows it");
			data["PayProfile"]["RuleSet"].Value<string>().Should().Be("Kelly 24/48");
			data["PayProfile"]["TimeClockMode"].Value<string>().Should().Be("RosterWithPunchExtensions");
			data["PayProfile"]["CostCenter"].Value<string>().Should().Be("Station 4");

			var card = data["Timecards"].Should().ContainSingle().Subject;
			card["TimecardId"].Value<string>().Should().Be("tc-1");
			card["State"].Value<string>().Should().Be("Exported");
			card["RuleSet"].Value<string>().Should().Be("Kelly 24/48");
			card["OvertimeHours"].Value<decimal>().Should().Be(2m);
			card["SubmittedBy"].Value<string>().Should().Be("Dana Reed");
			card["ApprovedBy"].Value<string>().Should().Be("Pat Chief", "people are named as the timecard page names them");
			card["Money"]["EstimatedLaborCost"].Value<decimal>().Should().Be(812.5m, "read from the estimate's old name");
			card["Money"]["BaseRate"].Value<decimal>().Should().Be(30m);
			((JObject)card["Money"]).Properties().Select(p => p.Name).Should().BeEquivalentTo(new[] { "Currency", "BaseRate", "EstimatedLaborCost" },
				"the export carries the estimate and the base rate only: never gross pay, pay components, employer or loaded cost");
			card["Lines"][0]["PayCode"].Value<string>().Should().Be("OT");
			card["Lines"][0]["Kind"].Value<string>().Should().Be("Overtime");
			card["Lines"][0]["Rate"].Value<decimal>().Should().Be(45m);
			card["Lines"][0]["EstimatedCost"].Value<decimal>().Should().Be(90m);
			((JObject)card["Lines"][0]).Property("Amount").Should().BeNull();
			card["Findings"][0]["Rule"].Value<string>().Should().Be("MinRestBetweenShifts");
			card["Findings"][0]["OverriddenBy"].Value<string>().Should().Be("Pat Chief");
			var entry = card["Entries"].Should().ContainSingle().Subject;
			entry["PayCodeName"].Value<string>().Should().Be("Overtime");
			entry["Source"].Value<string>().Should().Be("Holdover");
			entry["Note"].Value<string>().Should().Be("Held over on the Main St fire");
			var history = card["History"].Should().ContainSingle("the member's own card's history only, not the peer card the member acted on").Subject;
			history["Kind"].Value<string>().Should().Be("Approved");
			history["ToState"].Value<string>().Should().Be("Approved");
			history["By"].Value<string>().Should().Be("Pat Chief");
			history["Note"].Value<string>().Should().Be("Looks right");

			var punch = data["Punches"].Should().ContainSingle().Subject;
			punch["Latitude"].Value<decimal>().Should().Be(45.52m);
			punch["Source"].Value<string>().Should().Be("Supervisor");
			punch["GeofenceResult"].Value<string>().Should().Be("Outside");
			punch["DistanceMeters"].Value<decimal>().Should().Be(140m);
			punch["RecordedBy"].Value<string>().Should().Be("Pat Chief");
			punch["Note"].Value<string>().Should().Be("Forgot to clock in");

			var balance = data["LeaveBalances"].Should().ContainSingle().Subject;
			balance["Bank"].Value<string>().Should().Be("Vacation");
			balance["Hours"].Value<decimal>().Should().Be(4m, "8 earned less the 4 paid out; the peer's 999 is not theirs");
			data["LeaveLedger"].Should().HaveCount(2);
			data["LeaveLedger"][1]["Reason"].Value<string>().Should().Be("Buyback");
			data["LeaveLedger"][1]["PayoutAmount"].Value<decimal>().Should().Be(180m);

			var batch = data["PayrollExportBatches"].Should().ContainSingle().Subject;
			batch["BatchId"].Value<string>().Should().Be("batch-9");
			batch["PeriodStart"].Value<DateTime>().Should().Be(new DateTime(2026, 10, 19));
			((JObject)batch).Properties().Select(p => p.Name).Should().BeEquivalentTo(new[] { "BatchId", "ExportedOn", "PeriodStart", "PeriodEnd" }, "never the batch file");
			data["NotRead"].Should().BeEmpty();
			read.Invocations.Should().BeEmpty("nothing was sealed, so nothing is sent to the protected read");
		}

		[Test]
		public async Task Time_and_pay_private_values_stay_redacted_without_the_members_own_grant()
		{
			foreach (var grant in new[] { PayGrant(null, null), PayGrant(ApproverGrant, PayApprover) })
			{
				var read = PayRead();
				var json = JsonConvert.SerializeObject(await PaySection(PayStore(sealedContent: true), read, grant).BuildAsync(UserId, DeptId));

				NoPeerRows(json);
				var data = JObject.Parse(json);
				data["PayProfile"]["ExternalEmployeeId"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				data["PayProfile"]["CostCenter"].Value<string>().Should().Be("Station 4", "operational values are not protected");
				var card = data["Timecards"].Single();
				card["Money"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				card["Lines"][0]["Rate"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				card["Lines"][0]["Hours"].Value<decimal>().Should().Be(2m);
				card["Entries"][0]["Note"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				card["Entries"][0]["Amount"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				card["History"][0]["Note"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				data["Punches"][0]["Note"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				data["Punches"][0]["Latitude"].Value<decimal>().Should().Be(45.52m, "personnel locations are operational");
				data["LeaveLedger"][1]["Reason"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
				data["LeaveBalances"][0]["Hours"].Value<decimal>().Should().Be(4m, "balances are hours, never protected");
				json.Should().NotContain("EMP-0042").And.NotContain("Buyback").And.NotContain("Looks right");
				read.Invocations.Select(i => (string)i.Arguments[3]).Should().OnlyContain(token => token == null, "another member's grant is never presented for the member's export");
			}
		}

		[Test]
		public async Task Time_and_pay_private_values_resolve_under_the_members_own_grant()
		{
			var read = PayRead();
			var data = PayJson(await PaySection(PayStore(sealedContent: true), read, PayGrant(MemberGrant, UserId)).BuildAsync(UserId, DeptId));

			NoPeerRows(data.ToString());
			data["PayProfile"]["ExternalEmployeeId"].Value<string>().Should().Be("EMP-0042");
			data["Timecards"][0]["Money"]["EstimatedLaborCost"].Value<decimal>().Should().Be(812.5m);
			data["Timecards"][0]["Entries"][0]["Note"].Value<string>().Should().Be("Held over on the Main St fire");
			data["Timecards"][0]["History"][0]["Note"].Value<string>().Should().Be("Looks right");
			data["LeaveLedger"][1]["PayoutAmount"].Value<decimal>().Should().Be(180m);
		}

		[Test]
		public async Task Time_and_pay_a_failed_protected_read_withholds_and_never_writes_ciphertext()
		{
			var read = PayRead(new InvalidOperationException("broker unavailable"));

			var json = JsonConvert.SerializeObject(await PaySection(PayStore(sealedContent: true), read, PayGrant(MemberGrant, UserId)).BuildAsync(UserId, DeptId));

			json.Should().NotContain("rgdp:");
			var data = JObject.Parse(json);
			data["PayProfile"]["ExternalEmployeeId"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
			data["Timecards"][0]["Entries"][0]["Note"].Value<string>().Should().Be(ProtectedDataEnvelope.RedactionValue);
			data["Timecards"][0]["TotalHours"].Value<decimal>().Should().Be(98m);
		}

		[Test]
		public async Task Time_and_pay_section_is_empty_when_the_member_has_no_pay_data()
		{
			var section = PaySection(PayStore(sealedContent: false), PayRead());

			(await section.BuildAsync("nobody", DeptId)).Should().BeOfType<List<object>>().Which.Should().BeEmpty();
			(await section.BuildAsync(UserId, 999)).Should().BeOfType<List<object>>().Which.Should().BeEmpty("another department's rows are never the member's");
			(await section.BuildAsync(UserId, DeptId)).Should().NotBeOfType<List<object>>();
		}

		[Test]
		public async Task Time_and_pay_a_failed_read_is_named_and_the_rest_still_exports()
		{
			var store = PayStore(sealedContent: false);
			var rows = new Mock<IWorkforceRowRepository>();
			void Pass<T>() where T : WorkforceRow =>
				rows.Setup(r => r.ListAsync<T>(It.IsAny<int>(), It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
					.Returns((int department, object filter, int skip, int take, bool newestFirst) => store.ListAsync<T>(department, filter, skip, take, newestFirst));
			Pass<WorkforcePayMember>();
			Pass<WorkforceTimecard>();
			Pass<WorkforceAccrualEntry>();
			Pass<WorkforceTimeEntry>();
			Pass<WorkforceTimecardEvent>();
			Pass<WorkforcePayCode>();
			Pass<WorkforcePayRuleSet>();
			Pass<WorkforceAccrualBank>();
			rows.Setup(r => r.ListAsync<WorkforceTimePunch>(It.IsAny<int>(), It.IsAny<object>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
				.ThrowsAsync(new TimeoutException("punch read timed out"));

			var data = PayJson(await PaySection(rows.Object, PayRead()).BuildAsync(UserId, DeptId));

			data["NotRead"].Values<string>().Should().Equal("Punches");
			data["Punches"].Should().BeEmpty();
			data["Timecards"].Should().ContainSingle();
			data["LeaveLedger"].Should().HaveCount(2);
		}

		[Test]
		public async Task Time_and_pay_section_is_written_into_the_archive_and_its_withheld_values_are_declared()
		{
			var checklistReminders = new Mock<IChecklistReminderRepository>();
			checklistReminders.SetReturnsDefault(Task.FromResult(new List<ChecklistReminder>()));
			var section = PaySection(PayStore(sealedContent: true), PayRead());
			_service = new GdprDataExportService(_repository.Object, _userProfileService.Object,
				_memberSensitiveDataService.Object, _emergencyContactService.Object, _usersService.Object,
				_departmentsService.Object, _departmentGroupsService.Object, _personnelRolesService.Object,
				_actionLogsService.Object, _messageService.Object, _certificationService.Object,
				_trainingService.Object, _shiftsService.Object, _emailService.Object, new ChecklistWorkflowTests.MemoryStore(),
				new Lazy<IReadinessHistoryProtectionService>(() => new ReadinessHistoryProtectionService(Mock.Of<IProtectedWriteService>(), Mock.Of<IDepartmentDataProtectionService>())),
				checklistReminders.Object, EmptyWorkOrders(), EmptyInventory(), EmptyMaintenance(), Mock.Of<IMemberWellnessService>(), Mock.Of<ILearningRecordService>(),
				Mock.Of<IMemberHealthService>(), new IGdprExportSection[] { section });

			var files = await RunExportAsync();

			files.Should().ContainKey("time_and_pay.json");
			files["time_and_pay.json"].Should().Contain("Kelly 24/48").And.NotContain("rgdp:").And.NotContain("PEER-CANARY");
			var manifest = JObject.Parse(files["withheld.json"]);
			manifest["entries"]["time_and_pay.json"]["fields"].Values<string>().Should().Contain(new[] { "PayProfile.ExternalEmployeeId", "Timecards[].Money", "Timecards[].Entries[].Note" });
		}

		[Test]
		public void Time_and_pay_section_is_registered_in_the_container()
		{
			var registry = Bootstrapper.GetKernel().ComponentRegistry;

			registry.RegistrationsFor(new TypedService(typeof(IGdprExportSection))).Select(r => r.Activator.LimitType).Should().Contain(typeof(WorkforcePayGdprExportSection));
		}
	}
}
