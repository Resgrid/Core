using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Services.CallEmailTemplates;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// The CAD updates test box (User/CadUpdates/Preview) runs whatever text an admin pastes through the department's
	/// email format, and a CAD can send a page that isn't in the format the department picked. A template that can't
	/// read a body has to say so (null, or its own fallback call), never throw: the factory logs a thrown exception to
	/// Sentry as a fault, and the preview / import learn nothing more from it than from a null.
	/// </summary>
	[TestFixture]
	public class CallEmailTemplateOffFormatTests
	{
		// The body of the Sentry event (RESGRID-WEB, POST User.CadUpdates.Preview, CalFireEccTemplate IndexOutOfRangeException).
		private const string LabeledBody = "test\ntest\n\nDispatched On: 12/06/2026 12:50:40\nPriority: 1\nAddress: 390 Mt Rush Hwy, Dillwyn, VA 23936, USA\nMap Page:\nCoordinates: 37.45596290234132,-78.698428016272";

		private static readonly string[] OffFormatBodies =
		{
			LabeledBody,
			LabeledBody.Replace("\n", "\r\n"),
			"test",
			" ",
			"a;b",
			"a;b;c",
			"a:b",
			"a:b:c",
			"a/b",
			"a/b/c",
			"a|b",
			"a,b",
			"(1), b",
			"x  ALPHA   512  ",
			"Date: not a date\r\nType: nothing",
			"line one\r\nline two",
			"Incident Numbers: 00117"
		};

		public static IEnumerable<Type> Templates()
		{
			return typeof(CallEmailFactory).Assembly.GetTypes()
				.Where(t => typeof(ICallEmailTemplate).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract)
				.OrderBy(t => t.Name);
		}

		[Test]
		public void should_find_the_templates()
		{
			Templates().Should().HaveCountGreaterThan(15);
		}

		[TestCaseSource(nameof(Templates))]
		public async Task should_not_throw_for_a_body_that_is_not_in_the_format(Type templateType)
		{
			var template = (ICallEmailTemplate)Activator.CreateInstance(templateType);
			var geo = new Mock<IGeoLocationProvider>();
			var department = new Department { DepartmentId = 1, Name = "Test", TimeZone = "Eastern Standard Time" };
			var users = new List<IdentityUser> { new IdentityUser { UserId = Guid.NewGuid().ToString() } };

			foreach (var body in OffFormatBodies)
			{
				var email = new CallEmail { MessageId = "preview", Subject = "Test subject", Body = body, TextBody = body };

				Func<Task> generate = () => template.GenerateCall(email, "manager", users, department, new List<Call>(), new List<Unit>(),
					(int)CallPriority.High, new List<DepartmentCallPriority>(), new List<CallType>(), geo.Object);

				await generate.Should().NotThrowAsync($"{templateType.Name} was given \"{body}\"");
			}
		}

		[TestCaseSource(nameof(Templates))]
		public async Task should_not_throw_when_subject_is_missing(Type templateType)
		{
			var template = (ICallEmailTemplate)Activator.CreateInstance(templateType);
			var geo = new Mock<IGeoLocationProvider>();
			var department = new Department { DepartmentId = 1, Name = "Test", TimeZone = "Eastern Standard Time" };
			var users = new List<IdentityUser> { new IdentityUser { UserId = Guid.NewGuid().ToString() } };

			foreach (var subject in new string[] { null, string.Empty })
			{
				var email = new CallEmail { MessageId = "preview", Subject = subject, Body = LabeledBody, TextBody = LabeledBody };

				Func<Task> generate = () => template.GenerateCall(email, "manager", users, department, new List<Call>(), new List<Unit>(),
					(int)CallPriority.High, new List<DepartmentCallPriority>(), new List<CallType>(), geo.Object);

				await generate.Should().NotThrowAsync($"{templateType.Name} was given subject {(subject == null ? "null" : "\"\"")}");
			}
		}

		[Test]
		public async Task should_return_null_for_parkland_county_templates_when_subject_is_missing()
		{
			var email = new CallEmail { MessageId = "preview", Subject = null, Body = LabeledBody, TextBody = LabeledBody };
			var department = new Department { DepartmentId = 1, Name = "Test", TimeZone = "Mountain Standard Time" };

			var call1 = await new ParklandCountyTemplate().GenerateCall(email, "manager", new List<IdentityUser>(), department, new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);
			var call2 = await new ParklandCounty2Template().GenerateCall(email, "manager", new List<IdentityUser>(), department, new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call1.Should().BeNull();
			call2.Should().BeNull();
		}

		[Test]
		public async Task should_fall_back_to_default_priority_for_parkland_county_2_when_body_is_off_format()
		{
			var email = new CallEmail { MessageId = "preview", Subject = "Incident Message", Body = "single line without type or dash", TextBody = "single line without type or dash" };
			var department = new Department { DepartmentId = 1, Name = "Test", TimeZone = "Mountain Standard Time" };

			var call = await new ParklandCounty2Template().GenerateCall(email, "manager", new List<IdentityUser>(), department, new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().NotBeNull();
			call.Name.Should().Be("Call Import Type: Unknown");
			call.Priority.Should().Be((int)CallPriority.High);
			call.NatureOfCall.Should().Be(email.Body);
		}

		[Test]
		public async Task should_fall_back_to_body_for_html_only_randr_email()
		{
			var email = new CallEmail
			{
				MessageId = "500",
				Subject = "Automatic R&R Notification: Medical",
				Body = "Address: 100 Main St\r\nCall Type: Medical",
				TextBody = null
			};

			var call = await new RandRTemplate().GenerateCall(email, "manager", new List<IdentityUser>(), new Department(), new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().NotBeNull();
			call.Name.Should().Be("Medical");
			call.Address.Should().Be("100 Main St");
			call.Notes.Should().Be(email.Body);
		}

		[TestCase("Incident Numbers: 00117")]
		[TestCase("Incident Numbers: [12 00117]")]
		public async Task should_ignore_a_short_randr_incident_number_ending_in_00117(string body)
		{
			var email = new CallEmail { MessageId = "501", Subject = "Automatic R&R Notification: Test", Body = body, TextBody = body };

			var call = await new RandRTemplate().GenerateCall(email, "manager", new List<IdentityUser>(), new Department(), new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().NotBeNull();
			call.IncidentNumber.Should().BeNull();
		}

		[Test]
		public async Task should_still_parse_a_valid_randr_incident_number()
		{
			var body = "Address: 100 Main St\r\nIncident Numbers: [2020-00000249 00117]";
			var email = new CallEmail { MessageId = "502", Subject = "Automatic R&R Notification: Fire", Body = body, TextBody = body };

			var call = await new RandRTemplate().GenerateCall(email, "manager", new List<IdentityUser>(), new Department(), new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().NotBeNull();
			call.Name.Should().Be("Fire");
			call.Address.Should().Be("100 Main St");
			call.IncidentNumber.Should().Be("249");
		}

		[Test]
		public async Task should_not_read_a_calfire_ecc_call_from_a_body_without_its_segments()
		{
			var email = new CallEmail { MessageId = "preview", Subject = "Test", Body = LabeledBody, TextBody = LabeledBody };

			var call = await new CalFireEccTemplate().GenerateCall(email, "manager", new List<IdentityUser>(), new Department(), new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().BeNull();
		}

		[Test]
		public async Task should_still_read_a_full_calfire_ecc_call()
		{
			var body = "Inc# 12345; Medical; 100 Main St; a; b; c; <a href=\"http://maps.google.com/?q=37.1,-121.2\">Map</a>; CHEST PAIN";
			var email = new CallEmail { MessageId = "200", Subject = "Test", Body = body, TextBody = body };

			var call = await new CalFireEccTemplate().GenerateCall(email, "manager", new List<IdentityUser>(), new Department(), new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().NotBeNull();
			call.IncidentNumber.Should().Be("12345");
			call.Type.Should().Be("Medical");
			call.Address.Should().Be("100 Main St");
			call.NatureOfCall.Should().Be("Medical    CHEST PAIN");
			call.Name.Should().Be("Medical  CHEST PAIN");
		}

		[Test]
		public async Task should_fall_back_to_the_subject_and_body_for_a_yellowhead_page_without_its_segments()
		{
			var email = new CallEmail { MessageId = "300", Subject = "Structure Fire", Body = "a/b", TextBody = "a/b" };

			var call = await new YellowHeadTemplate().GenerateCall(email, "manager", new List<IdentityUser>(), new Department(), new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().NotBeNull();
			call.Name.Should().Be("Structure Fire");
			call.NatureOfCall.Should().Be("a/b");
		}

		[Test]
		public async Task should_dispatch_the_ottawa_kingston_toronto_fallback_call_to_the_department()
		{
			var users = new List<IdentityUser> { new IdentityUser { UserId = "u1" }, new IdentityUser { UserId = "u2" } };
			var email = new CallEmail { MessageId = "400", Subject = "CALL", TextBody = "no separator here" };

			var call = await new OttawaKingstonTorontoTemplate().GenerateCall(email, "manager", users, new Department(), new List<Call>(),
				new List<Unit>(), (int)CallPriority.High, null, null, null);

			call.Should().NotBeNull();
			call.Name.Should().Be("CALL");
			call.Dispatches.Select(d => d.UserId).Should().BeEquivalentTo("u1", "u2");
			call.ReportingUserId.Should().Be("manager");
			call.CallSource.Should().Be((int)CallSources.EmailImport);
			call.SourceIdentifier.Should().Be("400");
		}
	}
}
