using System;
using System.Net;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// IpAddressHelper only reports the connection's address, which UseResgridForwardedHeaders resolved. No request header
	/// is a source of the caller's IP here: every header is whatever the client chose to send.
	/// </summary>
	[TestFixture]
	public sealed class IpAddressHelperTests
	{
		[Test]
		public void GetRequestIP_ShouldReturnTheConnectionAddress()
		{
			var context = new DefaultHttpContext();
			context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");

			Assert.That(IpAddressHelper.GetRequestIP(context.Request), Is.EqualTo("203.0.113.5"));
		}

		[Test]
		public void GetRequestIP_ShouldNotReadForwardingHeaders()
		{
			var context = new DefaultHttpContext();
			context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");
			context.Request.Headers["X-Forwarded-For"] = "198.51.100.9";
			context.Request.Headers["CF-Connecting-IP"] = "198.51.100.10";
			context.Request.Headers["REMOTE_ADDR"] = "198.51.100.11";

			Assert.That(IpAddressHelper.GetRequestIP(context.Request), Is.EqualTo("203.0.113.5"));
		}

		[Test]
		public void GetRequestIP_ShouldNotHonourARemoteAddrHeader_WhenTheConnectionHasNoAddress()
		{
			var context = new DefaultHttpContext();
			context.Request.Headers["REMOTE_ADDR"] = "198.51.100.11";

			Assert.Throws<Exception>(() => IpAddressHelper.GetRequestIP(context.Request));
		}
	}
}
