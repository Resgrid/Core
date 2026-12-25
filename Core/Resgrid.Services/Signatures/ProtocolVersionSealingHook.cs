using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// P1 "the published version is L3-sealed": when a protocol version goes into force (now, or on its effective date through the worker),
	/// its PDF is sealed through S1 (<see cref="IDocumentSealingService"/>). The download asks for the same subject revision and reuses this
	/// copy. Runs after the publish commits and never fails it. Where sealing is not configured at all (no sidecar, TSA, key or store) the
	/// hook does nothing: a pending row would only fail after its retries, and the download still seals on first use once an operator
	/// configures sealing. Where sealing is configured but down, the sealing service records the document "sealing pending" and worker 90
	/// retries it (fails closed, never a local time). Sealing renders one PDF and calls the sidecar, so a publish takes a little longer.
	/// </summary>
	public sealed class ProtocolVersionSealingHook : IContentVersionPublishedHook
	{
		private readonly IDocumentSealingService _sealing;
		private readonly IProtocolsService _protocols;
		private readonly IDepartmentsService _departments;
		// ProtocolLibraryService takes every publish hook in its constructor; the library is reached lazily to keep that graph acyclic.
		private readonly Lazy<IProtocolLibraryService> _library;

		public ProtocolVersionSealingHook(IDocumentSealingService sealing, IProtocolsService protocols, IDepartmentsService departments, Lazy<IProtocolLibraryService> library)
		{
			_sealing = sealing;
			_protocols = protocols;
			_departments = departments;
			_library = library;
		}

		public async Task OnVersionPublishedAsync(ContentVersionPublished published, CancellationToken cancellationToken = default)
		{
			if (published == null || published.Kind != ContentVersionKinds.ProtocolVersion || published.DepartmentId <= 0 || published.ItemId <= 0 || published.VersionId <= 0)
				return;
			if (_sealing.GetAvailability()?.Ready != true)
				return;

			var version = await _library.Value.GetVersionAsync(published.DepartmentId, published.VersionId);
			if (version == null || version.DepartmentId != published.DepartmentId || version.DispatchProtocolId != published.ItemId)
				return;
			var protocol = await _protocols.GetProtocolHeaderByIdAsync(published.ItemId);
			if (protocol == null || protocol.DepartmentId != published.DepartmentId)
				return;

			var department = await _departments.GetDepartmentByIdAsync(published.DepartmentId, false);
			var settings = await _library.Value.GetSettingsAsync(published.DepartmentId);
			var request = ProtocolVersionDocument.SealRequest(protocol, version, department?.Name, settings?.KeepDaysFor(protocol.Kind),
				CultureInfo.CurrentUICulture, version.PublishedByUserId, Resgrid.Localization.Areas.User.ScreenText.ScreenTexts.Get("SealedDocuments.ChangeSummary"));

			var outcome = await _sealing.SealHtmlAsync(request, cancellationToken);
			Logging.LogInfo($"Protocol version {version.ProtocolVersionId} of department {published.DepartmentId} {(outcome?.Sealed == true ? "sealed at publish" : "queued for sealing (sealing pending)")}.");
		}
	}
}
