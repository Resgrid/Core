using FluentAssertions;
using NUnit.Framework;
using Resgrid.Framework;
using Sentry;

namespace Resgrid.Tests.Framework
{
	[TestFixture]
	public class SentryTransactionFilterTests
	{
		[TestCase("https://resgrid.example/wp-login.php")]
		[TestCase("https://resgrid.example/wp-login.php?redirect=/User/Home")]
		[TestCase("/wp-admin/install.php")]
		[TestCase("/wordpress/wp-content/plugins/example/readme.txt")]
		[TestCase("/vendor/phpunit/phpunit/src/Util/PHP/eval-stdin.php")]
		[TestCase("/.git/config")]
		[TestCase("/%2Eenv")]
		[TestCase("/cgi-bin/status")]
		[TestCase("/legacy/default.aspx")]
		public void Known_scanner_path_is_recognized(string path)
		{
			// Act
			var result = SentryTransactionFilter.IsKnownScannerPath(path);

			// Assert
			result.Should().BeTrue();
		}

		[TestCase("/User/Home/RemovedView")]
		[TestCase("/api/v4/Calls/RemovedAction")]
		[TestCase("/events/RemovedWebhook")]
		[TestCase("/User/WordpressSettings")]
		[TestCase("/.well-known/acme-challenge/token")]
		[TestCase("/Search?q=wp-login.php")]
		[TestCase("/Search#wp-login.php")]
		[TestCase("https://resgrid.example/Search?q=wp-login.php")]
		[TestCase("https://resgrid.example/Search#wp-login.php")]
		public void Plausible_resgrid_path_is_not_recognized_as_scanner_noise(string path)
		{
			// Act
			var result = SentryTransactionFilter.IsKnownScannerPath(path);

			// Assert
			result.Should().BeFalse();
		}

		[Test]
		public void ShouldDrop_Scanner404_ReturnsTrue()
		{
			// Arrange
			const string requestTarget = "https://resgrid.example/wp-login.php";

			// Act
			var result = SentryTransactionFilter.ShouldDrop(SpanStatus.NotFound, requestTarget);

			// Assert
			result.Should().BeTrue();
		}

		[Test]
		public void ShouldDrop_ScannerFailureOtherThan404_ReturnsFalse()
		{
			// Arrange
			const string requestTarget = "https://resgrid.example/wp-login.php";

			// Act
			var result = SentryTransactionFilter.ShouldDrop(SpanStatus.InternalError, requestTarget);

			// Assert
			result.Should().BeFalse();
		}

		[Test]
		public void ShouldDrop_Resgrid404_ReturnsFalse()
		{
			// Arrange
			const string requestTarget = "https://resgrid.example/api/v4/Calls/RemovedAction";

			// Act
			var result = SentryTransactionFilter.ShouldDrop(SpanStatus.NotFound, requestTarget);

			// Assert
			result.Should().BeFalse();
		}

		[Test]
		public void RedactCapabilityPath_RemovesTokenFromTraceValues()
		{
			const string token = "rgtrk_prefix12_super-secret-capability";

			var result = SentryTransactionFilter.RedactCapabilityPath(
				$"POST /api/v4/unit-trackers/c/{token}");

			result.Should().Be("POST /api/v4/unit-trackers/c/[REDACTED]");
			result.Should().NotContain(token);
		}

		[Test]
		public void Filter_CapabilityPathsInTraceValues_RedactsRequestUrlAndTransactionName()
		{
			// Arrange
			const string token = "rgtrk_prefix12_super-secret-capability";
			var transaction = new SentryTransaction(
				$"POST /api/v4/unit-trackers/c/{token}",
				"http.server")
			{
				Request = new SentryRequest
				{
					Url = $"https://resgrid.example/api/v4/unit-trackers/c/{token}"
				}
			};
			SetStatus(transaction, SpanStatus.InternalError);

			// Act
			var result = SentryTransactionFilter.Filter(transaction);

			// Assert
			result.Should().BeSameAs(transaction);
			result.Name.Should().Be("POST /api/v4/unit-trackers/c/[REDACTED]");
			result.Request.Url.Should().Be("https://resgrid.example/api/v4/unit-trackers/c/[REDACTED]");
			result.Name.Should().NotContain(token);
			result.Request.Url.Should().NotContain(token);
		}

		[Test]
		public void Filter_404WithCapabilityPathOnlyInTransactionName_RedactsName()
		{
			// Arrange
			const string token = "rgtrk_prefix12_super-secret-capability";
			var transaction = new SentryTransaction(
				$"POST /api/v4/unit-trackers/c/{token}",
				"http.server");
			SetStatus(transaction, SpanStatus.NotFound);

			// Act
			var result = SentryTransactionFilter.Filter(transaction);

			// Assert
			result.Should().BeSameAs(transaction);
			result.Name.Should().Be("POST /api/v4/unit-trackers/c/[REDACTED]");
			result.Name.Should().NotContain(token);
		}

		[TestCase("/api/Twilio/IncomingMessage")]
		[TestCase("/api/SignalWire/Receive")]
		public void Sms_webhook_telemetry_omits_query_and_form_data(string path)
		{
			var transaction = new SentryTransaction($"GET {path}?Body=report", "http.server")
			{
				Request = new SentryRequest
				{
					Url = $"https://resgrid.example{path}?Body=report",
					QueryString = "Body=report",
					Data = "OPEN ABCDEF 123456"
				}
			};

			var result = SentryTransactionFilter.Filter(transaction);

			result.Name.Should().Be($"GET {path}");
			result.Request.Url.Should().Be($"https://resgrid.example{path}");
			result.Request.QueryString.Should().BeNull();
			result.Request.Data.Should().BeNull();
		}

		[Test]
		public void RedactEvent_strips_the_query_from_a_method_prefixed_sensitive_transaction_name()
		{
			// PR 606 review: event transaction names carry the HTTP method ("GET /api/..."). RedactEvent matched the whole name as a
			// path, missed the sensitive prefix and kept the caller's number in the query.
			var sentryEvent = new SentryEvent { TransactionName = "GET /api/Twilio/InboundVoice?From=%2B15551234567" };

			SentryTransactionFilter.RedactEvent(sentryEvent);

			sentryEvent.TransactionName.Should().Be("GET /api/Twilio/InboundVoice");
		}

		[Test]
		public void RedactEvent_strips_the_transaction_query_when_the_current_request_is_sensitive()
		{
			var sentryEvent = new SentryEvent { TransactionName = "POST Twilio/{action}?From=%2B15551234567" };

			SentryTransactionFilter.RedactEvent(sentryEvent, "/api/Twilio/InboundVoice");

			sentryEvent.TransactionName.Should().Be("POST Twilio/{action}");
		}

		private static void SetStatus(SentryTransaction transaction, SpanStatus status)
		{
			typeof(SentryTransaction)
				.GetProperty(nameof(SentryTransaction.Status))
				.SetValue(transaction, status);
		}
	}
}
