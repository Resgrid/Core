using System.Collections.Generic;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Web.Areas.User.Models.Help;

public sealed record ReleaseActionEntry(string Version, string ReleaseTitle, string Variant, ReleaseItemView Item, bool Resolved, bool Overdue);

public sealed record ReleaseHistoryModel(
	ReleaseHistory History,
	ReleaseView Selected,
	string Product,
	string Variant,
	string Platform,
	string Category,
	string Month,
	bool ActionsOnly = false,
	bool IsDepartmentAdmin = false,
	ReleaseUpdate CoreUpdate = null,
	IReadOnlyList<ReleaseActionEntry> ActionItems = null);
