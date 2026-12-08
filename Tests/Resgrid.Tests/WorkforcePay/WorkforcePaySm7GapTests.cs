using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>
	/// SM7 gap closure (shifts plan SM7, §4.12-§4.15, §12.5): the XLSX payroll file, workflow delivery of the payroll file behind an egress
	/// acknowledgement, LMS class hours onto an open timecard, timecard approval through the approval chain engine, the R16 volunteer checks and
	/// the time clock geofence and kiosk codes. Runs on the round 2 harness (same fixture, partial class).
	/// </summary>
	public partial class WorkforcePayRound2FixTests
	{
		// ---------------------------------------------------------------- XLSX

		private static List<List<(string Text, decimal? Number)>> Cells() => new List<List<(string, decimal?)>>
		{
			new List<(string, decimal?)> { ("Employee", null), ("Hours", null) },
			new List<(string, decimal?)> { ("=SUM(A1:A9)", null), (null, 8.25m) },
			new List<(string, decimal?)> { ("Zoë <&> \"Q\"", null), (null, -1.5m) }
		};

		[Test]
		public void Xlsx_SameCellsGiveTheSameBytes_TextNeverBecomesAFormula()
		{
			var first = XlsxSheetWriter.Write("Payroll", Cells());
			var second = XlsxSheetWriter.Write("Payroll", Cells());

			first.Should().Equal(second, "the workbook is deterministic, so its checksum is stable");
			using var zip = new ZipArchive(new MemoryStream(first), ZipArchiveMode.Read);
			zip.Entries.Select(e => e.FullName).Should().Equal("[Content_Types].xml", "_rels/.rels", "xl/workbook.xml", "xl/_rels/workbook.xml.rels", "xl/worksheets/sheet1.xml");
			string sheet;
			using (var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml").Open(), Encoding.UTF8)) sheet = reader.ReadToEnd();
			sheet.Should().Contain("<c r=\"A2\" t=\"inlineStr\"><is><t xml:space=\"preserve\">=SUM(A1:A9)</t></is></c>");
			sheet.Should().NotContain("<f>");
			sheet.Should().Contain("<c r=\"B2\"><v>8.25</v></c>").And.Contain("<v>-1.5</v>");
			sheet.Should().Contain("Zoë &lt;&amp;&gt; &quot;Q&quot;");
		}

		[Test]
		public void Xlsx_ColumnNames()
		{
			XlsxSheetWriter.Column(0).Should().Be("A");
			XlsxSheetWriter.Column(25).Should().Be("Z");
			XlsxSheetWriter.Column(26).Should().Be("AA");
			XlsxSheetWriter.Column(701).Should().Be("ZZ");
			XlsxSheetWriter.Column(702).Should().Be("AAA");
		}

		[Test]
		public void Xlsx_StoredContentRoundTrips_AndTheChecksumIsOfTheFileBytes()
		{
			var layout = PayrollExportLayout.From(PayrollExportPresets.Create(PayrollExportPresets.CsvPerDay, "Payroll"), PayrollExportFormats.Xlsx);
			var rows = new[]
			{
				new PayrollExportRow { EmployeeId = "E1", FirstName = "Ana", LastName = "Zeller", TimecardId = "tc1", PeriodStart = Mon, PeriodEnd = Mon.AddDays(6), WorkDate = Mon, PayCode = "REG", PayCodeName = "Regular", Hours = 8m }
			};

			var file = PayrollExportFormatter.RenderFile(layout, rows);
			var stored = PayrollExportFormatter.StoredContent(PayrollExportFormats.Xlsx, file);

			PayrollExportFormatter.RenderFile(layout, rows).Should().Equal(file);
			PayrollExportFormatter.FileBytes(PayrollExportFormatter.XlsxContentType, stored).Should().Equal(file);
			PayrollExportFormatter.Checksum(PayrollExportFormatter.FileBytes(PayrollExportFormatter.XlsxContentType, stored)).Should().Be(PayrollExportFormatter.Checksum(file));
			file.Take(2).Should().Equal(new byte[] { (byte)'P', (byte)'K' }, "an XLSX file is a zip package");
		}

		// ---------------------------------------------------------------- workflow delivery (egress acknowledgement)

		[Test]
		public void Workflow_PayrollAttachmentFlag_IsAJsonTrueOnly()
		{
			WorkflowService.ReadPayrollExportAttachment("{\"payrollExportAttachment\": true}").Should().BeTrue();
			WorkflowService.ReadPayrollExportAttachment("{\"PayrollExportAttachment\": true, \"to\": \"x\"}").Should().BeTrue();
			WorkflowService.ReadPayrollExportAttachment("{\"payrollExportAttachment\": \"true\"}").Should().BeFalse("a template expression renders a string, never the saved flag");
			WorkflowService.ReadPayrollExportAttachment("{\"payrollExportAttachment\": false}").Should().BeFalse();
			WorkflowService.ReadPayrollExportAttachment("not json").Should().BeFalse();
			WorkflowService.ReadPayrollExportAttachment(null).Should().BeFalse();
			WorkflowService.ReadPayrollExportBatchId("{\"ExportBatchId\":\"b-1\",\"Change\":7}").Should().Be("b-1");
			WorkflowService.ReadPayrollExportBatchId("{\"TimecardId\":\"t\"}").Should().BeNull();
		}

		[Test]
		public async Task Workflow_PayrollRule_NeedsExportPayroll_WhenTheStepSendsTheFile()
		{
			var payroll = new Mock<IPayrollExportWorkflowAttachments>();
			payroll.Setup(p => p.CanAttachPayrollExportAsync(Dept, "exporter")).ReturnsAsync(true);

			(await WorkflowPayrollAttachmentRule.CheckStepAsync(payroll.Object, Dept, "{\"to\":\"a@b.c\"}", "anyone")).Should().BeNull();
			(await WorkflowPayrollAttachmentRule.CheckStepAsync(payroll.Object, Dept, "{\"payrollExportAttachment\":true}", "exporter")).Should().BeNull();
			(await WorkflowPayrollAttachmentRule.CheckStepAsync(payroll.Object, Dept, "{\"payrollExportAttachment\":true}", "anyone"))
				.Should().Be(WorkflowPayrollAttachmentRule.ExportPayrollRequired);
			(await WorkflowPayrollAttachmentRule.CheckStepAsync(null, Dept, "{\"payrollExportAttachment\":true}", "exporter"))
				.Should().Be(WorkflowPayrollAttachmentRule.ExportPayrollRequired, "without the payroll service the rule fails closed");
		}

		private (WorkforcePayrollExportProfile Profile, WorkforcePayrollExportBatch Batch, byte[] File) ExportedBatch(bool acknowledged)
		{
			var profile = Add(PayrollExportPresets.Create(PayrollExportPresets.CsvPerDay, "Payroll"));
			profile.Id = "profile-1"; profile.Version = 3; profile.Revision = 1;
			if (acknowledged) { profile.EgressAcknowledgedOn = Mon; profile.EgressAcknowledgedByUserId = Admin; }
			var file = Encoding.UTF8.GetBytes("Employee,Hours\nE1,8\n");
			var batch = Add(new WorkforcePayrollExportBatch
			{
				Id = "batch-1", ProfileId = profile.Id, ProfileVersion = 3, ProfileName = "Payroll", PayCalendarId = Cal1, PeriodStart = Mon, PeriodEnd = Mon.AddDays(6),
				FileName = "payroll.csv", ContentType = PayrollExportFormatter.ContentType(PayrollExportFormats.Csv), Checksum = PayrollExportFormatter.Checksum(file),
				Content = PayrollExportFormatter.StoredContent(PayrollExportFormats.Csv, file)
			});
			return (profile, batch, file);
		}

		[Test]
		public async Task Delivery_WithoutTheEgressAcknowledgement_TheFileIsNotSent()
		{
			Seed();
			ExportedBatch(acknowledged: false);

			Func<Task> send = () => Service().ResolvePayrollExportForWorkflowAsync(Dept, "batch-1", "run-1");

			(await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("not acknowledged");
		}

		[Test]
		public async Task Delivery_Acknowledged_SendsTheStoredFile_AndAuditsIt()
		{
			Seed();
			var (_, _, file) = ExportedBatch(acknowledged: true);

			var attachment = await Service().ResolvePayrollExportForWorkflowAsync(Dept, "batch-1", "run-1");

			attachment.Data.Should().Equal(file);
			attachment.FileName.Should().Be("payroll.csv");
			attachment.ExportRunId.Should().Be("batch-1");
			_audits.Should().Contain(a => a.LogType == (int)AuditLogTypes.WorkforcePayrollExportDownloaded && a.Data.Contains("run-1") && a.Data.Contains("workflow"));
		}

		[Test]
		public async Task Delivery_ABatchFromAnOlderLayout_IsNotCoveredByANewerAcknowledgement()
		{
			Seed();
			var (profile, _, _) = ExportedBatch(acknowledged: true);
			profile.Version = 4;

			Func<Task> send = () => Service().ResolvePayrollExportForWorkflowAsync(Dept, "batch-1", "run-1");

			await send.Should().ThrowAsync<InvalidOperationException>();
		}

		[Test]
		public async Task Delivery_AFileThatNoLongerMatchesItsChecksum_IsNotSent()
		{
			Seed();
			var (_, batch, _) = ExportedBatch(acknowledged: true);
			batch.Checksum = PayrollExportFormatter.Checksum("something else");

			Func<Task> send = () => Service().ResolvePayrollExportForWorkflowAsync(Dept, "batch-1", "run-1");

			(await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("checksum");
		}

		[Test]
		public async Task Egress_ALayoutChangeClearsTheAcknowledgement_ANameChangeDoesNot()
		{
			Seed();
			var (profile, _, _) = ExportedBatch(acknowledged: false);
			WorkforcePayrollExportProfile Copy(WorkforcePayrollExportProfile p, string name) => new WorkforcePayrollExportProfile
			{
				Id = p.Id, Name = name, Format = p.Format, Grouping = p.Grouping, IncludeHeader = p.IncludeHeader, DateFormat = p.DateFormat, DecimalPlaces = p.DecimalPlaces,
				ColumnsJson = p.ColumnsJson, PayCodeMapJson = p.PayCodeMapJson, PresetKey = p.PresetKey, IncludeAmounts = p.IncludeAmounts, Revision = p.Revision
			};
			// One save first stores the layout in its saved form; the acknowledgement is given for that layout.
			var stored = await Service().SaveExportProfileAsync(As(Admin), Copy(profile, "Payroll"));
			stored = await Service().SetExportEgressAcknowledgementAsync(As(Admin), stored.Id, true, stored.Revision);
			stored.EgressAcknowledgedOn.Should().NotBeNull();

			var renamed = await Service().SaveExportProfileAsync(As(Admin), Copy(stored, "Renamed"));
			renamed.EgressAcknowledgedOn.Should().NotBeNull();
			renamed.Version.Should().Be(stored.Version);

			var reformatted = await Service().SaveExportProfileAsync(As(Admin), new WorkforcePayrollExportProfile
			{
				Id = profile.Id, Name = "Renamed", Format = (int)PayrollExportFormats.Xlsx, Grouping = renamed.Grouping, IncludeHeader = renamed.IncludeHeader,
				DateFormat = renamed.DateFormat, DecimalPlaces = renamed.DecimalPlaces, ColumnsJson = renamed.ColumnsJson, PayCodeMapJson = renamed.PayCodeMapJson,
				PresetKey = renamed.PresetKey, IncludeAmounts = renamed.IncludeAmounts, Revision = renamed.Revision
			});
			reformatted.EgressAcknowledgedOn.Should().BeNull();
			reformatted.EgressAcknowledgedByUserId.Should().BeNull();
			reformatted.Version.Should().BeGreaterThan(renamed.Version);
		}

		[Test]
		public async Task Egress_OnlyAnExportPayrollHolderAcknowledges()
		{
			Seed();
			var (profile, _, _) = ExportedBatch(acknowledged: false);
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ExportPayroll))
				.ReturnsAsync(new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ExportPayroll, Action = (int)PermissionActions.DepartmentAdminsOnly });

			(await Refused(() => Service().SetExportEgressAcknowledgementAsync(As(Member), profile.Id, true, 0))).StatusCode.Should().Be(403);

			var saved = await Service().SetExportEgressAcknowledgementAsync(As(Admin), profile.Id, true, 0);
			saved.EgressAcknowledgedOn.Should().NotBeNull();
			saved.EgressAcknowledgedByUserId.Should().Be(Admin);
			(await Service().SetExportEgressAcknowledgementAsync(As(Admin), profile.Id, false, 0)).EgressAcknowledgedOn.Should().BeNull();
		}

		// ---------------------------------------------------------------- LMS class hours (R-C10)

		private void TrainingCode() => Add(new WorkforcePayCode
		{
			Id = "code-trn", Code = "TRN", Name = "Training", Category = (int)PayCodeCategories.Training, Basis = (int)PayCodeBases.Hourly, Multiplier = 1m,
			CostingPayCode = (int)Resgrid.Model.Workforce.PayCodes.Regular, CountsAsHoursWorked = true, IsPaid = true, SortOrder = 3, Revision = 1
		});

		private static TrainingTimeOffer Class(DateTime day, string refId = "class-9") => new TrainingTimeOffer
		{
			DepartmentId = Dept, UserId = Member, StartUtc = day.Date.AddHours(18), EndUtc = day.Date.AddHours(21), Hours = 3m, Title = "Pump ops", SourceKind = 1, SourceRefId = refId
		};

		[Test]
		public async Task Training_ClassHoursLandOnTheOpenCard_Once()
		{
			Seed();
			TrainingCode();
			var card = await MemberCardAsync(Mon.AddDays(1));

			(await Service().OfferAsync(Class(Mon.AddDays(2)))).Should().BeTrue();
			(await Service().OfferAsync(Class(Mon.AddDays(2)))).Should().BeTrue("a repeated offer for the same class is already on the card");

			var lines = EntriesOf(card).Where(e => e.SourceRef == WorkforcePayService.TrainingRef(Class(Mon))).ToList();
			lines.Should().ContainSingle();
			lines[0].Source.Should().Be((int)TimeEntrySources.Training);
			lines[0].PayCodeId.Should().Be("code-trn");
			lines[0].Hours.Should().Be(3m);
			lines[0].WorkDate.Should().Be(Mon.AddDays(2));
		}

		[Test]
		public async Task Training_ASubmittedCardTakesNoClassHours()
		{
			Seed();
			TrainingCode();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().SubmitTimecardAsync(As(Member), card.Id, 0);

			(await Service().OfferAsync(Class(Mon.AddDays(2)))).Should().BeFalse();
			EntriesOf(card).Should().NotContain(e => e.Source == (int)TimeEntrySources.Training);
		}

		[Test]
		public async Task Training_AMemberWithoutASeat_IsNotOffered()
		{
			Seed();
			TrainingCode();
			var offer = Class(Mon.AddDays(2));
			offer.UserId = "unseated-user";

			(await Service().OfferAsync(offer)).Should().BeFalse();
		}

		// ---------------------------------------------------------------- timecard approval through the approval chain

		private Mock<IApprovalChainService> UseChain()
		{
			var chains = new Mock<IApprovalChainService>();
			chains.Setup(c => c.IsKindAvailableAsync(Dept, SignatureSubjectKinds.TimecardApproval)).ReturnsAsync(true);
			chains.Setup(c => c.GetActiveChainAsync(Dept, SignatureSubjectKinds.TimecardApproval))
				.ReturnsAsync(new ApprovalChainDefinition { Chain = new ApprovalChain { ApprovalChainId = 3, DepartmentId = Dept, SubjectKind = (int)SignatureSubjectKinds.TimecardApproval, IsActive = true } });
			chains.Setup(c => c.SubmitAsync(It.IsAny<ApprovalSubmitInput>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ApprovalSubmitInput input, CancellationToken _) => ApprovalResult.Of(new ApprovalRequest { ApprovalRequestId = 77, DepartmentId = Dept, SubjectId = input.SubjectId }));
			return chains;
		}

		private WorkforcePayService ChainService(Mock<IApprovalChainService> chains) => new WorkforcePayService(_rows, _workforcePro.Object, _flags.Object, _permissions.Object,
			_departments.Object, _groups.Object, _roles.Object, _profiles.Object, _staffing.Object, _compensation.Object, _uow.Object, _audit.Object, _events.Object,
			new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object), new Lazy<ITimeOffService>(() => _timeOff.Object),
			new Lazy<IWorkforceService>(() => _workforce.Object), new Lazy<IBusinessOperationsAccessService>(() => _businessOps.Object), _profileRows.Object, _outbox.Object, _clock,
			null, new Lazy<IApprovalChainService>(() => chains.Object));

		[Test]
		public async Task Chain_SubmitLinksTheRequest_AndDirectApprovalIsRefused()
		{
			Seed();
			var chains = UseChain();
			var card = await MemberCardAsync(Mon.AddDays(1));

			await ChainService(chains).SubmitTimecardAsync(As(Member), card.Id, 0);

			CardOf(Member).ApprovalRequestId.Should().Be(77);
			(await Refused(() => ChainService(chains).ApproveTimecardAsync(As(Admin), card.Id, 0))).Code.Should().Be("ApprovalChainDecides");
			(await Refused(() => ChainService(chains).ApproveTimecardAsync(As(Admin), card.Id, 0))).StatusCode.Should().Be(409);
		}

		[Test]
		public async Task Chain_ApprovedContentApproves_ChangedContentDoesNot()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().SubmitTimecardAsync(As(Member), card.Id, 0);
			var submitted = CardOf(Member);
			var approval = new ApprovalRequest { ApprovalRequestId = 9, DepartmentId = Dept, SubjectKind = (int)SignatureSubjectKinds.TimecardApproval, SubjectId = card.Id, ContentSha256 = WorkforcePayService.TimecardApprovalHash(submitted) };

			var stale = new ApprovalRequest { ApprovalRequestId = 9, DepartmentId = Dept, SubjectKind = (int)SignatureSubjectKinds.TimecardApproval, SubjectId = card.Id, ContentSha256 = new string('0', 64) };
			Func<Task> wrongContent = () => Service().OnTimecardChainApprovedAsync(stale, Admin);
			await wrongContent.Should().ThrowAsync<InvalidOperationException>();
			CardOf(Member).State.Should().Be((int)TimecardStates.Submitted);

			await Service().OnTimecardChainApprovedAsync(approval, Admin);

			var approved = CardOf(Member);
			approved.State.Should().Be((int)TimecardStates.Approved);
			approved.ApprovedByUserId.Should().Be(Admin);
			approved.ApprovalRequestId.Should().Be(9);
		}

		[Test]
		public async Task Chain_RejectedReturnsTheCardToTheMember()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().SubmitTimecardAsync(As(Member), card.Id, 0);

			await Service().OnTimecardChainRejectedAsync(new ApprovalRequest { ApprovalRequestId = 9, DepartmentId = Dept, SubjectKind = (int)SignatureSubjectKinds.TimecardApproval, SubjectId = card.Id }, Admin, "Missing Tuesday");

			var returned = CardOf(Member);
			returned.State.Should().Be((int)TimecardStates.Open);
			returned.ApprovalRequestId.Should().BeNull();
		}

		[Test]
		public void Chain_EachSubmissionHasItsOwnContentHash()
		{
			var card = new WorkforceTimecard { Id = "tc", UserId = Member, PeriodStart = Mon, PeriodEnd = Mon.AddDays(6), SubmittedOn = Mon.AddDays(5), TotalHours = 40m };
			var first = WorkforcePayService.TimecardApprovalHash(card);
			card.SubmittedOn = Mon.AddDays(6);

			WorkforcePayService.TimecardApprovalHash(card).Should().NotBe(first, "a resubmission is new content, so the chain never refuses it as unchanged");
		}

		// ---------------------------------------------------------------- a locked card keeps what it was approved with

		[Test]
		public async Task LockedCard_IsUnchangedByALaterRuleSetChange()
		{
			Seed();
			var card = await MemberCardAsync(Mon.AddDays(1));
			await Service().ApproveTimecardAsync(As(Admin), card.Id, 0);
			(await Service().LockPeriodAsync(As(Admin), Cal1, Mon)).Should().Be(1);
			var locked = CardOf(Member);
			var before = (locked.State, locked.RuleSetVersion, locked.TotalHours, locked.RegularHours, locked.OvertimeHours, locked.PayLinesJson, locked.Revision);
			locked.State.Should().Be((int)TimecardStates.Locked);

			// Overtime after one hour, effective for the whole period: an open card would reprice; the locked one does not.
			var rs = _rows.Of<WorkforcePayRuleSet>().Single();
			await Service().SaveRuleSetAsync(As(Admin), new WorkforcePayRuleSet
			{
				Id = rs.Id, Name = rs.Name, EffectiveFrom = rs.EffectiveFrom, PayCalendarId = rs.PayCalendarId, WorkPeriodDays = rs.WorkPeriodDays,
				WorkPeriodAnchor = rs.WorkPeriodAnchor, TimeClockMode = rs.TimeClockMode, IsDefault = rs.IsDefault, Priority = rs.Priority,
				RulesJson = JsonConvert.SerializeObject(new[] { new PayRuleDefinition { Kind = (int)PayRuleKinds.WorkPeriodOvertime, Hours = 1m } }), RegularPayCodeId = rs.RegularPayCodeId, OvertimePayCodeId = rs.OvertimePayCodeId, Revision = rs.Revision
			});
			_rows.Of<WorkforcePayRuleSet>().Single().Version.Should().BeGreaterThan(1, "the rule change is a new version");
			await Service().SweepAsync(Dept, _clock.GetUtcNow().UtcDateTime);
			await Service().GetTimecardAsync(As(Admin), card.Id);

			var after = CardOf(Member);
			(after.State, after.RuleSetVersion, after.TotalHours, after.RegularHours, after.OvertimeHours, after.PayLinesJson, after.Revision).Should().Be(before);
		}

		// ---------------------------------------------------------------- R16 volunteer checks

		private static PayLine Line(DateTime day, int source, int category, decimal hours) =>
			new PayLine { Date = day, Source = source, Category = category, Hours = hours, Kind = (int)PayLineKinds.Coded, Counted = true };

		[Test]
		public void R16_NominalFee_FlagsPerCallPayAboveTheShareOfTheReferencePay()
		{
			var period = new PayPeriod(Mon, Mon.AddDays(6));
			var rules = new List<PayRuleDefinition> { new PayRuleDefinition { Kind = (int)PayRuleKinds.NominalFeeCeiling, ReferenceAmount = 1000m, Enabled = true } };
			var lines = new List<PayLine> { Line(Mon, (int)TimeEntrySources.CallResponse, (int)PayCodeCategories.PerCall, 0m) };

			var under = new List<PayFinding>();
			WorkforcePayService.VolunteerFindings(rules, lines, new List<(int, decimal)> { (0, 200m) }, period, 1, under);
			under.Should().BeEmpty("20 % of 1000 is the ceiling, not over it");

			var over = new List<PayFinding>();
			WorkforcePayService.VolunteerFindings(rules, lines, new List<(int, decimal)> { (0, 200.01m) }, period, 1, over);
			over.Should().ContainSingle().Which.Code.Should().Be(WorkforcePayService.NominalFeeFinding);
		}

		[Test]
		public void R16_StatusGuard_FlagsADayWithVolunteerPayAndHourlyWork()
		{
			var period = new PayPeriod(Mon, Mon.AddDays(6));
			var rules = new List<PayRuleDefinition> { new PayRuleDefinition { Kind = (int)PayRuleKinds.StatusGuard, Enabled = true } };
			var lines = new List<PayLine>
			{
				Line(Mon, (int)TimeEntrySources.CallResponse, (int)PayCodeCategories.PerCall, 0m),
				Line(Mon, (int)TimeEntrySources.Roster, (int)PayCodeCategories.Regular, 8m),
				Line(Mon.AddDays(1), (int)TimeEntrySources.CallResponse, (int)PayCodeCategories.PerCall, 0m)
			};

			var notes = new List<PayFinding>();
			WorkforcePayService.VolunteerFindings(rules, lines, new List<(int, decimal)>(), period, 1, notes);

			notes.Should().ContainSingle();
			notes[0].Code.Should().Be(WorkforcePayService.StatusGuardFinding);
			notes[0].Date.Should().Be(Mon);
		}

		// ---------------------------------------------------------------- time clock geofence and kiosk codes

		[Test]
		public void Geofence_InsideOutsideAndMissingFixes()
		{
			var station = new GeoMath.GeoPoint(45.0, -122.0);

			TimeClockGeofence.Evaluate(station, 45.0005m, -122.0m, 5m, 150).Result.Should().Be(PunchGeofenceResults.Inside);
			TimeClockGeofence.Evaluate(station, 45.01m, -122.0m, 5m, 150).Result.Should().Be(PunchGeofenceResults.Outside);
			// ~160 m away with a 40 m fix inside a 150 m fence: the accuracy is the member's benefit.
			TimeClockGeofence.Evaluate(station, 45.00144m, -122.0m, 40m, 150).Result.Should().Be(PunchGeofenceResults.Inside);
			TimeClockGeofence.Evaluate(station, 0m, 0m, 5m, 150).Result.Should().Be(PunchGeofenceResults.NoLocation);
			TimeClockGeofence.Evaluate(null, 45m, -122m, 5m, 150).Result.Should().Be(PunchGeofenceResults.NoStation);
			TimeClockGeofence.Radius(1).Should().Be(TimeClockGeofence.MinRadiusMeters);
			TimeClockGeofence.Radius(100000).Should().Be(TimeClockGeofence.MaxRadiusMeters);
		}

		[Test]
		public void Kiosk_CodeRotates_AndThePreviousSliceStillCounts()
		{
			var secret = TimeClockKioskCodes.NewSecret();
			var now = new DateTime(2026, 12, 7, 10, 0, 15, DateTimeKind.Utc);
			var code = TimeClockKioskCodes.Current(secret, now);

			code.Should().MatchRegex("^[0-9]{6}$");
			TimeClockKioskCodes.IsValid(secret, code, now).Should().BeTrue();
			TimeClockKioskCodes.IsValid(secret, code, now.AddSeconds(30)).Should().BeTrue("a scan that crosses a change still counts");
			TimeClockKioskCodes.IsValid(secret, code, now.AddSeconds(60)).Should().BeFalse();
			TimeClockKioskCodes.IsValid(TimeClockKioskCodes.NewSecret(), code, now).Should().BeFalse();
		}

		// ---------------------------------------------------------------- "My reviews" timecard lane (SM11 lane 10)

		private WorkforceTimecard LaneCard(string user, TimecardStates state, DateTime? submittedOn, int? requestId = null) => Add(new WorkforceTimecard
		{
			Id = "tc-" + user, UserId = user, PayCalendarId = Cal1, PeriodStart = Mon, PeriodEnd = Mon.AddDays(6), State = (int)state, SubmittedOn = submittedOn,
			ApprovalRequestId = requestId, Revision = 1
		});

		private void GrantApprove(bool lockToGroup = false) => _permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ApproveTimecards))
			.ReturnsAsync(new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ApproveTimecards, Action = (int)PermissionActions.Everyone, LockToGroup = lockToGroup });

		[Test]
		public async Task TimecardLane_ListsSubmittedCardsTheApproverCanApprove_OldestFirst()
		{
			Seed();
			GrantApprove();
			var t = new DateTime(2026, 11, 19, 8, 0, 0, DateTimeKind.Utc);
			LaneCard("user-a", TimecardStates.Submitted, t.AddHours(2));
			LaneCard("user-b", TimecardStates.Submitted, t);
			LaneCard(Member, TimecardStates.Submitted, t);                                   // the approver's own card
			LaneCard("user-c", TimecardStates.Open, null);                                   // not submitted
			var edited = LaneCard("user-d", TimecardStates.Submitted, t);                     // the approver changed its lines
			Add(new WorkforceTimecardEvent { Id = "ev-d", TimecardId = edited.Id, UserId = Member, Kind = (int)TimecardEventKinds.EntryAdded });
			LaneCard("user-e", TimecardStates.Submitted, t, requestId: 5);                    // the chain holds it
			LaneCard("user-f", TimecardStates.Approved, t);

			var queue = await Service().GetTimecardApprovalQueueAsync(As(Member), 10);

			queue.Total.Should().Be(2);
			queue.Items.Select(i => i.UserId).Should().Equal("user-b", "user-a");
			queue.Items[0].TimecardId.Should().Be("tc-user-b");
			queue.Items[0].PeriodStart.Should().Be(Mon);
			queue.Items[0].PeriodEnd.Should().Be(Mon.AddDays(6));

			// A department administrator is excepted from the own-card and lines rules, as on approval; the chain's card stays with the chain.
			var admin = await Service().GetTimecardApprovalQueueAsync(As(Admin), 1);
			admin.Total.Should().Be(4);
			admin.Items.Should().ContainSingle().Which.UserId.Should().BeOneOf("user-b", Member, "user-d");
		}

		[Test]
		public async Task TimecardLane_KeepsTheGroupLock()
		{
			Seed();
			GrantApprove(lockToGroup: true);
			_groups.Setup(g => g.GetGroupForUserAsync(Member, Dept)).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 7, DepartmentId = Dept });
			_groups.Setup(g => g.GetGroupForUserAsync("user-a", Dept)).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 7, DepartmentId = Dept });
			_groups.Setup(g => g.GetGroupForUserAsync("user-b", Dept)).ReturnsAsync(new DepartmentGroup { DepartmentGroupId = 8, DepartmentId = Dept });
			LaneCard("user-a", TimecardStates.Submitted, Mon);
			LaneCard("user-b", TimecardStates.Submitted, Mon);

			var queue = await Service().GetTimecardApprovalQueueAsync(As(Member), 10);

			queue.Items.Select(i => i.UserId).Should().Equal("user-a");
			queue.Total.Should().Be(1);
		}

		[Test]
		public async Task TimecardLane_IsHiddenForANonApprover_AnUnseatedMember_AndWithTheModuleOff()
		{
			Seed();
			LaneCard("user-a", TimecardStates.Submitted, Mon);

			// No row for Approve timecards: department and group admins only, and the member is neither.
			(await Service().GetTimecardApprovalQueueAsync(As(Member), 10)).Should().BeNull();

			GrantApprove();
			(await Service().GetTimecardApprovalQueueAsync(As("unseated-user"), 10)).Should().BeNull();
			_flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = false });
			(await Service().GetTimecardApprovalQueueAsync(As(Member), 10)).Should().BeNull();
		}

		[Test]
		public async Task TimecardLane_IsEmptyWhileAnApprovalChainDecidesTimecards()
		{
			Seed();
			LaneCard("user-a", TimecardStates.Submitted, Mon);

			(await ChainService(UseChain()).GetTimecardApprovalQueueAsync(As(Admin), 10)).Should().BeNull();
			(await Service().GetTimecardApprovalQueueAsync(As(Admin), 10)).Total.Should().Be(1);
		}

		[Test]
		public async Task TimecardLaneSource_MapsTheQueueToLaneTenWithoutHoursOrMoney()
		{
			var pay = new Mock<IWorkforcePayService>();
			pay.Setup(s => s.GetTimecardApprovalQueueAsync(It.Is<WorkforcePayActor>(a => a.DepartmentId == Dept && a.UserId == Member), 3))
				.ReturnsAsync(new WorkforceTimecardApprovalQueue
				{
					Total = 5,
					Items = new List<WorkforceTimecardApprovalQueueItem>
					{
						new WorkforceTimecardApprovalQueueItem { TimecardId = "tc 1", UserId = "user-a", PeriodStart = Mon, PeriodEnd = Mon.AddDays(13), SubmittedOn = Mon.AddDays(14) },
						null
					}
				});
			var source = new TimecardReviewInboxSource(pay.Object);

			source.Lane.Should().Be(Resgrid.Model.DepartmentTasks.ReviewInboxLanes.TimecardApprovals);
			((int)source.Lane).Should().Be(10);
			var part = await source.GetAsync(Dept, Member, 3);

			part.Count.Should().Be(5);
			part.Path.Should().Be("/User/TimePay/Board");
			var item = part.Items.Should().ContainSingle().Subject;
			item.Id.Should().Be("tc 1");
			item.Path.Should().Be("/User/TimePay/Timecard/tc%201");
			item.SubmittedByUserId.Should().Be("user-a");
			item.SubmittedOn.Should().Be(Mon.AddDays(14));
			item.Label.Should().Be(TimecardReviewInboxSource.PeriodLabel(Mon, Mon.AddDays(13)));
			item.Label.Should().Contain(Mon.ToString("d", System.Globalization.CultureInfo.CurrentCulture));

			pay.Setup(s => s.GetTimecardApprovalQueueAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<int>())).ReturnsAsync((WorkforceTimecardApprovalQueue)null);
			(await source.GetAsync(Dept, Member, 3)).Should().BeNull();
			pay.Setup(s => s.GetTimecardApprovalQueueAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<int>())).ReturnsAsync(new WorkforceTimecardApprovalQueue());
			(await source.GetAsync(Dept, Member, 3)).Should().BeNull();
			(await source.GetAsync(Dept, " ", 3)).Should().BeNull();
		}
	}
}
