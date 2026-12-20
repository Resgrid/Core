using System;
using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Services.CallEmailTemplates;
using Resgrid.Model.Identity;
using System.Threading.Tasks;

namespace Resgrid.Tests.Services
{
	namespace CallEmailFactoryTests
	{
		public class with_the_calls_email_factory : TestBase
		{
			protected ICallEmailFactory _callEmailFactory;

			protected Department _department;
			protected List<IdentityUser> _dispatchUsers;
			protected List<Call> _activeCalls;
			protected List<Unit> _dispatchedUnits;

			protected with_the_calls_email_factory()
			{
				_callEmailFactory = new CallEmailFactory();

				_dispatchUsers = new List<IdentityUser>();
				_dispatchUsers.Add(new IdentityUser()
				{
					UserId = Guid.NewGuid().ToString()
				});
				_dispatchUsers.Add(new IdentityUser()
				{
					UserId = Guid.NewGuid().ToString()
				});
				_dispatchUsers.Add(new IdentityUser()
				{
					UserId = Guid.NewGuid().ToString()
				});

				_activeCalls = new List<Call>();
				_activeCalls.Add(new Call()
				{
					CallId = 1,
					Name = "Test Call 1",

				});
				_activeCalls.Add(new Call()
				{
					CallId = 2,
					Name = "72C01 - Water Rescue/ Sinking Vehicle/Vehicle in Floodwater",
					LoggedOn = new DateTime(2018, 5, 14, 15, 53, 16, DateTimeKind.Utc),
					DispatchCount = 1,
					ReportingUserId = "bef090f5-3c18-4a52-9c56-45e597d1c91b",
					SourceIdentifier = "102",
					CallSource = (int)CallSources.EmailImport,
					GeoLocationData = "54.1425, -115.687"
				});
				_activeCalls.Add(new Call()
				{
					CallId = 3,
					Name = "Test Call 3",

				});

				_department = new Department();
				_department.Name = "Test Department 1";
				_department.TimeZone = "Eastern Standard Time";

				_dispatchedUnits = new List<Unit>();
				_dispatchedUnits.Add(new Unit()
				{
					UnitId = 1,
					Name = "Test Unit 1",
					DepartmentId = 1,
					Department = _department
				});
				_dispatchedUnits.Add(new Unit()
				{
					UnitId = 2,
					Name = "Test Unit 2",
					DepartmentId = 1,
					Department = _department
				});
			}
		}

		[TestFixture]
		public class when_importing_a_hancock_county_call : with_the_calls_email_factory
		{
			[Test]
			public async Task should_work_with_address_with_commas()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody =
					"(29), Medical/EMS, 521 W MAIN CROSS ST # 108, ARLINGTON, OH 45814,// MEDICAL ALARM SHOWS UNIT IS VACANT NO PX NUMBER FOR ACCOUNT.";
				email.Subject = "Call Email";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int) CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.HancockCounty, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("29");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.Type.Should().Be("Medical/EMS");
				call.Address.Should().Be("521 W MAIN CROSS ST # 108, ARLINGTON, OH 45814");
				call.NatureOfCall.Should().Be("MEDICAL ALARM SHOWS UNIT IS VACANT NO PX NUMBER FOR ACCOUNT.");
				call.Name.Should().Be("29-Medical/EMS");
			}

