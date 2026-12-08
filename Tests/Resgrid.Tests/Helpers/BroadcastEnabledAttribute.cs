using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace Resgrid.Tests.Helpers
{
	/// <summary>
	/// Runs each test with <c>SystemBehaviorConfig.DoNotBroadcast</c> off and restores the previous value afterwards. Fixtures built on
	/// <c>TestBase</c> switch the static on and never restore it, so a fixture that asserts on sent notices fails whenever one of them ran
	/// first in the same process.
	/// </summary>
	[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
	public sealed class BroadcastEnabledAttribute : Attribute, ITestAction
	{
		private bool _previous;

		public ActionTargets Targets => ActionTargets.Test;

		public void BeforeTest(ITest test)
		{
			_previous = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
		}

		public void AfterTest(ITest test) => Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = _previous;
	}
}
