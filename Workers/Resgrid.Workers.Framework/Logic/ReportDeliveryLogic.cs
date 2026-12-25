using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Workers.Framework.Workers.ReportDelivery;
using RestSharp;
using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Config;

namespace Resgrid.Workers.Framework.Logic
{
	public class ReportDeliveryLogic
	{
		private IScheduledTasksService _scheduledTasksService;
		private IEmailService _emailService;
		private IPdfProvider _pdfProvider;
		private IChecklistScheduledReportService _checklistReports;
		private readonly IBusinessOperationsAccessService _businessOperationsAccess;
		private readonly IDepartmentsService _departments;
		/// <summary>The task report builder (tests); null resolves it from a scope of its own for each delivery, as before.</summary>
		private readonly IDepartmentTaskScheduledReportService _departmentTaskReports;
		private readonly IUserProfileService _userProfiles;

		/// <summary>Resolves from the caller's per-run scope; the root scope would share one unit of work process-wide.</summary>
		public ReportDeliveryLogic(ILifetimeScope scope)
			: this(scope.Resolve<IScheduledTasksService>(), scope.Resolve<IEmailService>(), scope.Resolve<IPdfProvider>(),
				scope.Resolve<IChecklistScheduledReportService>(), scope.Resolve<IBusinessOperationsAccessService>(), scope.Resolve<IDepartmentsService>(),
				userProfiles: scope.Resolve<IUserProfileService>())
		{
		}
		public ReportDeliveryLogic(IScheduledTasksService tasks, IEmailService email, IPdfProvider pdf, IChecklistScheduledReportService checklistReports, IBusinessOperationsAccessService businessOperationsAccess, IDepartmentsService departments = null,
			IDepartmentTaskScheduledReportService departmentTaskReports = null, IUserProfileService userProfiles = null)
		{ _scheduledTasksService = tasks; _emailService = email; _pdfProvider = pdf; _checklistReports = checklistReports; _businessOperationsAccess = businessOperationsAccess; _departments = departments; _departmentTaskReports = departmentTaskReports; _userProfiles = userProfiles; }

