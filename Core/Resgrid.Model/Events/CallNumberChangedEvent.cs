using System;

namespace Resgrid.Model.Events
{
	public sealed record CallNumberChangedEvent(int DepartmentId, int CallId, Guid JobId);
}