			[Test]
			public async Task should_work_with_address_without_commas()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody =
					"(29), Medical/EMS, 521 W MAIN CROSS ST # 108 ARLINGTON OH 45814,// MEDICAL ALARM SHOWS UNIT IS VACANT NO PX NUMBER FOR ACCOUNT.";
				email.Subject = "Call Email";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.HancockCounty, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("29");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.Type.Should().Be("Medical/EMS");
				call.Address.Should().Be("521 W MAIN CROSS ST # 108 ARLINGTON OH 45814");
				call.NatureOfCall.Should().Be("MEDICAL ALARM SHOWS UNIT IS VACANT NO PX NUMBER FOR ACCOUNT.");
				call.Name.Should().Be("29-Medical/EMS");
			}

			[Test]
			public async Task should_work_with_gps_coordinates_commas()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody =
					"(29), Medical/EMS, 39.14086268299356,-119.7583809782715,// MEDICAL ALARM SHOWS UNIT IS VACANT NO PX NUMBER FOR ACCOUNT.";
				email.Subject = "Call Email";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.HancockCounty, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("29");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.Type.Should().Be("Medical/EMS");
				call.Address.Should().BeNullOrWhiteSpace();
				call.GeoLocationData.Should().Be("39.14086268299356,-119.7583809782715");
				call.NatureOfCall.Should().Be("MEDICAL ALARM SHOWS UNIT IS VACANT NO PX NUMBER FOR ACCOUNT.");
				call.Name.Should().Be("29-Medical/EMS");
			}
		}

		[TestFixture]
		public class when_importing_a_calfire_scu_call : with_the_calls_email_factory
		{
			[Test]
			public async Task should_process_elec_haz_email()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody =
					"HAZ, ELECTRICAL; 4140 FELTER RD ,SPRING_VALLEY ; C42; PWLD- TREE 12\"; 4800 BLK MARSH RD; Map: 794_J_6/C41; Inc# 000571; Tac: TAC 2; Air: AIR TAC 5; Grd: A/G 3 CDF; SPV; NO TEXT <a href=\"http://maps.google.com/?q=37.440316,-121.835281\">Map;</a> X: -121 50.1168 Y: 37 26.4189; ";
				email.Body = email.TextBody;
				email.Subject = "Call Email";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.CalFireSCU, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("000571");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.Type.Should().Be("HAZ, ELECTRICAL");
				call.Address.Should().Be("4140 FELTER RD ,SPRING_VALLEY");
				call.NatureOfCall.Should().Be("HAZ, ELECTRICAL   C42   PWLD- TREE 12\"");
				call.Name.Should().Be("HAZ, ELECTRICAL");
				call.MapPage.Should().Be("794_J_6/C41");
				call.GeoLocationData.Should().Be("37.440316,-121.835281");
			}

			[Test]
			public async Task should_process_medial_assist_email()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody = "     MED, ASSIST; 3091 CALAVERAS RD ,MILPITAS ; Z201; ;  UNNAMED ST; Map: 794_G_5/B40; Inc# 000612; Tac: TAC2; Air: AIR TAC 5; Grd: A/G 3 CDF; SPV; NO TEXT <a href=\"http://maps.google.com/?q=37.448472,-121.846455\">Map;</a> X: -121 50.7873 Y: 37 26.9083; ";
				email.Body = email.TextBody;
				email.Subject = "Call Email";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.CalFireSCU, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("000612");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.Type.Should().Be("MED, ASSIST");
				call.Address.Should().Be("3091 CALAVERAS RD ,MILPITAS");
				call.NatureOfCall.Should().Be("MED, ASSIST   Z201");
				call.Name.Should().Be("MED, ASSIST");
				call.MapPage.Should().Be("794_G_5/B40");
				call.GeoLocationData.Should().Be("37.448472,-121.846455");
			}

			[Test]
			public async Task should_process_medial_assist_aid()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody = " MEDICAL AID; 3464 SPRING CREEK LN ,SPRING_VALLEY ; C42; OLINGER B &amp; W; UNNAMED ST; Map: 794_G_5/C40; Inc# 001072; Tac: ; Air: ; Grd: ; MLPE87 SPV; ---- External Remarks from XSC for XSC:CAXSC:17043020 Status WAI at 02/12/2017-10:25:44 ----<a href=\"http://maps.google.com/?q=37.443783,-121.846332\">Map;</a> X: -121 50.7799 Y: 37 26.6269;";
				email.Body = email.TextBody;
				email.Subject = "Call Email";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.CalFireSCU, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("001072");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.Type.Should().Be("MEDICAL AID");
				call.Address.Should().Be("3464 SPRING CREEK LN ,SPRING_VALLEY");
				call.NatureOfCall.Should().Be("MEDICAL AID   C42   OLINGER B &amp");
				call.Name.Should().Be("MEDICAL AID");
				call.MapPage.Should().Be("794_G_5/C40");
				call.GeoLocationData.Should().Be("37.443783,-121.846332");
			}

			[Test]
			public async Task should_not_process_close()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody = "RES: SPV; RES: SPV; CLOSE: Inc# 001072; MEDICAL AID; 3464 SPRING CREEK LN ,SPRING_VALLEY ; C42;DSP: 2-12-10:26; AIQ: 2-12-11:37; ";
				email.Body = email.TextBody;
				email.Subject = "Call Email";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.CalFireSCU, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().BeNull();
			}
		}

		public class when_importing_an_enhanced_parkland_call : with_the_calls_email_factory
		{
			public async Task should_process_initial_callout()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody = @"Date: 2018-05-14 10:53:16
				Type: 72C01 - Water Rescue / Sinking Vehicle / Vehicle in Floodwater
				Location: 5205 51 ST, WHITECOURT
				Business Name:
				Subdivision:
				Common Place:
				(54.1425, -115.687)


				Units Responding: WCT Fire";
				email.Body = email.TextBody;
				email.Subject = "Incident Message";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.ParklandCounty2, email, mmId, _dispatchUsers, _department, _activeCalls, _dispatchedUnits, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.NatureOfCall.Should().NotBeNull();
				call.Priority.Should().Be(2);
				//call.LoggedOn.Should().BeCloseTo(new DateTime(2018, 5, 14, 15, 53, 16, DateTimeKind.Utc));
				call.Name.Should().Be("72C01 - Water Rescue / Sinking Vehicle / Vehicle in Floodwater");
				call.GeoLocationData.Should().Be("54.1425, -115.687");
			}

			public async Task should_process_second_alarm()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody = @"Date: 2018-05-14 10:53:16
				Type: 72C01 - Water Rescue/ Sinking Vehicle/Vehicle in Floodwater
				Location: 5205 51 ST, WHITECOURT
				Business Name:
				Subdivision:
				Common Place:
				(54.1425, -115.687)


				Units Responding: WCT FC1, WCT FC2, WCT FC3, WCT Fire, WCT2ndPage";
				email.Body = email.TextBody;
				email.Subject = "Incident Message";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.ParklandCounty2, email, mmId, _dispatchUsers, _department, _activeCalls, _dispatchedUnits, priority, null, null, null);

				call.Should().NotBeNull();
				call.CallId.Should().Be(2);
				call.DispatchCount.Should().Be(2);
				call.ReportingUserId.Should().Be("bef090f5-3c18-4a52-9c56-45e597d1c91b");
				call.SourceIdentifier.Should().Be("102");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.Priority.Should().Be(3);
				//call.LoggedOn.Should().BeCloseTo(new DateTime(2018, 5, 14, 15, 53, 16, DateTimeKind.Utc));
				call.Name.Should().Be("72C01 - Water Rescue/ Sinking Vehicle/Vehicle in Floodwater");
				call.GeoLocationData.Should().Be("54.1425, -115.687");
			}
		}

		[TestFixture]
		public class when_importing_an_active911_call : with_the_calls_email_factory
		{
			[Test]
			public async Task should_work_with_normal_email()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody =
					@"CALL: Medical Unknown Problems
				ADDR: -76.0254669,41.513334
				ADDR1: 555 MAIN ST
				ID: 2020-000698745-MED
				Date/Time:Date/Time: 1/1/2020 3:19:00 AM
				MAP: http://www.google.com/maps/place/41.513334,-76.0254669
				UNITS: MEDIC01,
				NARR: 55 YOM
				NARR: CONSCIOUS / WILL NOT RESPOND
				NARR: NO OTHER SYMPTOMS OF COVID
				NARR: HAS COPD
				NARR: 1057 ENR TO SCENE
				NARR: 1057 ON SCENE
				NARR: DISCONTINUE TIME STAMPS";
				email.Subject = "ACTIVE 9-1-1";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int) CallPriority.High;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Active911, email, mmId, _dispatchUsers, null, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("2020-000698745-MED");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				//call.Type.Should().Be("Medical/EMS");
				call.Address.Should().Be("555 MAIN ST");
				call.NatureOfCall.Should().NotBeNull();
				call.Notes.Should().NotBeNull();
				call.Name.Should().Be("Medical Unknown Problems");
			}

			[Test]
			public async Task should_work_for_department_7966()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody =
					@"CALL: Medical Unknown Problems
				ADDR: -76.0254669,41.513334
				ADDR1: 555 MAIN ST
				ID: 2020-000698745-MED
				Date/Time:Date/Time: 1/1/2020 3:19:00 AM
				MAP: http://www.google.com/maps/place/41.513334,-76.0254669
				UNITS: MEDIC01,
				NARR: 55 YOM
				NARR: CONSCIOUS / WILL NOT RESPOND
				NARR: NO OTHER SYMPTOMS OF COVID
				NARR: HAS COPD
				NARR: 1057 ENR TO SCENE
				NARR: 1057 ON SCENE
				NARR: DISCONTINUE TIME STAMPS";
				email.Subject = "ACTIVE 9-1-1";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int) CallPriority.High;

				var department = new Department();
				department.DepartmentId = 7966;

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Active911, email, mmId, _dispatchUsers, department, null, null, priority, null, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("2020-000698745-MED");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				//call.Type.Should().Be("Medical/EMS");
				call.Address.Should().Be("555 MAIN ST");
				call.NatureOfCall.Should().NotBeNull();
				call.Notes.Should().BeNull();
				call.Name.Should().Be("Medical Unknown Problems");
				call.Type.Should().Be("Medical");
				call.Priority.Should().Be(priority);
			}

			[Test]
			public async Task should_work_for_department_7966_withprios()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody =
					@"CALL: Medical Unknown Problems
				ADDR: -76.0254669,41.513334
				ADDR1: 555 MAIN ST
				ID: 2020-000698745-MED
				Date/Time:Date/Time: 1/1/2020 3:19:00 AM
				MAP: http://www.google.com/maps/place/41.513334,-76.0254669
				UNITS: MEDIC01,
				NARR: 55 YOM
				NARR: CONSCIOUS / WILL NOT RESPOND
				NARR: NO OTHER SYMPTOMS OF COVID
				NARR: HAS COPD
				NARR: 1057 ENR TO SCENE
				NARR: 1057 ON SCENE
				NARR: DISCONTINUE TIME STAMPS";
				email.Subject = "ACTIVE 9-1-1";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int) CallPriority.High;

				var department = new Department();
				department.DepartmentId = 7966;

				var prios = new List<DepartmentCallPriority>();
				prios.Add(new DepartmentCallPriority{ DepartmentCallPriorityId = 500, Name = "MVA" });
				prios.Add(new DepartmentCallPriority{ DepartmentCallPriorityId = 501, Name = "MEDICAL" });
				prios.Add(new DepartmentCallPriority{ DepartmentCallPriorityId = 502, Name = "Unknown" });

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Active911, email, mmId, _dispatchUsers, department, null, null, priority, prios, null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.IncidentNumber.Should().Be("2020-000698745-MED");
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				//call.Type.Should().Be("Medical/EMS");
				call.Address.Should().Be("555 MAIN ST");
				call.NatureOfCall.Should().NotBeNull();
				call.Notes.Should().BeNull();
				call.Name.Should().Be("Medical Unknown Problems");
				call.Type.Should().Be("Medical");
				call.Priority.Should().Be(501);
			}

			// Bagley Fire and Rescue (dept 7966), 2026-10-13: priorities are named after incident kinds and the CALL line is
			// "<type word> <description>"; only "Medical" calls ever matched a priority before.
			private static List<DepartmentCallPriority> BagleyPriorities() => new List<DepartmentCallPriority>
			{
				new DepartmentCallPriority { DepartmentCallPriorityId = 291, Name = "Structure Fire" },
				new DepartmentCallPriority { DepartmentCallPriorityId = 294, Name = "MVA" },
				new DepartmentCallPriority { DepartmentCallPriorityId = 293, Name = "Medical", Sort = 1 },
				new DepartmentCallPriority { DepartmentCallPriorityId = 295, Name = "Brush / Woods Fire", Sort = 2 }
			};

			private static CallEmail BagleyEmail(string callLine, string idLine = "ID: 00117-2026-00000474") => new CallEmail
			{
				MessageId = "200",
				Subject = "ACTIVE 9-1-1",
				TextBody = "CALL: " + callLine + "\n" + "ADDR1: 12 Elm St\n" + (idLine == null ? "" : idLine + "\n") + "NARR: Caller reports"
			};

			private async Task<Call> ImportForBagley(CallEmail email, List<Call> activeCalls = null, List<CallType> callTypes = null)
			{
				return await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Active911, email, Guid.NewGuid().ToString(), _dispatchUsers,
					new Department { DepartmentId = 7966 }, activeCalls, null, (int)CallPriority.High, BagleyPriorities(), callTypes, null);
			}

			[TestCase("Medical Chest Pain", 293)]
			[TestCase("Fire Structure Residential", 291)]
			[TestCase("Fire Brush / Woods", 295)]
			[TestCase("Fire Tree Down", (int)CallPriority.High)]
			public async Task should_find_department_7966_priorities_named_in_the_call_line(string callLine, int expectedPriority)
			{
				var call = await ImportForBagley(BagleyEmail(callLine));

				call.Priority.Should().Be(expectedPriority);
				call.Name.Should().Be(callLine);
			}

			[Test]
			public async Task should_link_department_7966_calls_to_the_call_type_named_first()
			{
				var callTypes = new List<CallType> { new CallType { CallTypeId = 3831, Type = "Medical" } };

				var call = await ImportForBagley(BagleyEmail("MEDICAL Lift Assist"), callTypes: callTypes);

				call.Type.Should().Be("Medical", "the department's own spelling");
				call.CallTypeId.Should().Be(3831);

				call = await ImportForBagley(BagleyEmail("Fire Tree Down"), callTypes: callTypes);
				call.Type.Should().Be("Fire");
				call.CallTypeId.Should().BeNull();
			}

			[Test]
			public async Task should_read_the_department_7966_reference_from_the_current_incident_number()
			{
				var call = await ImportForBagley(BagleyEmail("Medical Fall"));

				call.IncidentNumber.Should().Be("00117-2026-00000474");
				call.ReferenceNumber.Should().Be("474");
			}

			[Test]
			public async Task should_read_fields_whatever_their_case()
			{
				var email = new CallEmail
				{
					MessageId = "300",
					Subject = "Active911 alert",
					TextBody = "Call: Medical Fall\nAddr1: 12 Elm St\nId: 2026-55\nNarr: Elderly fall"
				};

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Active911, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, null, null, null);

				call.Name.Should().Be("Medical Fall");
				call.Address.Should().Be("12 Elm St");
				call.IncidentNumber.Should().Be("2026-55");
				call.NatureOfCall.Should().Contain("Elderly fall").And.NotContain("Narr:");
			}

			// Brady Twp. Fire (dept 14910), 2026-12: the county CAD writes the Active911 labels under its own subject, and every page
			// was answered 403 and dropped because the subject did not say "active".
			private const string ResgridPageBody = "Call: Structure Fire\r\nADDR: 41.664244,-84.437854\r\nADDR1: 100 W SUMMIT AVE\r\nID: 26-15320\r\n";

			private async Task<Call> ImportActive911(CallEmail email)
			{
				return await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Active911, email, Guid.NewGuid().ToString(), _dispatchUsers,
					new Department { DepartmentId = 14910 }, null, null, (int)CallPriority.High, null, null, null);
			}

			[Test]
			public async Task should_read_a_page_whose_subject_does_not_say_active()
			{
				var call = await ImportActive911(new CallEmail { MessageId = "400", Subject = "Resgrid Page", TextBody = ResgridPageBody, Body = ResgridPageBody });

				call.Should().NotBeNull();
				call.Name.Should().Be("Structure Fire");
				call.Address.Should().Be("100 W SUMMIT AVE");
				call.IncidentNumber.Should().Be("26-15320");
				call.ExternalIdentifier.Should().Be("26-15320", "the CAD update engine matches follow-up pages on it");
				call.Notes.Should().Be(ResgridPageBody);
				call.CallSource.Should().Be((int)CallSources.EmailImport);
			}

			[TestCase(null)]
			[TestCase("")]
			[TestCase("Dispatch")]
			public async Task should_read_a_labeled_page_with_any_other_subject(string subject)
			{
				var call = await ImportActive911(new CallEmail { MessageId = "401", Subject = subject, TextBody = ResgridPageBody, Body = ResgridPageBody });

				call.Should().NotBeNull();
				call.Name.Should().Be("Structure Fire");
			}

			[TestCase("CLOSED 9-1-1")]
			[TestCase("Call Close")]
			[TestCase("CANCELLED 9-1-1")]
			[TestCase("Call canceled")]
			[TestCase("Incident Cleared")]
			public async Task should_leave_a_closed_or_cancelled_page_to_the_close_path(string subject)
			{
				// The format's built-in update preset has no close phrases, so a close page read as a call would be raised as a new
				// call that pages everyone; it goes to CadEmailText.CloseOnlyParse instead, as it always did.
				var call = await ImportActive911(new CallEmail { MessageId = "402", Subject = subject, TextBody = ResgridPageBody, Body = ResgridPageBody });

				call.Should().BeNull();
			}

			[Test]
			public async Task should_still_read_an_active_page_whatever_else_its_subject_says()
			{
				var call = await ImportActive911(new CallEmail { MessageId = "403", Subject = "ACTIVE 9-1-1 closed road", TextBody = ResgridPageBody, Body = ResgridPageBody });

				call.Should().NotBeNull("a subject saying active was always a page");
				call.Name.Should().Be("Structure Fire");
			}

			[Test]
			public async Task should_not_read_an_unlabeled_email_whose_subject_does_not_say_active()
			{
				var body = "Please call the station about the fundraiser.\nThanks";

				var call = await ImportActive911(new CallEmail { MessageId = "404", Subject = "Station news", TextBody = body, Body = body });

				call.Should().BeNull("no CALL: line, so the email is not a page in this format");
			}

			[Test]
			public async Task should_read_a_page_sent_only_as_html()
			{
				var html = "<html><body><p>Call: Mutual Aid</p><p>ADDR: ,</p><p>ADDR1: 23569 CO RD G</p><p>ID: 26-15412</p></body></html>";

				var call = await ImportActive911(new CallEmail { MessageId = "405", Subject = "Resgrid Page", TextBody = null, Body = html });

				call.Should().NotBeNull("an HTML-only page used to be dropped for having no text part");
				call.Name.Should().Be("Mutual Aid");
				call.Address.Should().Be("23569 CO RD G");
				call.IncidentNumber.Should().Be("26-15412");
			}

			[Test]
			public async Task should_read_an_html_only_page_with_a_document_head()
			{
				// A full HTML document: the title and styles are not text, and must not run into the first line ("Resgrid
				// Pagep{margin:0;}Call: Mutual Aid"), which left no line starting "Call:" and dropped the page.
				var html = "<html><head><title>Resgrid Page</title><style>p{margin:0;}</style></head><body>" +
					"<p>Call: Mutual Aid</p><p>ADDR1: 23569 CO RD G</p><p>ID: 26-15412</p></body></html>";

				var call = await ImportActive911(new CallEmail { MessageId = "406", Subject = "Resgrid Page", TextBody = null, Body = html });

				call.Should().NotBeNull();
				call.Name.Should().Be("Mutual Aid");
				call.Address.Should().Be("23569 CO RD G");
				call.IncidentNumber.Should().Be("26-15412");
				call.Notes.Should().NotContain("margin").And.NotContain("Resgrid Page").And.NotContain("<");
			}

			[Test]
			public async Task should_read_an_html_only_page_with_an_empty_self_closing_title()
			{
				// "<title/>" read as an unclosed title block emptied the body and dropped the page.
				var html = "<html><head><title/></head><body><p>Call: Structure Fire</p><p>ADDR1: 100 Main St</p><p>ID: 26-1234</p></body></html>";

				var call = await ImportActive911(new CallEmail { MessageId = "408", Subject = "Resgrid Page", TextBody = null, Body = html });

				call.Should().NotBeNull();
				call.Name.Should().Be("Structure Fire");
				call.Address.Should().Be("100 Main St");
				call.IncidentNumber.Should().Be("26-1234");
			}

			[Test]
			public async Task should_read_an_html_only_page_laid_out_as_a_table()
			{
				// Label and value in two cells of one row, indented as a CAD template writes it. Each cell on its own line left
				// "Call:" with nothing after it: a call with no name, address or incident number.
				var html = "<html><body><table>\n" +
					"  <tr>\n    <td>Call:</td>\n    <td>Structure Fire</td>\n  </tr>\n" +
					"  <tr>\n    <td>ADDR1:</td>\n    <td>100 Main St</td>\n  </tr>\n" +
					"  <tr>\n    <td>ID:</td>\n    <td>26-1234</td>\n  </tr>\n" +
					"</table></body></html>";

				var call = await ImportActive911(new CallEmail { MessageId = "407", Subject = "Resgrid Page", TextBody = null, Body = html });

				call.Should().NotBeNull();
				call.Name.Should().Be("Structure Fire");
				call.Address.Should().Be("100 Main St");
				call.IncidentNumber.Should().Be("26-1234");
			}

			[Test]
			public async Task should_not_attach_a_message_without_an_incident_number_to_an_open_call()
			{
				// An open call entered by hand has no incident number; a page without an ID line used to update it instead of
				// creating a call.
				var openCall = new Call { CallId = 77, Name = "Manual call", IncidentNumber = null };

				var call = await ImportForBagley(BagleyEmail("Medical Fall", idLine: null), new List<Call> { openCall });

				call.Should().NotBeSameAs(openCall);
				call.CallId.Should().Be(0);
				call.Name.Should().Be("Medical Fall");
			}

			[Test]
			public async Task should_leave_matching_an_open_call_with_the_same_incident_number_to_the_cad_update_engine()
			{
				// The template only reads the email: whether a page with an open call's incident number updates that call is
				// EmailCallUpdateService's decision (cad-email-call-updates-plan.md D1; EmailCallUpdateServiceTests).
				var openCall = new Call { CallId = 78, Name = "Medical Fall", IncidentNumber = "00117-2026-00000474" };

				var call = await ImportForBagley(BagleyEmail("Medical Fall"), new List<Call> { openCall });

				call.Should().NotBeSameAs(openCall);
				call.CallId.Should().Be(0);
				call.IncidentNumber.Should().Be("00117-2026-00000474", "the engine matches on the incident number the template read");
			}

			[Test]
			public async Task should_work_for_ottawa_template()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody = "0001001 14:42:20 18-06-22 POCSAG-1  ALPHA   512  LT1 & FOY- MEDICAL ASSIST (47 LA RUE MILLS RD) UNC. MALE POST SEIZURE";
				email.Subject = "CALL";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var department = new Department();
				department.DepartmentId = 500;

				var prios = new List<DepartmentCallPriority>();
				prios.Add(new DepartmentCallPriority { DepartmentCallPriorityId = 500, Name = "MVA" });
				prios.Add(new DepartmentCallPriority { DepartmentCallPriorityId = 501, Name = "MEDICAL" });
				prios.Add(new DepartmentCallPriority { DepartmentCallPriorityId = 502, Name = "Unknown" });

				_ = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.OttawaKingstonToronto, email, mmId, _dispatchUsers, department, null, null, priority, prios, null, null);

				//call.Should().NotBeNull();
				//call.ReportingUserId.Should().Be(mmId);
				//call.IncidentNumber.Should().Be("2020-000698745-MED");
				//call.SourceIdentifier.Should().Be("100");
				//call.CallSource.Should().Be((int)CallSources.EmailImport);
				////call.Type.Should().Be("Medical/EMS");
				//call.Address.Should().Be("555 MAIN ST");
				//call.NatureOfCall.Should().NotBeNull();
				//call.Notes.Should().BeNull();
				//call.Name.Should().Be("Medical Unknown Problems");
				//call.Type.Should().Be("Medical");
				//call.Priority.Should().Be(501);
			}
		}

		[TestFixture]
		public class when_importing_an_ottawakingstonToronto_call : with_the_calls_email_factory
		{
			[Test]
			public async Task should_work_for_base_template()
			{
				CallEmail email = new CallEmail();
				email.MessageId = "100";
				email.TextBody = "0001001 14:42:20 18-06-22 POCSAG-1  ALPHA   512  LT1 & FOY- MEDICAL ASSIST (555 Main St) UNC. MALE POST SEIZURE";
				email.Subject = "CALL";

				string mmId = Guid.NewGuid().ToString();
				var priority = (int)CallPriority.High;

				var department = new Department();
				department.DepartmentId = 500;

				var prios = new List<DepartmentCallPriority>();
				prios.Add(new DepartmentCallPriority { DepartmentCallPriorityId = 500, Name = "MVA" });
				prios.Add(new DepartmentCallPriority { DepartmentCallPriorityId = 501, Name = "MEDICAL" });
				prios.Add(new DepartmentCallPriority { DepartmentCallPriorityId = 502, Name = "Unknown" });

				_ = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.OttawaKingstonToronto, email, mmId, _dispatchUsers, department, null, null, priority, prios, null, null);

				//call.Should().NotBeNull();
				//call.ReportingUserId.Should().Be(mmId);
				//call.IncidentNumber.Should().Be("2020-000698745-MED");
				//call.SourceIdentifier.Should().Be("100");
				//call.CallSource.Should().Be((int)CallSources.EmailImport);
				////call.Type.Should().Be("Medical/EMS");
				//call.Address.Should().Be("555 MAIN ST");
				//call.NatureOfCall.Should().NotBeNull();
				//call.Notes.Should().BeNull();
				//call.Name.Should().Be("Medical Unknown Problems");
				//call.Type.Should().Be("Medical");
				//call.Priority.Should().Be(501);

				//return true;
			}
		}

		[TestFixture]
		public class when_importing_a_resgrid_template_call : with_the_calls_email_factory
		{
			//ID | TYPE | PRIORITY | ADDRESS | MAPPAGE | NATURE | NOTES

			private List<DepartmentCallPriority> SystemPriorities()
			{
				return new List<DepartmentCallPriority>
				{
					new DepartmentCallPriority { DepartmentCallPriorityId = 0, Name = "Low" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 1, Name = "Medium" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 2, Name = "High", IsDefault = true },
					new DepartmentCallPriority { DepartmentCallPriorityId = 3, Name = "Emergency" }
				};
			}

			private List<DepartmentCallPriority> CustomPriorities()
			{
				return new List<DepartmentCallPriority>
				{
					new DepartmentCallPriority { DepartmentCallPriorityId = 500, Name = "MVA" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 501, Name = "Medical" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 502, Name = "Structure Fire" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 503, Name = "Retired", IsDeleted = true }
				};
			}

			private CallEmail BuildEmail(string body)
			{
				return new CallEmail
				{
					MessageId = "100",
					Subject = "Dispatch",
					Body = body,
					TextBody = body
				};
			}

			[Test]
			public async Task should_import_every_documented_value()
			{
				var email = BuildEmail("2020-1234 | MEDICAL | 3 | 155 Main St. Carson City, NV 89701 | 12B | 55 Y/O Male, Chest Pain | Caller is on scene");
				var mmId = Guid.NewGuid().ToString();

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, mmId, _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.ReportingUserId.Should().Be(mmId);
				call.SourceIdentifier.Should().Be("100");
				call.CallSource.Should().Be((int)CallSources.EmailImport);
				call.IncidentNumber.Should().Be("2020-1234");
				call.Type.Should().Be("MEDICAL");
				call.Priority.Should().Be((int)CallPriority.Emergency);
				call.Address.Should().Be("155 Main St. Carson City, NV 89701");
				call.MapPage.Should().Be("12B");
				call.NatureOfCall.Should().Be("55 Y/O Male, Chest Pain");
				call.Notes.Should().Be("Caller is on scene");
				call.Name.Should().Be("Emergency MEDICAL 2020-1234 ");
				call.Dispatches.Count.Should().Be(_dispatchUsers.Count);
			}

			[Test]
			public async Task should_import_the_documented_empty_value_example()
			{
				var body = " | MEDICAL | 3 | 155 Main St. Carson City, NV 89701 |  | 55 Y/O Male, Chest Pain, Diaphoretic, Conscious and abnormal breathing | ";
				var email = BuildEmail(body);

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.IncidentNumber.Should().BeNull();
				call.MapPage.Should().BeNull();
				call.Type.Should().Be("MEDICAL");
				call.Priority.Should().Be((int)CallPriority.Emergency);
				call.NatureOfCall.Should().Be("55 Y/O Male, Chest Pain, Diaphoretic, Conscious and abnormal breathing");

				// NOTES was not supplied, so the raw body stays in the notes like it always has.
				call.Notes.Should().Be(body);
			}

			[Test]
			public async Task should_use_the_department_default_when_the_priority_is_empty()
			{
				var email = BuildEmail("2020-1234 | MEDICAL |  | 155 Main St. Carson City, NV 89701 |  | Chest Pain | ");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.Medium, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.Priority.Should().Be((int)CallPriority.Medium);
				call.Name.Should().Be("Medium MEDICAL 2020-1234 ");
			}

			[Test]
			public async Task should_match_a_custom_call_priority_by_name()
			{
				var email = BuildEmail("2020-1234 | MEDICAL | structure fire | 155 Main St. Carson City, NV 89701 |  | Smoke showing | ");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, 501, CustomPriorities(), null, null);

				call.Should().NotBeNull();
				call.Priority.Should().Be(502);
				call.Name.Should().Be("Structure Fire MEDICAL 2020-1234 ");
			}

			[Test]
			public async Task should_match_a_custom_call_priority_by_identifier()
			{
				var email = BuildEmail("2020-1234 | MEDICAL | 500 | 155 Main St. Carson City, NV 89701 |  | Two vehicles | ");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, 501, CustomPriorities(), null, null);

				call.Should().NotBeNull();
				call.Priority.Should().Be(500);
			}

			[Test]
			public async Task should_fall_back_to_the_default_for_a_priority_the_department_does_not_own()
			{
				// 3 is the system Emergency identifier, but this department runs custom
				// priorities and has no priority 3 for dispatch to resolve against.
				var email = BuildEmail("2020-1234 | MEDICAL | 3 | 155 Main St. Carson City, NV 89701 |  | Chest Pain | ");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, 501, CustomPriorities(), null, null);

				call.Should().NotBeNull();
				call.Priority.Should().Be(501);
			}

			[Test]
			public async Task should_not_match_a_deleted_custom_call_priority()
			{
				var email = BuildEmail("2020-1234 | MEDICAL | Retired | 155 Main St. Carson City, NV 89701 |  | Chest Pain | ");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, 501, CustomPriorities(), null, null);

				call.Should().NotBeNull();
				call.Priority.Should().Be(501);
			}

			[Test]
			public async Task should_normalize_the_type_to_a_custom_call_type()
			{
				var email = BuildEmail("2020-1234 | medical | 3 | 155 Main St. Carson City, NV 89701 |  | Chest Pain | ");

				var callTypes = new List<CallType>
				{
					new CallType { CallTypeId = 10, Type = "Medical" },
					new CallType { CallTypeId = 11, Type = "Structure Fire" }
				};

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), callTypes, null);

				call.Should().NotBeNull();
				call.Type.Should().Be("Medical");
			}

			[Test]
			public async Task should_keep_a_type_that_is_not_a_configured_call_type()
			{
				var email = BuildEmail("2020-1234 | WILDLAND | 3 | 155 Main St. Carson City, NV 89701 |  | Chest Pain | ");

				var callTypes = new List<CallType>
				{
					new CallType { CallTypeId = 10, Type = "Medical" }
				};

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), callTypes, null);

				call.Should().NotBeNull();
				call.Type.Should().Be("WILDLAND");
			}

			[Test]
			public async Task should_keep_pipes_that_are_part_of_the_notes()
			{
				var email = BuildEmail("2020-1234 | MEDICAL | 3 | 155 Main St. Carson City, NV 89701 |  | Chest Pain | Unit 1 | Unit 2");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.NatureOfCall.Should().Be("Chest Pain");
				call.Notes.Should().Be("Unit 1 | Unit 2");
			}

			[Test]
			public async Task should_fall_back_when_the_body_is_not_the_resgrid_format()
			{
				var email = BuildEmail("Structure fire at 155 Main St.");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, 501, CustomPriorities(), null, null);

				call.Should().NotBeNull();
				call.Name.Should().Be("Dispatch");
				call.NatureOfCall.Should().Be("Structure fire at 155 Main St.");
				call.Notes.Should().Contain("WARNING: FALLBACK RESGRID EMAIL IMPORT!");

				// The fallback still has to land on a priority the department owns.
				call.Priority.Should().Be(501);
			}

			[Test]
			public async Task should_fall_back_to_the_type_when_the_nature_segment_is_empty()
			{
				// NatureOfCall is non-nullable on the Calls table, a CAD sending the segment blank
				// used to produce a null and fail the insert.
				var email = BuildEmail("2020-1234 | MEDICAL | 3 | 155 Main St. Carson City, NV 89701 | 12B |  | Caller is on scene");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.NatureOfCall.Should().Be("MEDICAL");
			}

			[Test]
			public async Task should_fall_back_to_the_subject_when_the_nature_and_type_segments_are_empty()
			{
				var email = BuildEmail("2020-1234 |  | 3 | 155 Main St. Carson City, NV 89701 | 12B |  | Caller is on scene");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.NatureOfCall.Should().Be("Dispatch");
			}

			[Test]
			public async Task should_fall_back_for_an_html_message_whose_markup_holds_pipes()
			{
				// MJML and Outlook wrap layout in <!--[if mso | IE]> conditional comments. Splitting the raw HTML on
				// those pipes read the message as the Resgrid format, with markup for the type ("IE]><table ...") and
				// the incident number; that type then overflowed SearchProjections.Category.
				var html = "<!doctype html><html><head><style>td { font-family: Ubuntu, Helvetica; }</style></head><body>" +
					"<!--[if mso | IE]><table align=\"center\" border=\"0\" role=\"presentation\" style=\"width:600px;\"><tr><td><![endif]-->" +
					"<div style=\"margin:0px auto;max-width:600px;\"><p>Your weekly summary is ready.</p></div>" +
					"<!--[if mso | IE]></td></tr></table><table align=\"center\"><tr><td><![endif]-->" +
					"<div><p>Thanks for using our service.</p></div>" +
					"<!--[if mso | IE]></td></tr></table><table align=\"center\"><tr><td><![endif]-->" +
					"<div><p>Manage your notification settings.</p></div>" +
					"<!--[if mso | IE]></td></tr></table><table align=\"center\"><tr><td><![endif]-->" +
					"<div><p>123 Example Road</p></div>" +
					"<!--[if mso | IE]></td></tr></table><table align=\"center\"><tr><td><![endif]-->" +
					"<!--[if mso | IE]></td></tr></table><![endif]--></body></html>";

				// Six pipes in the markup: enough segments for the raw split to have taken this for the Resgrid format.
				html.Split('|').Length.Should().BeGreaterThanOrEqualTo(6);
				var email = new CallEmail { MessageId = "100", Subject = "Weekly summary", Body = html, TextBody = null };

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.Type.Should().BeNull();
				call.IncidentNumber.Should().BeNull();
				call.Address.Should().BeNull();
				call.Name.Should().Be("Weekly summary");
				call.Notes.Should().Contain("WARNING: FALLBACK RESGRID EMAIL IMPORT!");
			}

			[Test]
			public async Task should_read_the_resgrid_format_from_the_text_of_an_html_message()
			{
				var html = "<html><body><div dir=\"ltr\">2020-1234 | MEDICAL | 3 | 155 Main St. Carson City, NV 89701 | 12B | " +
					"55 Y/O Male, Chest Pain | Caller is on scene<br></div></body></html>";
				var email = new CallEmail { MessageId = "100", Subject = "Dispatch", Body = html, TextBody = null };

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.IncidentNumber.Should().Be("2020-1234");
				call.Type.Should().Be("MEDICAL");
				call.Priority.Should().Be((int)CallPriority.Emergency);
				call.Address.Should().Be("155 Main St. Carson City, NV 89701");
				call.MapPage.Should().Be("12B");
				call.NatureOfCall.Should().Be("55 Y/O Male, Chest Pain");
				call.Notes.Should().Be("Caller is on scene");
			}

			[Test]
			public async Task should_keep_text_that_looks_like_markup_in_a_plain_text_body()
			{
				// A plain text message (Body is the text part) is not HTML: "<head>" here is what the CAD wrote, and
				// reading it as a document head dropped it and everything after it, leaving the nature to fall back.
				var email = BuildEmail("42|Fire|1|100 Main|A|<head> injury|Patient awake");

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.IncidentNumber.Should().Be("42");
				call.Type.Should().Be("Fire");
				call.Address.Should().Be("100 Main");
				call.NatureOfCall.Should().Be("<head> injury");
				call.Notes.Should().Be("Patient awake");
			}

			[Test]
			public async Task should_read_a_multipart_message_from_its_text_part()
			{
				// The inbound endpoint HTML-decodes the HTML part into Body, so the sender's escaped "&lt;head&gt; injury" arrives
				// there as a real <head> tag; reading that part as HTML dropped the nature and notes. The text part has it as written.
				var html = "<html><body><p>42|Fire|1|100 Main|A|<head> injury|Patient awake</p></body></html>";
				var text = "42|Fire|1|100 Main|A|<head> injury|Patient awake";
				var email = new CallEmail { MessageId = "100", Subject = "Dispatch", Body = html, TextBody = text };

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.IncidentNumber.Should().Be("42");
				call.Address.Should().Be("100 Main");
				call.NatureOfCall.Should().Be("<head> injury");
				call.Notes.Should().Be("Patient awake");
			}

			[Test]
			public async Task should_never_return_a_null_nature_or_name()
			{
				// Every segment blank and no subject to fall back on, the factory still has to hand
				// back values the Calls table will accept.
				var body = " |  |  |  |  |  | ";
				var email = new CallEmail { MessageId = "100", Subject = null, Body = body, TextBody = body };

				var call = await _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.Resgrid, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, (int)CallPriority.High, SystemPriorities(), null, null);

				call.Should().NotBeNull();
				call.NatureOfCall.Should().NotBeNull();
				call.Name.Should().NotBeNull();
			}
		}

		[TestFixture]
		public class when_importing_a_lowestoft_coast_guard_call : with_the_calls_email_factory
		{
			private static List<DepartmentCallPriority> SystemPriorities()
			{
				return new List<DepartmentCallPriority>
				{
					new DepartmentCallPriority { DepartmentCallPriorityId = 0, Name = "Low" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 1, Name = "Medium" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 2, Name = "High", IsDefault = true },
					new DepartmentCallPriority { DepartmentCallPriorityId = 3, Name = "Emergency" }
				};
			}

			private static List<DepartmentCallPriority> CustomPriorities()
			{
				return new List<DepartmentCallPriority>
				{
					new DepartmentCallPriority { DepartmentCallPriorityId = 500, Name = "Shout" },
					new DepartmentCallPriority { DepartmentCallPriorityId = 501, Name = "Training" }
				};
			}

			private Task<Call> Import(string body, int defaultPriority, List<DepartmentCallPriority> priorities)
			{
				// The sample shown for this format on Call Settings.
				var email = new CallEmail { MessageId = "200", Subject = "Full Team Page", Body = body };
				return _callEmailFactory.GenerateCallFromEmailText(CallEmailTypes.LowestoftCoastGuard, email, Guid.NewGuid().ToString(), _dispatchUsers,
					null, null, null, defaultPriority, priorities, null, null);
			}

			[Test]
			public async Task should_keep_the_priority_the_page_carries()
			{
				var call = await Import("3, Persons in water, Southwold, Muster at CRE", (int)CallPriority.High, SystemPriorities());

				call.Should().NotBeNull();
				call.Priority.Should().Be((int)CallPriority.Emergency, "the page's priority used to be overwritten by the department default");
				call.NatureOfCall.Should().Be("Persons in water");
				call.Address.Should().Be("Southwold, United Kingdom");
				call.Name.Should().Be("Full Team Page");
				call.Dispatches.Count.Should().Be(_dispatchUsers.Count);
			}

			[Test]
			public async Task should_match_a_custom_priority_by_name()
			{
				var call = await Import("Shout, Persons in water, Southwold", 501, CustomPriorities());

				call.Priority.Should().Be(500);
			}

			[Test]
			public async Task should_use_the_default_for_a_priority_the_department_does_not_own()
			{
				var call = await Import("3, Persons in water, Southwold", 501, CustomPriorities());

				call.Priority.Should().Be(501);
			}

			[Test]
			public async Task should_keep_an_address_that_already_names_the_country()
			{
				var call = await Import("2, Cliff rescue, Lowestoft United Kingdom", (int)CallPriority.High, SystemPriorities());

				call.Address.Should().Be("Lowestoft United Kingdom", "it used to be blanked");
			}
		}

	}
}
