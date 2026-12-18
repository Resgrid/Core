using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Resgrid.Framework;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.ProtectedData;

namespace Resgrid.Web.Broker.Services
{
	/// <summary>
	/// Readiness check behind /health/ready. The broker is ready only when it can do its job: its OpenBao client
	/// certificate is not about to lapse, the KMS answers and still accepts that certificate, and the database (policy,
	/// keys, audit chain, replay store) is reachable. /health stays a liveness check that runs nothing.
	///
	/// The certificate check exists because the KMS check alone can pass on an expired certificate: the OpenBao token
	/// from the last cert login stays valid for its lease. The step-ca sidecar renews the day-long leaf at about two
	/// thirds of its life, so a certificate inside its last <see cref="ClientCertificateRenewalWindow"/> means renewal
	/// has been failing for hours, and the broker is about to lose the KMS.
	///
	/// The endpoint is unauthenticated for kubelet probes. Its body is only the status word; the reason code and the
	/// provider's detail (what actually failed, e.g. an expired OpenBao listener certificate) go to the log, once per
	/// change of state, so an outage logs once rather than on every probe. The log is the host's ILogger, not Resgrid's
	/// Logging: that one writes only to Sentry when Sentry is configured, and this line must reach the pod log too,
	/// since appsettings.json silences the health check framework's own per-probe line.
	/// </summary>
	public sealed class BrokerReadinessHealthCheck : IHealthCheck
	{
		public const string ReadyTag = "ready";

		// Under the kubelet's probe timeout (set timeoutSeconds >= 5): a slow KMS reads as not ready, not as a hung probe.
		private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(4);

		// The state last logged: Ready, or the reason code the broker was not ready for. Null before the first probe.
		private static string _lastReported;
		private const string Ready = "ready";

		/// <summary>Not ready once the OpenBao client certificate has this little life left (or none).</summary>
		public static readonly TimeSpan ClientCertificateRenewalWindow = TimeSpan.FromHours(2);

		private readonly IKeyWrappingProvider _keyWrappingProvider;
		private readonly IHealthService _healthService;
		private readonly TimeProvider _timeProvider;
		private readonly ILogger<BrokerReadinessHealthCheck> _logger;
		private readonly OpenBaoClientCertificate _clientCertificate;

		/// <param name="clientCertificate">
		/// Registered only when the OpenBao provider is selected; null under LocalDev, which has no client certificate
		/// to watch.
		/// </param>
		public BrokerReadinessHealthCheck(IKeyWrappingProvider keyWrappingProvider, IHealthService healthService,
			TimeProvider timeProvider, ILogger<BrokerReadinessHealthCheck> logger, OpenBaoClientCertificate clientCertificate = null)
		{
			_keyWrappingProvider = keyWrappingProvider;
			_healthService = healthService;
			_timeProvider = timeProvider;
			_logger = logger;
			_clientCertificate = clientCertificate;
		}

		public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
		{
			var (reason, detail) = await ProbeAsync(cancellationToken);
			Report(reason, detail);

			// The detail is for the log only: the result's description stays the bare reason code.
			return reason == null ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy(reason);
		}

		/// <summary>A null reason when ready; otherwise a value-free reason code and, where known, what failed.</summary>
		private async Task<(string Reason, string Detail)> ProbeAsync(CancellationToken cancellationToken)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(ProbeTimeout);

			var stage = "KMS";
			try
			{
				var certificate = CheckClientCertificate();
				if (certificate != null)
					return (certificate, null);

				var kms = await _keyWrappingProvider.CheckKmsHealthAsync(timeout.Token);
				if (kms == null || !kms.IsHealthy)
					return (kms?.Reason ?? "kms_unhealthy", kms?.Detail);

				// GetDatabaseTimestamp takes no token and returns null on failure; WaitAsync bounds it.
				stage = "database";
				var timestamp = await _healthService.GetDatabaseTimestamp().WaitAsync(timeout.Token);
				return (string.IsNullOrWhiteSpace(timestamp) ? "database_unavailable" : null, null);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				// A KMS timeout here (rather than kms_unreachable) usually means packets are dropped on the way. The deadline
				// is shared by every stage, so the stage named is only where it ran out: a slow KMS leaves the database less.
				return ("probe_timeout", $"the readiness probe timed out after {ProbeTimeout.TotalSeconds:0} seconds while checking the {stage}");
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Protected Data Broker readiness probe failed");
				return ("probe_failed", null);
			}
		}

		/// <summary>
		/// Null when there is no client certificate to watch or it has more than <see cref="ClientCertificateRenewalWindow"/>
		/// left. Reads the certificate the next handshake would present, which also picks up a renewal on disk.
		/// </summary>
		private string CheckClientCertificate()
		{
			if (_clientCertificate == null)
				return null;

			var remaining = _clientCertificate.Current.NotAfter.ToUniversalTime() - _timeProvider.GetUtcNow().UtcDateTime;
			if (remaining <= TimeSpan.Zero)
				return "kms_client_certificate_expired";

			return remaining <= ClientCertificateRenewalWindow ? "kms_client_certificate_expiring" : null;
		}

		/// <summary>
		/// Logs once per change of state. A new reason is a new state: when an unreachable KMS becomes reachable but
		/// refuses the login, that is logged too, not hidden behind "still not ready". The detail is not part of the
		/// state, since it can differ between probes of the same failure.
		/// </summary>
		private void Report(string reason, string detail)
		{
			var state = reason ?? Ready;
			if (Interlocked.Exchange(ref _lastReported, state) == state)
				return;

			if (reason == null)
				_logger.LogInformation("Protected Data Broker is ready: KMS and database reachable.");
			else if (string.IsNullOrWhiteSpace(detail))
				_logger.LogError("Protected Data Broker is NOT ready ({Reason}); protected operations fail closed until it recovers.",
					reason);
			else
				_logger.LogError("Protected Data Broker is NOT ready ({Reason}: {Detail}); protected operations fail closed until it recovers.",
					reason, detail);
		}
	}
}
