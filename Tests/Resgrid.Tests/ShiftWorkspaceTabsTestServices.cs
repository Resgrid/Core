using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Moq;

namespace Resgrid.Tests
{
	/// <summary>
	/// What the Shifts workspace tab strip (<c>Resgrid.Web.ViewComponents.ShiftWorkspaceTabsViewComponent</c>) needs, so an in-process
	/// MVC harness can render a Shift sub-module _Shell: every one renders the strip in its module-navigation slot, and the view
	/// component is activated from the request's services before the page renders, so a harness without them fails the whole page.
	/// Every service the component's constructor takes that the harness has not registered becomes a loose mock (each module and
	/// right answers "no", so the strip shows the tabs every member sees). The localizer comes from the harness's localization and
	/// the terminology from <see cref="AdminAssistFieldHelpTestServices.AddDepartmentTerminologyStub"/>. The list is read from the
	/// constructor, so a new dependency needs no harness change. Harnesses that test the strip register their own first.
	/// </summary>
	internal static class ShiftWorkspaceTabsTestServices
	{
		public static IServiceCollection AddShiftWorkspaceTabsStubs(this IServiceCollection services)
		{
			// The workspace shell (ShiftWorkspace/_Shell) also renders the header actions menu (SM2 W3), from the same kind of services.
			var types = new[] { typeof(Resgrid.Web.ViewComponents.ShiftWorkspaceTabsViewComponent), typeof(Resgrid.Web.ViewComponents.ShiftWorkspaceActionsViewComponent) }
				.SelectMany(x => x.GetConstructors().Single().GetParameters().Select(p => p.ParameterType)).Distinct();
			foreach (var type in types)
			{
				if (type == typeof(Resgrid.Web.Helpers.IDepartmentTerminology)) continue;
				if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IStringLocalizer<>)) continue;
				if (!type.IsInterface || services.Any(d => d.ServiceType == type)) continue;
				var mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(type));
				services.AddSingleton(type, mock!.Object);
			}

			services.AddLocalization();
			services.AddDepartmentTerminologyStub();
			return services;
		}
	}
}
