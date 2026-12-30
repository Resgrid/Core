using System;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using System.Collections.Generic;

namespace Resgrid.Workers.Framework.Logic
{
	public class BroadcastMessageLogic
	{
		public static async Task<bool> ProcessMessageQueueItem(MessageQueueItem mqi)
		{
			// Own scope per message: root-scope services would share the process-wide root unit of work.
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			var _communicationService = scope.Resolve<ICommunicationService>();

			if (mqi != null && mqi.Message == null && mqi.MessageId != 0)
			{
				var messageService = scope.Resolve<IMessageService>();
				mqi.Message = await messageService.GetMessageByIdAsync(mqi.MessageId);
			}

			if (mqi != null && mqi.Message != null)
			{
				if (mqi.Message.MessageRecipients == null || mqi.Message.MessageRecipients.Count <= 0)
				{
					var messageService = scope.Resolve<IMessageService>();
					mqi.Message = await messageService.GetMessageByIdAsync(mqi.Message.MessageId);
				}

				// If we didn't get any profiles chances are the message size was too big for Azure, get selected profiles now.
				if (mqi.Profiles == null)
				{
					var userProfileService = scope.Resolve<IUserProfileService>();

					if (mqi.Message.MessageRecipients != null && mqi.Message.MessageRecipients.Any())
					{
						List<string> profilesToGet = new List<string>(mqi.Message.MessageRecipients.Select(x => x.UserId));
						profilesToGet.Add(mqi.Message.SendingUserId);

						mqi.Profiles = (await userProfileService.GetSelectedUserProfilesAsync(profilesToGet)).ToList();
					}
					else
					{
						mqi.Profiles = (await userProfileService.GetAllProfilesForDepartmentAsync(mqi.DepartmentId)).Select(x => x.Value).ToList();
					}
				}

				string name = string.Empty;
				if (!String.IsNullOrWhiteSpace(mqi.Message.SendingUserId))
				{
					var profile = mqi.Profiles.FirstOrDefault(x => x.UserId == mqi.Message.SendingUserId);

					if (profile != null)
						name = profile.FullName.AsFirstNameLastName;
				}

				if (mqi.Message.ReceivingUserId != null && (mqi.Message.Recipients == null || !mqi.Message.Recipients.Any()))
				{
					if (mqi.Profiles != null)
					{
						var sendingToProfile = mqi.Profiles.FirstOrDefault(x => x.UserId == mqi.Message.ReceivingUserId);
						var departmentService = scope.Resolve<IDepartmentsService>();
						var department = await departmentService.GetDepartmentByIdAsync(mqi.DepartmentId);

						if (sendingToProfile != null)
						{
							await _communicationService.SendMessageAsync(mqi.Message, name, mqi.DepartmentTextNumber, mqi.DepartmentId, sendingToProfile, department);
						}
						else
						{
							var userProfileService = scope.Resolve<IUserProfileService>();
							var sender = await userProfileService.GetProfileByUserIdAsync(mqi.Message.SendingUserId);

							if (sender != null)
								name = sender.FullName.AsFirstNameLastName;

							//TODO: What to do here, I don't know why this path is empty. -SJ
						}
					}
				}
				else if (mqi.Message.MessageRecipients != null && mqi.Message.MessageRecipients.Any())
				{
					var departmentService = scope.Resolve<IDepartmentsService>();
					var department = await departmentService.GetDepartmentByIdAsync(mqi.DepartmentId);

					var steps = new BroadcastSteps($"Message {mqi.Message.MessageId}");
					foreach (var recipient in mqi.Message.MessageRecipients)
					{
						var sendingToProfile = mqi.Profiles.FirstOrDefault(x => x.UserId == recipient.UserId);

						if (sendingToProfile != null)
						{
							// One recipient's fault neither stops the ones after them nor sends the message back to the queue, which would
							// repeat it to everyone before them. SendMessageAsync guards each channel, so it only throws before it sent anything.
							await steps.RunAsync($"recipient {recipient.UserId}", async () =>
							{
								mqi.Message.ReceivingUserId = recipient.UserId;
								await _communicationService.SendMessageAsync(mqi.Message, name, mqi.DepartmentTextNumber, mqi.DepartmentId, sendingToProfile, department);
							});
						}
					}

					// Only a message no recipient's turn got through for may go back to the queue: there is no one it could reach twice.
					if (await steps.RetryFailedAsync() > 0 && steps.Completed == 0)
						throw new InvalidOperationException($"Message {mqi.Message.MessageId} broadcast reached nobody and had failed steps; the queue will try it again.");
				}
			}

			_communicationService = null;
			return true;
		}
	}
}
