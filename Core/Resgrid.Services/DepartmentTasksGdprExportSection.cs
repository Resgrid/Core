using System.Collections.Generic;
using System.Threading.Tasks;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM10 tasks in a member's GDPR export ("workforce_tasks.json", §12.6): every task the member created, owned, claimed,
	/// completed, verified or cancelled, or whose timeline names them, in every state and whether or not Workforce Pro is still licensed.
	/// Built by <see cref="IDepartmentTasksService.GetMemberExportAsync"/>: titles and other operational columns as stored; descriptions and notes
	/// through the display path with no grant, so text Advanced Data Protection withholds stays redacted. Files are not included.
	/// </summary>
	public class DepartmentTasksGdprExportSection : IGdprExportSection
	{
		private readonly IDepartmentTasksService _tasks;

		public DepartmentTasksGdprExportSection(IDepartmentTasksService tasks)
		{
			_tasks = tasks;
		}

		public string EntryName => "workforce_tasks.json";

		public async Task<object> BuildAsync(string userId, int departmentId) =>
			await _tasks.GetMemberExportAsync(departmentId, userId) ?? new List<DepartmentTaskExportRow>();
	}
}
