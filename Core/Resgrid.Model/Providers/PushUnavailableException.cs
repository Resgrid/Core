using System;

namespace Resgrid.Model.Providers
{
	/// <summary>
	/// The push service could not be reached, did not answer in time or is overloaded: the push may not have been taken and is
	/// worth another try. A push it refused for good (an unknown subscriber, say) is a false result instead.
	/// </summary>
	public class PushUnavailableException : Exception
	{
		public PushUnavailableException(string message, Exception innerException = null) : base(message, innerException)
		{
		}
	}
}
