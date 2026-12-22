using System;
using System.Collections.Generic;
using CommonServiceLocator;
using Moq;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Security.Audit20261005
{
	/// <summary>
	/// The static CustomStatesHelper classes resolve ICustomStateService through the global service locator. This scope
	/// supplies one for a test and puts the previous locator back on dispose, so a fixture depends neither on another test
	/// having set the locator nor leaks its own.
	/// </summary>
	internal sealed class CustomStatesLocatorScope : IDisposable
	{
		private readonly IServiceLocator _previous;

		public CustomStatesLocatorScope()
		{
			_previous = ServiceLocator.IsLocationProviderSet ? ServiceLocator.Current : null;

			var customStates = new Mock<ICustomStateService>();
			customStates.Setup(x => x.GetAllCustomStatesForDepartmentAsync(It.IsAny<int>())).ReturnsAsync(new List<CustomState>());
			customStates.Setup(x => x.GetCustomPersonnelStatusAsync(It.IsAny<int>(), It.IsAny<ActionLog>()))
				.ReturnsAsync(() => new CustomStateDetail { ButtonText = "Responding", ButtonColor = "label-success" });
			customStates.Setup(x => x.GetCustomPersonnelStaffingAsync(It.IsAny<int>(), It.IsAny<UserState>()))
				.ReturnsAsync(() => new CustomStateDetail { ButtonText = "Available", ButtonColor = "label-default" });

			var locator = new Mock<IServiceLocator>();
			locator.Setup(x => x.GetInstance<ICustomStateService>()).Returns(customStates.Object);
			ServiceLocator.SetLocatorProvider(() => locator.Object);
		}

		public void Dispose()
		{
			var previous = _previous;
			ServiceLocator.SetLocatorProvider(previous == null ? null : () => previous);
		}
	}
}
