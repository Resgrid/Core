using System;
using System.Collections.Generic;
using System.Threading;
using Moq;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	internal static class AdmissionFixture
	{
		internal static IShiftAdmissionService Create(IShiftDaysRepository days, IShiftSignupRepository signups,
			IDepartmentsService departments, IDepartmentSettingsService settings, IPersonnelRolesService roles, Lazy<IRosterService> roster,
			Mock<ILaborRulesService> labor = null, IUnitOfWork unitOfWork = null, Mock<IAuthorizationService> authorization = null)
		{
			labor ??= new Mock<ILaborRulesService>();
			labor.Setup(x => x.GateAsync(It.IsAny<IEnumerable<LaborRuleCheckInput>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(LaborRuleGate.Open);
			if (authorization == null)
			{
				authorization = new Mock<IAuthorizationService>();
				authorization.Setup(x => x.GetShiftManagementScopeAsync(It.IsAny<string>(), It.IsAny<int>()))
					.ReturnsAsync(new ShiftManagementScope { AllGroups = true });
			}
			return new ShiftAdmissionService(unitOfWork ?? Mock.Of<IUnitOfWork>(), days, signups, roster, departments, settings, roles,
				new Lazy<ILaborRulesService>(() => labor.Object), new Lazy<IAuthorizationService>(() => authorization.Object));
		}
	}
}
