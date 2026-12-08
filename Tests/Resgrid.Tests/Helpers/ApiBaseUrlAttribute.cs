using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;

namespace Resgrid.Tests.Helpers
{
	/// <summary>
	/// Runs each test with <c>SystemBehaviorConfig.ResgridApiBaseUrl</c> set to <paramref name="url"/> and restores the previous value
	/// afterwards. Tests that build a real <c>Startup</c> call <c>ConfigProcessor.LoadAndProcessConfig</c>, which copies the local machine's
	/// config file into the static fields, so an assertion on a callback URL fails when such a test ran first on a developer machine.
	/// </summary>
	[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
	public sealed class ApiBaseUrlAttribute : Attribute, ITestAction
	{
		private readonly string _url;
		private string _previous;

		public ApiBaseUrlAttribute(string url) => _url = url;

		public ActionTargets Targets => ActionTargets.Test;

		public void BeforeTest(ITest test)
		{
			_previous = Resgrid.Config.SystemBehaviorConfig.ResgridApiBaseUrl;
			Resgrid.Config.SystemBehaviorConfig.ResgridApiBaseUrl = _url;
		}

		public void AfterTest(ITest test) => Resgrid.Config.SystemBehaviorConfig.ResgridApiBaseUrl = _previous;
	}
}
