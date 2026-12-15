using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Dispatch emails that did not become a call (M0503): what is kept of them, that the body is withheld from any department
	/// touched by Advanced Data Protection, and that nothing here can throw into the inbound email answer or the settings page.
	/// </summary>
	[TestFixture]
	public class DroppedDispatchEmailsServiceTests
	{
		private const int DepartmentId = 14910;
		private static readonly DateTime Now = new DateTime(2026, 12, 13, 15, 0, 0, DateTimeKind.Utc);

		private Mock<IDroppedDispatchEmailsRepository> _repository;
		private Mock<IDepartmentDataProtectionService> _protection;
		private List<DroppedDispatchEmail> _inserted;
		private DroppedDispatchEmailsService _service;

		private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Now); }

		[SetUp]
		public void SetUp()
		{
			_inserted = new List<DroppedDispatchEmail>();
			_repository = new Mock<IDroppedDispatchEmailsRepository>();
			_repository.Setup(r => r.InsertAsync(It.IsAny<DroppedDispatchEmail>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((DroppedDispatchEmail row, CancellationToken ct, bool first) => { _inserted.Add(row); return row; });
			_protection = new Mock<IDepartmentDataProtectionService>();
			_protection.Setup(p => p.GetStateAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(DepartmentDataProtectionState.Disabled);
			_service = new DroppedDispatchEmailsService(_repository.Object, _protection.Object, new Clock());
		}

		private static CallEmail Email(string textBody = "CALL: Structure Fire\nADDR1: 100 OAK ST", string htmlBody = null) => new CallEmail
		{
			MessageId = "pm-123",
			From = " cad@county.example ",
			Subject = " Dispatch 9-1-1 ",
			Body = htmlBody ?? textBody,
			TextBody = textBody
		};

		private Task<bool> RecordAsync(CallEmail email, int? groupId = null) =>
			_service.RecordAsync(DepartmentId, groupId, groupId.HasValue ? CallEmailUpdateSources.GroupDispatchAddress : CallEmailUpdateSources.DispatchAddress,
				(int)CallEmailTypes.Active911, DroppedDispatchEmailReasons.FormatFoundNoCall, email);

		[Test]
		public async Task Records_who_sent_it_when_the_subject_the_format_and_the_text_body()
		{
			(await RecordAsync(Email(htmlBody: "<p>html</p>"), groupId: 5)).Should().BeTrue();

			var row = _inserted.Should().ContainSingle().Subject;
			row.DroppedDispatchEmailId.Should().NotBeNullOrWhiteSpace();
			row.DepartmentId.Should().Be(DepartmentId);
			row.DepartmentGroupId.Should().Be(5);
			row.Source.Should().Be((int)CallEmailUpdateSources.GroupDispatchAddress);
			row.ReceivedOn.Should().Be(Now);
			row.Sender.Should().Be("cad@county.example");
			row.Subject.Should().Be("Dispatch 9-1-1");
			row.FormatType.Should().Be((int)CallEmailTypes.Active911);
			row.Reason.Should().Be((int)DroppedDispatchEmailReasons.FormatFoundNoCall);
			row.ProviderMessageId.Should().Be("pm-123");
			row.Body.Should().Be("CALL: Structure Fire\nADDR1: 100 OAK ST", "the text part is what the plain-text formats read");
			row.BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Kept);
		}

		[Test]
		public async Task An_html_only_email_keeps_its_html_body()
		{
			await RecordAsync(Email(textBody: null, htmlBody: "<p>CALL: Fire</p>"));

			_inserted[0].Body.Should().Be("<p>CALL: Fire</p>");
			_inserted[0].BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Kept);
		}

		[Test]
		public async Task A_long_body_is_shortened_and_says_so()
		{
			await RecordAsync(Email(new string('x', DroppedDispatchEmail.BodyMaxLength + 50)));

			_inserted[0].Body.Should().HaveLength(DroppedDispatchEmail.BodyMaxLength);
			_inserted[0].BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Shortened);
		}

		[Test]
		public async Task Long_headers_are_capped_to_their_columns()
		{
			var email = Email();
			email.Subject = new string('s', DroppedDispatchEmail.SubjectMaxLength + 10);
			email.From = new string('f', DroppedDispatchEmail.SenderMaxLength + 10);
			email.MessageId = new string('m', DroppedDispatchEmail.ProviderMessageIdMaxLength + 10);

			await RecordAsync(email);

			_inserted[0].Subject.Should().HaveLength(DroppedDispatchEmail.SubjectMaxLength);
			_inserted[0].Sender.Should().HaveLength(DroppedDispatchEmail.SenderMaxLength);
			_inserted[0].ProviderMessageId.Should().HaveLength(DroppedDispatchEmail.ProviderMessageIdMaxLength);
		}

		[Test]
		public async Task An_email_with_no_body_records_an_empty_body()
		{
			await RecordAsync(Email(textBody: "", htmlBody: ""));

			_inserted[0].Body.Should().BeNull();
			_inserted[0].BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Empty);
		}

		[TestCase(DepartmentDataProtectionState.EnrollmentQueued)]
		[TestCase(DepartmentDataProtectionState.Encrypting)]
		[TestCase(DepartmentDataProtectionState.Enabled)]
		[TestCase(DepartmentDataProtectionState.Decrypting)]
		[TestCase(DepartmentDataProtectionState.Failed)]
		public async Task A_department_touched_by_data_protection_never_has_the_body_kept(DepartmentDataProtectionState state)
		{
			_protection.Setup(p => p.GetStateAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(state);

			(await RecordAsync(Email())).Should().BeTrue("the rest is still recorded");

			_inserted[0].Body.Should().BeNull("a CAD body can carry caller identity or a patient narrative");
			_inserted[0].BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Withheld);
			_inserted[0].Subject.Should().Be("Dispatch 9-1-1");
		}

		[Test]
		public async Task A_data_protection_state_that_cannot_be_read_withholds_the_body()
		{
			_protection.Setup(p => p.GetStateAsync(DepartmentId, It.IsAny<bool>())).ThrowsAsync(new TimeoutException("cache down"));

			(await RecordAsync(Email())).Should().BeTrue();

			_inserted[0].Body.Should().BeNull();
			_inserted[0].BodyState.Should().Be((int)DroppedDispatchEmailBodyStates.Withheld);
		}

		[Test]
		public async Task A_failed_write_is_reported_and_never_thrown()
		{
			_repository.Setup(r => r.InsertAsync(It.IsAny<DroppedDispatchEmail>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new TimeoutException("database unavailable"));

			(await RecordAsync(Email())).Should().BeFalse();
		}

		[Test]
		public async Task The_write_does_not_use_the_request_token()
		{
			await RecordAsync(Email());

			_repository.Verify(r => r.InsertAsync(It.IsAny<DroppedDispatchEmail>(), CancellationToken.None, It.IsAny<bool>()), Times.Once,
				"a provider that drops the connection must not cost the department the record");
		}

		[Test]
		public async Task A_null_email_or_department_never_throws()
		{
			(await _service.RecordAsync(DepartmentId, null, CallEmailUpdateSources.DispatchAddress, 1, DroppedDispatchEmailReasons.FormatFoundNoCall, null))
				.Should().BeTrue();
			(await _service.RecordAsync(0, null, CallEmailUpdateSources.DispatchAddress, 1, DroppedDispatchEmailReasons.FormatFoundNoCall, Email()))
				.Should().BeFalse();
		}

		[Test]
		public async Task The_page_list_is_null_when_it_cannot_be_read()
		{
			_repository.Setup(r => r.GetRecentForDepartmentAsync(DepartmentId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new TimeoutException("database unavailable"));

			(await _service.GetRecentForDepartmentAsync(DepartmentId)).Should().BeNull("the page says it could not load them, rather than that there are none");
		}

		[Test]
		public async Task The_page_list_asks_for_the_newest_page()
		{
			_repository.Setup(r => r.GetRecentForDepartmentAsync(DepartmentId, DroppedDispatchEmailsDefaults.PageSize, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new[] { new DroppedDispatchEmail { DepartmentId = DepartmentId } });

			(await _service.GetRecentForDepartmentAsync(DepartmentId)).Should().ContainSingle();
		}

		[Test]
		public async Task The_purge_removes_rows_older_than_the_retention()
		{
			await _service.PurgeExpiredAsync();

			_repository.Verify(r => r.PurgeReceivedBeforeAsync(Now.AddDays(-DroppedDispatchEmailsDefaults.RetentionDays), It.IsAny<CancellationToken>()), Times.Once);
		}
	}
}
