namespace Resgrid.Model
{
	public enum ProcessLogTypes
	{
		ShiftNotifier = 1,
		TrainingNotifier = 2,

		/// <summary>A shift day's start reminder; the log id is the ShiftDayId (ShiftNotifier logs were keyed on the ShiftId).</summary>
		ShiftDayNotifier = 3,

		/// <summary>
		/// A shift day's start (shifts plan SM1): the lead-time reminder and the ShiftDayStarting trigger (356) went out; the log id is the
		/// ShiftDayId and the time the day's start instant, so a moved day fires again.
		/// </summary>
		ShiftDayStarting = 4
	}
}