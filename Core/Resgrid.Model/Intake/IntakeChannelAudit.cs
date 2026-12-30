using System;
using Newtonsoft.Json;
using Resgrid.Model.Events;

namespace Resgrid.Model
{
	/// <summary>
	/// The audit event for one change to an intake channel: created, updated (switched on or off and a new webhook secret included) or
	/// deleted. The snapshot is flat, so the audit log lists each changed field, and never carries a webhook's secret or its URL token.
	/// </summary>
	public static class IntakeChannelAudit
	{
		/// <summary>The channel as audited, taken before a change (services update the row they read in place).</summary>
		public static string Snapshot(IntakeChannel channel, string change = null)
		{
			if (channel == null)
				return null;

			var webhook = channel.ChannelType == (int)IntakeChannelTypes.Webhook;
			return JsonConvert.SerializeObject(new
			{
				channel.IntakeChannelId,
				channel.Name,
				channel.Description,
				ChannelType = Enum.IsDefined(typeof(IntakeChannelTypes), channel.ChannelType) ? ((IntakeChannelTypes)channel.ChannelType).ToString() : channel.ChannelType.ToString(),
				Address = webhook ? null : channel.Address,
				ProcessingMode = Enum.IsDefined(typeof(IntakeProcessingModes), channel.ProcessingMode) ? ((IntakeProcessingModes)channel.ProcessingMode).ToString() : channel.ProcessingMode.ToString(),
				channel.TemplateFormat,
				channel.AllowedSenders,
				channel.DefaultPriority,
				channel.DefaultCallTypeId,
				channel.SendAcknowledgement,
				channel.CadUpdates,
				WebhookSecretSet = webhook ? !string.IsNullOrWhiteSpace(channel.WebhookSecretProtected) : (bool?)null,
				channel.IsEnabled,
				Change = change
			});
		}

		/// <summary>The event for a change from <paramref name="before"/> to <paramref name="after"/> (null = the channel did not or no longer exists).</summary>
		public static AuditEvent Event(int departmentId, string userId, string before, string after) => new AuditEvent
		{
			DepartmentId = departmentId,
			UserId = string.IsNullOrWhiteSpace(userId) ? DedicatedNumberActor.SystemUserId : userId,
			Type = before == null ? AuditLogTypes.IntakeChannelCreated : after == null ? AuditLogTypes.IntakeChannelDeleted : AuditLogTypes.IntakeChannelUpdated,
			Before = before,
			After = after,
			ServerName = Environment.MachineName,
			Successful = true
		};
	}
}