		public async Task<Tuple<bool, string>> Process(ReportDeliveryQueueItem item)
		{
			// A scheduled report is department data mailed to its subscriber. A subscriber who has been removed, disabled or
			// hidden no longer receives it, whatever the report type; the occurrence is logged so it is not retried.
			if (item?.ScheduledTask != null && _departments != null)
			{
				try
				{
					var member = string.IsNullOrWhiteSpace(item.ScheduledTask.UserId) ? null : await _departments.GetDepartmentMemberAsync(item.ScheduledTask.UserId, item.ScheduledTask.DepartmentId, true);
					if (!DepartmentMemberStateHelper.IsActiveMember(member, item.ScheduledTask.DepartmentId))
					{
						await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
						return Tuple.Create(true, "Report subscriber is not an active department member.");
					}
				}
				catch (Exception ex) { Logging.LogException(ex, $"Report subscriber membership could not be verified for scheduled task {item.ScheduledTask.ScheduledTaskId} in department {item.ScheduledTask.DepartmentId}."); return Tuple.Create(false, "Report subscriber membership could not be verified."); }
			}

			// Every report goes to its subscriber's account email, which an administrator can type when adding a person: it is
			// mailed only once its owner verified it (NULL is unverified, as for every send). Logged so it is not retried.
			if (item?.ScheduledTask != null && _userProfiles != null)
			{
				try
				{
					var profile = string.IsNullOrWhiteSpace(item.ScheduledTask.UserId) ? null : await _userProfiles.GetProfileByUserIdAsync(item.ScheduledTask.UserId, true);
					if (profile == null || !profile.EmailVerified.IsContactMethodAllowedForSending())
					{
						await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
						return Tuple.Create(true, "Report subscriber has not verified their email address.");
					}
				}
				catch (Exception ex) { Logging.LogException(ex, $"Report subscriber email verification could not be read for scheduled task {item.ScheduledTask.ScheduledTaskId} in department {item.ScheduledTask.DepartmentId}."); return Tuple.Create(false, "Report subscriber email verification could not be read."); }
			}

			if (item?.ScheduledTask?.Data is "6" or "7" or "8" or "9" or "10" or "11" or "12" or "13")
			{
				try
				{
					if (item.Department?.DepartmentId != item.ScheduledTask.DepartmentId || !ConfigHelper.CanTransmit(item.ScheduledTask.DepartmentId)) return Tuple.Create(false, "Inventory report delivery is unavailable.");
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					var reports = scope.Resolve<IInventoryScheduledReportService>();
					var notification = await reports.BuildAsync(item.ScheduledTask);
					await reports.ValidateAsync(item.ScheduledTask);
					if (!await _emailService.SendReportDeliveryAsync(notification, item.ScheduledTask.DepartmentId, $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Inventory/Operations?tab=Reports", notification.Subject))
						return Tuple.Create(false, "Inventory scheduled report delivery failed.");
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
					return Tuple.Create(true, "");
				}
				catch (Exception ex) { Logging.LogError($"Inventory scheduled report delivery failed: {ex.GetType().FullName}."); return Tuple.Create(false, "Inventory scheduled report delivery failed."); }
			}
			// Industrial ERT G11 MR2 (17): the ERT management report, counts only, for Readiness Pro departments.
			if (item?.ScheduledTask?.Data == "17")
			{
				try
				{
					if (item.Department?.DepartmentId != item.ScheduledTask.DepartmentId || !ConfigHelper.CanTransmit(item.ScheduledTask.DepartmentId)) return Tuple.Create(false, "ERT management report delivery is unavailable.");
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					var notification = await scope.Resolve<IErtManagementReportService>().BuildScheduledAsync(item.ScheduledTask);
					// A refused send (no attachment, provider rejection) is a failed run, retried; only a delivered report logs the occurrence.
					if (!await _emailService.SendReportDeliveryAsync(notification, item.ScheduledTask.DepartmentId, $"{SystemBehaviorConfig.ResgridBaseUrl}/User/ErtReport/Index", notification.Subject))
						return Tuple.Create(false, "ERT management report delivery failed.");
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
					return Tuple.Create(true, "");
				}
				catch (Resgrid.Model.WorkOrders.WorkOrderException ex) when (ex.StatusCode is 402 or 403)
				{
					// No Readiness Pro or the subscriber can no longer receive it: log the occurrence so it is not retried. The skip only
					// succeeds once that log is written; a failed write is a failed run (retried), never an exception out of Process.
					try { await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask); }
					catch (Exception logEx)
					{
						Logging.LogException(logEx, $"ERT management report skip could not be logged for scheduled task {item.ScheduledTask.ScheduledTaskId} in department {item.ScheduledTask.DepartmentId}.");
						return Tuple.Create(false, "ERT management report skip could not be logged.");
					}
					return Tuple.Create(true, "ERT management report skipped: " + ex.Code);
				}
				catch (Exception ex) { Logging.LogError($"ERT management report delivery failed: {ex.GetType().FullName}."); return Tuple.Create(false, "ERT management report delivery failed."); }
			}
			// Workforce Pro SM10b (18): "Task completion and overdue", the managers' report by owner, counts only. The Tasks report gate is applied to the
			// subscriber (Workforce Pro offered with Workforce.Tasks, Manage tasks, a seat while licensed); one who no longer passes it is skipped, logged.
			if (item?.ScheduledTask?.Data == ((int)ReportTypes.DepartmentTaskCompletion).ToString())
			{
				try
				{
					if (item.Department?.DepartmentId != item.ScheduledTask.DepartmentId || !ConfigHelper.CanTransmit(item.ScheduledTask.DepartmentId)) return Tuple.Create(false, "Task report delivery is unavailable.");
					using var scope = _departmentTaskReports == null ? Bootstrapper.GetKernel().BeginLifetimeScope() : null;
					var reports = _departmentTaskReports ?? scope.Resolve<IDepartmentTaskScheduledReportService>();
					var notification = await reports.BuildScheduledAsync(item.ScheduledTask);
					// A refused send (no attachment, provider rejection) is a failed run, retried; only a delivered report logs the occurrence.
					if (!await _emailService.SendReportDeliveryAsync(notification, item.ScheduledTask.DepartmentId, $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Tasks/Reports", notification.Subject))
						return Tuple.Create(false, "Task report delivery failed.");
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
					return Tuple.Create(true, "");
				}
				catch (Resgrid.Model.DepartmentTasks.DepartmentTaskException ex) when (ex.StatusCode is 402 or 403 or 404)
				{
					// Not offered, the module off, or the subscriber lost Manage tasks or the seat: log the occurrence so it is not retried. The skip only
					// succeeds once that log is written; a failed write is a failed run (retried), never an exception out of Process.
					try { await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask); }
					catch (Exception logEx)
					{
						Logging.LogException(logEx, $"Task report skip could not be logged for scheduled task {item.ScheduledTask.ScheduledTaskId} in department {item.ScheduledTask.DepartmentId}.");
						return Tuple.Create(false, "Task report skip could not be logged.");
					}
					return Tuple.Create(true, "Task report skipped: " + ex.Code);
				}
				catch (Exception ex) { Logging.LogError($"Task report delivery failed: {ex.GetType().FullName}."); return Tuple.Create(false, "Task report delivery failed."); }
			}
			// Lifeguard use case G4 (19): the USLA annual statistics, counts only, as a PDF. A department without Records or a lifeguard daily log
			// definition, or a subscriber who can no longer run Record reports or export Records (the mailed PDF is an export), is skipped and the
			// occurrence logged so it is not retried.
			if (item?.ScheduledTask?.Data == ((int)ReportTypes.UslaAnnualStatistics).ToString())
			{
				try
				{
					if (item.Department?.DepartmentId != item.ScheduledTask.DepartmentId || !ConfigHelper.CanTransmit(item.ScheduledTask.DepartmentId)) return Tuple.Create(false, "USLA statistics delivery is unavailable.");
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					var reports = scope.Resolve<IUslaStatisticsService>();
					var notification = await reports.BuildScheduledAsync(item.ScheduledTask);
					// A refused send (no attachment, provider rejection) is a failed run, retried; only a delivered report logs the occurrence.
					if (!await _emailService.SendReportDeliveryAsync(notification, item.ScheduledTask.DepartmentId, $"{SystemBehaviorConfig.ResgridBaseUrl}/User/RecordSavedReports/Usla", notification.Subject))
						return Tuple.Create(false, "USLA statistics delivery failed.");
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
					return Tuple.Create(true, "");
				}
				catch (Exception ex) when (ex is UnauthorizedAccessException or UslaStatisticsUnavailableException)
				{
					try { await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask); }
					catch (Exception logEx)
					{
						Logging.LogException(logEx, $"USLA statistics skip could not be logged for scheduled task {item.ScheduledTask.ScheduledTaskId} in department {item.ScheduledTask.DepartmentId}.");
						return Tuple.Create(false, "USLA statistics skip could not be logged.");
					}
					return Tuple.Create(true, "USLA statistics skipped: " + ex.GetType().Name);
				}
				catch (Exception ex) { Logging.LogError($"USLA statistics delivery failed: {ex.GetType().FullName}."); return Tuple.Create(false, "USLA statistics delivery failed."); }
			}
			// Workforce Pro SM7 (20, 21): labor hours by member and pay period, and the working time average, hours only, as a PDF. The time and pay
			// gate is applied to the subscriber (offered with Workforce.Timecards, licensed, Manage pay setup or Approve timecards, their approval
			// scope); a department or subscriber that no longer passes it is skipped and the occurrence logged so it is not retried.
			if (Resgrid.Services.WorkforceLaborScheduledReportService.IsLaborReport(item?.ScheduledTask?.Data))
			{
				try
				{
					if (item.Department?.DepartmentId != item.ScheduledTask.DepartmentId || !ConfigHelper.CanTransmit(item.ScheduledTask.DepartmentId)) return Tuple.Create(false, "Labor report delivery is unavailable.");
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					var notification = await scope.Resolve<IWorkforceLaborScheduledReportService>().BuildScheduledAsync(item.ScheduledTask);
					// A refused send (no attachment, provider rejection) is a failed run, retried; only a delivered report logs the occurrence.
					if (!await _emailService.SendReportDeliveryAsync(notification, item.ScheduledTask.DepartmentId, $"{SystemBehaviorConfig.ResgridBaseUrl}/User/TimePayReports/Index", notification.Subject))
						return Tuple.Create(false, "Labor report delivery failed.");
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
					return Tuple.Create(true, "");
				}
				catch (Resgrid.Model.WorkforcePay.WorkforcePayException ex) when (ex.StatusCode is 402 or 403 or 404)
				{
					// Not offered, timecards off, the add-on lapsed, or the subscriber lost Manage pay setup and Approve timecards: log the occurrence so it
					// is not retried. The skip only succeeds once that log is written; a failed write is a failed run (retried).
					try { await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask); }
					catch (Exception logEx)
					{
						Logging.LogException(logEx, $"Labor report skip could not be logged for scheduled task {item.ScheduledTask.ScheduledTaskId} in department {item.ScheduledTask.DepartmentId}.");
						return Tuple.Create(false, "Labor report skip could not be logged.");
					}
					return Tuple.Create(true, "Labor report skipped: " + ex.Code);
				}
				catch (Exception ex) { Logging.LogError($"Labor report delivery failed: {ex.GetType().FullName}."); return Tuple.Create(false, "Labor report delivery failed."); }
			}
			// Shifts SM9 free packs (22, 23): the annual service credit report (activity points, after a bounded credit sync) and the response
			// objectives report (last 30 days), points, counts and times only, as a PDF. The pack must be on and the subscriber must still hold the
			// right (Manage Activity Points / department admin); otherwise the occurrence is logged and skipped so it is not retried.
			if (Resgrid.Services.ShiftPackScheduledReportService.IsPackReport(item?.ScheduledTask?.Data))
			{
				try
				{
					if (item.Department?.DepartmentId != item.ScheduledTask.DepartmentId || !ConfigHelper.CanTransmit(item.ScheduledTask.DepartmentId)) return Tuple.Create(false, "Shift pack report delivery is unavailable.");
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					var notification = await scope.Resolve<IShiftPackScheduledReportService>().BuildScheduledAsync(item.ScheduledTask);
					// The link follows the report that was built (the task as re-read then), not the queued copy's type.
					var page = (notification as Resgrid.Services.ShiftPackReportNotification)?.LivePath ?? Resgrid.Services.ShiftPackScheduledReportService.LivePath(
						item.ScheduledTask.Data == ((int)ReportTypes.VolunteerServiceCredit).ToString() ? ReportTypes.VolunteerServiceCredit : ReportTypes.ResponseObjectives);
					// A refused send is a failed run, retried; only a delivered report logs the occurrence.
					if (!await _emailService.SendReportDeliveryAsync(notification, item.ScheduledTask.DepartmentId, $"{SystemBehaviorConfig.ResgridBaseUrl}{page}", notification.Subject))
						return Tuple.Create(false, "Shift pack report delivery failed.");
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
					return Tuple.Create(true, "");
				}
				catch (Resgrid.Model.ShiftPacks.ShiftPackException ex) when (ex.StatusCode is 403 or 404)
				{
					// The pack is off, the program or objective set is gone, or the subscriber lost the right: log the occurrence so it is not retried.
					// The skip only succeeds once that log is written; a failed write is a failed run (retried).
					try { await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask); }
					catch (Exception logEx)
					{
						Logging.LogException(logEx, $"Shift pack report skip could not be logged for scheduled task {item.ScheduledTask.ScheduledTaskId} in department {item.ScheduledTask.DepartmentId}.");
						return Tuple.Create(false, "Shift pack report skip could not be logged.");
					}
					return Tuple.Create(true, "Shift pack report skipped: " + ex.Code);
				}
				catch (Exception ex) { Logging.LogError($"Shift pack report delivery failed: {ex.GetType().FullName}."); return Tuple.Create(false, "Shift pack report delivery failed."); }
			}
			// Only a static PDF notice and authenticated link leave the system. No checklist data is emailed.
			if (item?.ScheduledTask?.Data is "4" or "5")
			{
				try
				{
					if (item.Department?.DepartmentId != item.ScheduledTask.DepartmentId || !ConfigHelper.CanTransmit(item.ScheduledTask.DepartmentId)) return Tuple.Create(false, "Checklist report delivery is unavailable.");
					var notification = await _checklistReports.BuildAsync(item.ScheduledTask);
					if (!await _emailService.SendReportDeliveryAsync(notification, item.ScheduledTask.DepartmentId, $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Checklists/Compliance", notification.Subject))
						return Tuple.Create(false, "Checklist scheduled report delivery failed.");
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
					return Tuple.Create(true, "");
				}
				catch (Exception ex) { Logging.LogError($"Checklist scheduled report delivery failed: {ex.GetType().FullName}."); return Tuple.Create(false, "Checklist scheduled report delivery failed."); }
			}
			bool success = true;
			string result = "";

			if (item != null && item.ScheduledTask != null)
			{
				try
				{
					if (item.ScheduledTask.Data == ((int)ReportTypes.Certifications).ToString()
						&& await _businessOperationsAccess.IsEnabledAsync(item.ScheduledTask.DepartmentId))
					{
						// Record the skipped occurrence so an existing legacy schedule does not retry or send a retired report.
						await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
						return Tuple.Create(true, "");
					}

					if (ConfigHelper.CanTransmit(item.Department.DepartmentId))
					{
						var client = new RestClient(Config.SystemBehaviorConfig.ResgridBaseUrl);
					var request = new RestRequest("User/Reports/InternalRunReport", Method.Get);
					request.AddParameter("type", item.ScheduledTask.Data);
					request.AddParameter("departmentId", item.Department.DepartmentId);
					// The subscriber: the endpoint shows what that member may see (contact details need View Personal Info).
					request.AddParameter("userId", item.ScheduledTask.UserId);
					request.AddHeader("X-Internal-Reports-Token", Config.SecurityConfig.InternalReportsToken);

						var response = await client.ExecuteAsync(request);

						if (response.IsSuccessful && !string.IsNullOrWhiteSpace(response.Content))
						{
							//var content =
							//	response.Content.Replace(
							//		"<script type=\"text/javascript\">//<![CDATA[try { if (!window.CloudFlare) { var CloudFlare =[{ verbose: 0,p: 0,byc: 0,owlid: \"cf\",bag2: 1,mirage2: 0,oracle: 0,paths: { cloudflare: \"/cdn-cgi/nexp/dok3v=1613a3a185/\"},atok: \"ab24e007e451de77ff7ceb381c2348f0\",petok: \"80b990bdd3e004d336674babd22922ae48e99033-1471055012-1800\",zone: \"resgrid.com\",rocket: \"0\",apps: { \"ga_key\":{ \"ua\":\"UA-5288869-4\",\"ga_bs\":\"2\"},\"abetterbrowser\":{ \"config\":\"none\"} },sha2test: 0}]; !function(a, b){ a = document.createElement(\"script\"),b = document.getElementsByTagName(\"script\")[0],a.async = !0,a.src = \"//ajax.cloudflare.com/cdn-cgi/nexp/dok3v=0489c402f5/cloudflare.min.js\",b.parentNode.insertBefore(a, b)} ()} } catch (e) { };//]]></script>", "");

							Regex rRemScript = new Regex(@"<script[^>]*>[\s\S]*?</script>");
							var content = rRemScript.Replace(response.Content, "");

							var systemNotificaiton = new EmailNotification();
							systemNotificaiton.Subject = string.Format("Resgrid {0} Report for {1} ", ((ReportTypes)int.Parse(item.ScheduledTask.Data)), DateTime.UtcNow.TimeConverter(item.Department));

							string fileName = string.Format("{0}Report_{1}.pdf", ((ReportTypes)int.Parse(item.ScheduledTask.Data)),
								DateTime.UtcNow.TimeConverter(item.Department));

							fileName = fileName.Replace(" ", "_");
							fileName = fileName.Replace("/", "");
							fileName = fileName.Replace(":", "");

							systemNotificaiton.To = item.Email;
							systemNotificaiton.AttachmentName = fileName;
							systemNotificaiton.AttachmentData = _pdfProvider.ConvertHtmlToPdf(content);

							string reportUrl = "";
							switch ((ReportTypes)int.Parse(item.ScheduledTask.Data))
							{
								case ReportTypes.Staffing:
									reportUrl = $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Reports/StaffingReport";
									break;
								case ReportTypes.Personnel:
									reportUrl = $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Reports/PersonnelReport";
									break;
								case ReportTypes.Certifications:
									reportUrl = $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Reports/CertificationsReport";
									break;
								case ReportTypes.ShiftReadiness:
									reportUrl = $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Reports/UpcomingShiftReadinessReport";
									break;
								case ReportTypes.CertificationCompliance:
									reportUrl = $"{SystemBehaviorConfig.ResgridBaseUrl}/User/Reports/CertificationComplianceReport";
									break;
							}

							// Logged as run only when it went out, so a refused send is tried again.
							if (!await _emailService.SendReportDeliveryAsync(systemNotificaiton, item.Department.DepartmentId, reportUrl, ((ReportTypes)int.Parse(item.ScheduledTask.Data)).ToString()))
							{
								success = false;
								result = "Report delivery failed.";
							}
						}
						else { success = false; result = "Report generation failed."; }
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
					result = ex.ToString();
					success = false;
				}

				if (success)
					await _scheduledTasksService.CreateScheduleTaskLogAsync(item.ScheduledTask);
			}

			return new Tuple<bool, string>(success, result);
		}
	}
}
