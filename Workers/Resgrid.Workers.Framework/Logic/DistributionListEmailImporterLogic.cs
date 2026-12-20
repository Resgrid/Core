using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Workers.Framework.Workers.DistributionList;
using Resgrid.Model.Identity;
using System;
using System.Threading.Tasks;
using Autofac;

namespace Resgrid.Workers.Framework.Logic
{
	public class DistributionListEmailImporterLogic
	{
		public async Task<Tuple<bool, string>> Process(DistributionListQueueItem item)
		{
			bool success = true;
			string result = "";

			if (item?.List != null)
			{
				if (item.List.Type == null || item.List.Type == (int)DistributionListTypes.External)
				{
					try
					{
						// Own scope per item: root-scope services would share the process-wide root unit of work.
						using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
						var distributionListProvider = scope.Resolve<IDistributionListProvider>();
						var emailService = scope.Resolve<IEmailService>();
						var usersService = scope.Resolve<IUsersService>();
						var distributionListsService = scope.Resolve<IDistributionListsService>();
						var departmentsService = scope.Resolve<IDepartmentsService>();
						var departmentAbuseLimiter = scope.Resolve<IDepartmentAbuseLimiter>();

						var emails = distributionListProvider.GetNewMessagesFromMailbox(item.List);

						if (emails != null && emails.Count > 0)
						{
							var listMembers = await distributionListsService.GetAllListMembersByListIdAsync(item.List.DistributionListId);
							// Only members whose address its owner verified (see DistributionListLogic.IsVerified).
							var profiles = await scope.Resolve<IUserProfileService>().GetAllProfilesForDepartmentAsync(item.List.DepartmentId);
							var department = await departmentsService.GetDepartmentByIdAsync(item.List.DepartmentId, false);
							foreach (var email in emails)
							{
								// Each mailbox email counts against the department's inbound cap, as for the hosted list addresses;
								// past it the email is not passed on (it has already been taken from the mailbox).
								if (!await departmentAbuseLimiter.TryAcquireInboundMessageAsync(department))
									continue;

								foreach (var member in listMembers)
								{
									if (!DistributionListLogic.IsVerified(profiles, member.UserId))
										continue;

									IdentityUser membership = null;
									if (member.User != null && member.User != null)
										membership = member.User;
									else
										membership = usersService.GetMembershipByUserId(member.UserId);

									if (membership != null && !String.IsNullOrWhiteSpace(membership.Email))
										await emailService.SendDistributionListEmail(email, membership.Email, item.List.Name, $"Resgrid ({item.List.Name}) List", $"{item.List.EmailAddress}@{Config.InboundEmailConfig.ListsDomain}");
								}
							}
						}
					}
					catch (Exception ex)
					{
						success = false;
						result = ex.ToString();
					}
				}
			}

			return new Tuple<bool, string>(success, result);
		}
	}
}
