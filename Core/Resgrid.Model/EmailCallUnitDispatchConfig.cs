using System;
using System.Collections.Generic;
using System.Linq;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <summary>
	/// Which units a call created from a dispatch email pages when the email named none (<see cref="EmailCallUnitDispatchConfig"/>).
	/// Persisted in <see cref="DepartmentSettingTypes.EmailCallUnitDispatch"/>; never renumber.
	/// </summary>
	public enum EmailCallUnitDispatchModes
	{
		/// <summary>As before the setting existed: only the units the email format or a run card put on the call.</summary>
		Off = 0,

		/// <summary>Every unit the address covers: the department's, or a group address's group and its child groups'.</summary>
		AllUnits = 1,

		/// <summary>Only the chosen units, and of those only the ones the address covers.</summary>
		SelectedUnits = 2
	}

	/// <summary>
	/// ProtoBuf-serialized <see cref="DepartmentSettingTypes.EmailCallUnitDispatch"/> (email-call-unit-dispatch-plan.md): whether a
	/// call an inbound dispatch email creates also pages units, so a Unit app alerts as the Responder app does. Applies only to an
	/// active call that has no unit after its email format and run card enrichment; a held (pending) call and a CAD update email are
	/// never touched. A missing or unreadable row means <see cref="EmailCallUnitDispatchModes.Off"/>.
	/// </summary>
	[ProtoContract]
	public class EmailCallUnitDispatchConfig
	{
		/// <summary>The most units a department can choose; more than any department's apparatus list.</summary>
		public const int MaxUnits = 500;

		/// <summary>An <see cref="EmailCallUnitDispatchModes"/> value.</summary>
		[ProtoMember(1)]
		public int Mode { get; set; }

		/// <summary>The chosen units for <see cref="EmailCallUnitDispatchModes.SelectedUnits"/>; ignored otherwise.</summary>
		[ProtoMember(2)]
		public List<int> UnitIds { get; set; } = new List<int>();

		/// <summary>The stored mode; an unknown value reads as Off.</summary>
		public EmailCallUnitDispatchModes GetMode()
		{
			return Enum.IsDefined(typeof(EmailCallUnitDispatchModes), Mode) ? (EmailCallUnitDispatchModes)Mode : EmailCallUnitDispatchModes.Off;
		}

		/// <summary>True when an email call can gain units: a mode other than Off, and for Selected at least one unit chosen.</summary>
		public bool IsOn()
		{
			var mode = GetMode();

			if (mode == EmailCallUnitDispatchModes.Off)
				return false;

			return mode == EmailCallUnitDispatchModes.AllUnits || (UnitIds != null && UnitIds.Any(x => x > 0));
		}

		/// <summary>A copy fit to store: a known mode, and positive, distinct unit ids (kept only for Selected), at most <see cref="MaxUnits"/>.</summary>
		public EmailCallUnitDispatchConfig Normalized()
		{
			var mode = GetMode();

			return new EmailCallUnitDispatchConfig
			{
				Mode = (int)mode,
				UnitIds = mode == EmailCallUnitDispatchModes.SelectedUnits
					? (UnitIds ?? new List<int>()).Where(x => x > 0).Distinct().Take(MaxUnits).ToList()
					: new List<int>()
			};
		}
	}
}
