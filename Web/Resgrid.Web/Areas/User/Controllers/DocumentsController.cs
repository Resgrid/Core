using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Documents;
using Resgrid.Web.Helpers;
using Microsoft.AspNetCore.Authorization;
using Resgrid.Model.Providers;
using Resgrid.Framework;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Services;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class DocumentsController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly IDepartmentsService _departmentsService;
		private readonly IDocumentsService _documentsService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IEventAggregator _eventAggregator;
		private readonly IProtocolDocumentService _protocolDocuments;
		private readonly IProtocolAccessService _protocolAccess;

		public DocumentsController(IDepartmentsService departmentsService, IDocumentsService documentsService,
			IEventAggregator eventAggregator, IProtectedReadService protectedReadService, IProtocolDocumentService protocolDocuments,
			IProtocolAccessService protocolAccess)
		{
			_protocolDocuments = protocolDocuments;
			_protocolAccess = protocolAccess;
			_protectedReadService = protectedReadService;
			_departmentsService = departmentsService;
			_documentsService = documentsService;
			_eventAggregator = eventAggregator;
		}
		#endregion Private Members and Constructors

		[Authorize(Policy = ResgridResources.Documents_View)]
		public async Task<IActionResult> Index(string type, string category)
		{
			var model = new IndexView();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			model.Documents = await _documentsService.GetFilteredDocumentsByDepartmentIdAsync(DepartmentId, type, category);

			// ADP (catalog v9): server-rendered pages always render protected values as REDACTED - a
			// grant lives only in the browser. The file bytes are stripped here as well, so a listing
			// can never carry ciphertext.
			await _protectedReadService.ResolveDocumentsForReadAsync(DepartmentId, model.Documents, null, UserId);

			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				model.Documents = model.Documents.Where(x => !x.AdminsOnly).ToList();

			model.Categories = await _documentsService.GetAllCategoriesByDepartmentIdAsync(DepartmentId);

			model.SelectedCategory = category;
			model.SelectedType = type;

			model.UserId = UserId;
			model.CanMoveToProtocols = !string.IsNullOrWhiteSpace(category) && (await _protocolAccess.GetReaderAsync(DepartmentId, UserId)).MayAuthor;
			model.Message = TempData?["DocumentMessage"] as string;

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Documents_Create)]
		public async Task<IActionResult> NewDocument()
		{
			if (!ClaimsAuthorizationHelper.CanCreateDocument())
				return Unauthorized();

			NewDocumentView model = new NewDocumentView();
			model.Categories = new SelectList(await _documentsService.GetAllCategoriesByDepartmentIdAsync(DepartmentId), "Name", "Name");

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Documents_View)]
		public async Task<IActionResult> ViewDocument(int documentId)
		{
			var document = await _documentsService.GetDocumentByIdAsync(documentId);

			if (document == null)
				return NotFound();

			if (document.DepartmentId != DepartmentId)
				return Unauthorized();

			if (document.AdminsOnly && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			// Moved to Protocols (P1 R-P6): the old link redirects to the protocol, where its read rule applies.
			if (document.MovedToProtocolId.HasValue)
				return RedirectToAction("View", "Protocols", new { area = "User", id = document.MovedToProtocolId.Value });

			// ADP: REDACTED on the server; the reveal is client-side (step-up modal then RevealDocument).
			var protectedRead = await _protectedReadService.ResolveDocumentsForReadAsync(DepartmentId,
				new[] { document }, null, UserId);

			var canManageDocument = ClaimsAuthorizationHelper.IsUserDepartmentAdmin() || document.UserId == UserId;
			var model = new ViewDocumentView
			{
				IsProtectedDocument = protectedRead.IsProtected,
				Document = document,
				Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false),
				UploadedByName = await UserHelper.GetFullNameForUser(document.UserId),
				DescriptionHtml = StringHelpers.SanitizeHtmlInString(document.Description),
				CanEdit = canManageDocument && ClaimsAuthorizationHelper.CanUpdateDocument(),
				CanDelete = canManageDocument && ClaimsAuthorizationHelper.CanDeleteDocument(),
				CanMoveToProtocols = !protectedRead.IsProtected && !document.IsProtected && (await _protocolAccess.GetReaderAsync(DepartmentId, UserId)).MayAuthor,
				Error = TempData?["DocumentError"] as string
			};

			return View(model);
		}

		/// <summary>
		/// ADP client-side reveal (plan 7.2). A grant proves the CALLER stepped up; it is never an
		/// authorization decision about the target, so the document is authorized exactly as the page
		/// hosting the reveal authorizes it - including the admins-only flag.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Documents_View)]
		public async Task<IActionResult> RevealDocument([FromForm] int documentId)
		{
			var document = await _documentsService.GetDocumentByIdAsync(documentId);

			if (document == null || document.DepartmentId != DepartmentId)
				return NotFound();

			if (document.AdminsOnly && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			string grantToken = Request.Headers["X-Resgrid-Protected-Grant"];

			// Metadata only: the file itself is fetched separately through the reveal module's
			// download helper, which carries the grant on that request.
			var resolved = await _protectedReadService.ResolveDocumentsForReadAsync(DepartmentId,
				new[] { document }, grantToken, UserId);

			if (resolved.IsProtected && resolved.ProtectedReason != null)
				return Json(new { success = false, error = resolved.ProtectedReason });

			var fields = Resgrid.Services.ProtectedReadService.DocumentFieldAccessors
				.ToDictionary(a => a.Key, a => a.Value.Get(document));

			return Json(new { success = true, fields });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Documents_View)]
		public async Task<IActionResult> GetDepartmentDocumentCategories()
		{
			return Json(await _documentsService.GetDistinctCategoriesByDepartmentIdAsync(DepartmentId));
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Documents_View)]
		public async Task<IActionResult> GetDocument(int documentId)
		{
			var document = await _documentsService.GetDocumentByIdAsync(documentId);

			if (document == null)
				return NotFound();

			if (document.DepartmentId != DepartmentId)
				return Unauthorized();

			if (document.AdminsOnly && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			// Moved to Protocols (P1 R-P6): the old download link redirects to the protocol.
			if (document.MovedToProtocolId.HasValue)
				return RedirectToAction("View", "Protocols", new { area = "User", id = document.MovedToProtocolId.Value });

			// ADP: the file decrypts only for a caller presenting a valid grant. A plain <a href>
			// cannot carry the header, so the view downloads through resgridAdpReveal.download().
			var protectedRead = await _protectedReadService.ResolveDocumentsForReadAsync(DepartmentId,
				new[] { document }, Request.Headers["X-Resgrid-Protected-Grant"], UserId, includeData: true);

			if (document.Data == null || ProtectedReadService.IsBinaryEnveloped(document.Data))
			{
				// Either the payload could not be decrypted or it is still enveloped. Ciphertext is
				// never served as a file; the caller is told nothing beyond "not available".
				Logging.LogInfo($"Protected document {document.DocumentId} was not served ({protectedRead.ProtectedReason ?? "enveloped"}).");
				return NotFound();
			}

			return new FileContentResult(document.Data, String.IsNullOrWhiteSpace(document.Type) ? "application/octet-stream" : document.Type)
			{
				FileDownloadName = String.IsNullOrWhiteSpace(document.Filename) ? document.Name : document.Filename
			};
		}

		/// <summary>
		/// "Move to Protocols" (P1 R-P6): the document becomes a document-backed protocol of kind Policy or Reference (a draft for
		/// review and publish); its old link redirects there. Protected documents stay in Documents.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Protocol_Create)]
		public async Task<IActionResult> MoveToProtocols(int documentId, int kind, CancellationToken cancellationToken)
		{
			var reader = await _protocolAccess.GetReaderAsync(DepartmentId, UserId);
			var moved = await _protocolDocuments.MoveFromDocumentAsync(reader, documentId, kind, ClaimsAuthorizationHelper.IsUserDepartmentAdmin(), cancellationToken);
			if (moved.ProtocolId.HasValue)
				return RedirectToAction("View", "Protocols", new { area = "User", id = moved.ProtocolId.Value });

			if (moved.Error == ProtocolLifecycleErrors.NotAuthorized.ToString())
				return Unauthorized();
			if (moved.Error == ProtocolLifecycleErrors.NotFound.ToString())
				return NotFound();

			TempData["DocumentError"] = moved.Error;
			return RedirectToAction("ViewDocument", new { documentId });
		}

		/// <summary>Moves every document of a category to Protocols (the same rules per document); a result count comes back.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Protocol_Create)]
		public async Task<IActionResult> MoveCategoryToProtocols(string category, int kind, CancellationToken cancellationToken)
		{
			var reader = await _protocolAccess.GetReaderAsync(DepartmentId, UserId);
			if (!reader.MayAuthor)
				return Unauthorized();

			var results = await _protocolDocuments.MoveCategoryFromDocumentsAsync(reader, category, kind, ClaimsAuthorizationHelper.IsUserDepartmentAdmin(), cancellationToken);
			TempData["DocumentMessage"] = results.Count(r => r.ProtocolId.HasValue) + "/" + results.Count;
			return RedirectToAction("Index", new { category });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Documents_Delete)]
		public async Task<IActionResult> DeleteDocument(int documentId, CancellationToken cancellationToken)
		{
			var document = await _documentsService.GetDocumentByIdAsync(documentId);

			if (document == null)
				return NotFound();

			if (document.DepartmentId != DepartmentId)
				return Unauthorized();

			if (document.AdminsOnly && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin() && document.UserId != UserId)
				return Unauthorized();

			var auditEvent = new AuditEvent();
			auditEvent.DepartmentId = DepartmentId;
			auditEvent.UserId = UserId;
			auditEvent.Before = $"{document.DocumentId} - {document.Name} - {document.Description} - {document.Category} - {document.AdminsOnly}";
			auditEvent.Type = AuditLogTypes.DocumentRemoved;
			auditEvent.Successful = true;
			auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
			auditEvent.ServerName = Environment.MachineName;
			auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			await _documentsService.DeleteDocumentAsync(document, cancellationToken);

			return RedirectToAction("Index", "Documents", new { Area = "User" });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Documents_Create)]
		public async Task<IActionResult> NewDocument(NewDocumentView model, IFormFile fileToUpload, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.CanCreateDocument())
				return Unauthorized();

			if (fileToUpload == null || fileToUpload.Length <= 0)
				ModelState.AddModelError("fileToUpload", ScreenTexts.Get("Files.SelectDocument"));
			else
			{
				var extenion = FileHelper.GetFileExtensionWithoutDot(fileToUpload.FileName);

				if (extenion != "jpg" && extenion != "jpeg" && extenion != "png" && extenion != "gif" && extenion != "gif" && extenion != "pdf" && extenion != "doc"
					&& extenion != "docx" && extenion != "ppt" && extenion != "pptx" && extenion != "pps" && extenion != "ppsx" && extenion != "odt"
					&& extenion != "xls" && extenion != "xlsx" && extenion != "mp3" && extenion != "m4a" && extenion != "ogg" && extenion != "wav"
					&& extenion != "mp4" && extenion != "m4v" && extenion != "mov" && extenion != "wmv" && extenion != "avi" && extenion != "mpg" && extenion != "txt")
					ModelState.AddModelError("fileToUpload", ScreenTexts.Get("Files.DocumentTypeInvalid", extenion));

				if (fileToUpload.Length > 10000000)
					ModelState.AddModelError("fileToUpload", ScreenTexts.Get("Msg.Profile.FileTooLarge"));
			}

			if (ModelState.IsValid)
			{
				Document doc = new Document();
				doc.DepartmentId = DepartmentId;
				doc.UserId = UserId;
				doc.AddedOn = DateTime.UtcNow;
				doc.Name = model.Name;
				doc.Description = StringHelpers.SanitizeHtmlInString(model.Description);

				if (!String.IsNullOrWhiteSpace(model.Category) && model.Category != "None")
					doc.Category = model.Category;
				else
					doc.Category = null;

				if (ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
					doc.AdminsOnly = bool.Parse(model.AdminOnly);
				else
					doc.AdminsOnly = false;

				doc.Type = String.IsNullOrWhiteSpace(fileToUpload.ContentType) ? "application/octet-stream" : fileToUpload.ContentType;
				doc.Filename = FileHelper.GetSafeFileName(fileToUpload.FileName);

				var auditEvent = new AuditEvent();
				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = doc.CloneJsonToString();
				auditEvent.Type = AuditLogTypes.DocumentAdded;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				using (var uploadStream = fileToUpload.OpenReadStream())
				{
					doc.Data = await FileHelper.ReadAllBytesAsync(uploadStream, cancellationToken);
				}

				doc = await _documentsService.SaveDocumentAsync(doc, cancellationToken);

				_eventAggregator.SendMessage<DocumentAddedEvent>(new DocumentAddedEvent() { DepartmentId = DepartmentId, Document = doc });

				return RedirectToAction("ViewDocument", "Documents", new { Area = "User", documentId = doc.DocumentId });
			}

			model.Categories = new SelectList(await _documentsService.GetAllCategoriesByDepartmentIdAsync(DepartmentId), "Name", "Name");
			model.Description = StringHelpers.SanitizeHtmlInString(model.Description);
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Documents_Update)]
		public async Task<IActionResult> EditDocument(int documentId)
		{
			EditDocumentView model = new EditDocumentView();

			var document = await _documentsService.GetDocumentByIdAsync(documentId);

			if (document == null)
				return NotFound();

			if (document.DepartmentId != DepartmentId)
				return Unauthorized();

			if (document.AdminsOnly && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			if (!ClaimsAuthorizationHelper.CanUpdateDocument())
				return Unauthorized();

			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin() && document.UserId != UserId)
				return Unauthorized();

			List<DocumentCategory> noteCategories = new List<DocumentCategory>();
			noteCategories.Add(new DocumentCategory { Name = "None" });
			noteCategories.AddRange(await _documentsService.GetAllCategoriesByDepartmentIdAsync(DepartmentId));
			// The posted value stays "None" (compared when the document is saved); only the shown text is translated.
			model.Categories = new SelectList(noteCategories.Select(c => new SelectListItem { Value = c.Name, Text = c.Name == "None" ? ScreenTexts.Get("Msg.None") : c.Name }), "Value", "Text");

			model.Name = document.Name;
			model.Description = StringHelpers.SanitizeHtmlInString(document.Description);
			model.Category = document.Category;
			model.AdminOnly = document.AdminsOnly.ToString();
			model.Document = document;
			model.UserId = UserId;

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Documents_Update)]
		public async Task<IActionResult> EditDocument(EditDocumentView model, IFormFile fileToUpload, CancellationToken cancellationToken)
		{
			var document = await _documentsService.GetDocumentByIdAsync(model.DocumentId);

			if (document == null)
				return NotFound();

			if (document.DepartmentId != DepartmentId)
				return Unauthorized();

			if (document.AdminsOnly && !ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			if (!ClaimsAuthorizationHelper.CanUpdateDocument())
				return Unauthorized();

			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin() && document.UserId != UserId)
				return Unauthorized();

			if (fileToUpload != null && fileToUpload.Length > 0)
			{
				var extenion = FileHelper.GetFileExtensionWithoutDot(fileToUpload.FileName);

				if (extenion != "jpg" && extenion != "jpeg" && extenion != "png" && extenion != "gif" && extenion != "gif" && extenion != "pdf" && extenion != "doc"
					&& extenion != "docx" && extenion != "ppt" && extenion != "pptx" && extenion != "pps" && extenion != "ppsx" && extenion != "odt"
					&& extenion != "xls" && extenion != "xlsx" && extenion != "mp3" && extenion != "m4a" && extenion != "ogg" && extenion != "wav"
					&& extenion != "mp4" && extenion != "m4v" && extenion != "mov" && extenion != "wmv" && extenion != "avi" && extenion != "mpg" && extenion != "txt")
					ModelState.AddModelError("fileToUpload", ScreenTexts.Get("Files.DocumentTypeInvalid", "extension"));

				if (fileToUpload.Length > 10000000)
					ModelState.AddModelError("fileToUpload", ScreenTexts.Get("Msg.Profile.FileTooLarge"));
			}

			if (ModelState.IsValid)
			{
				var auditEvent = new AuditEvent();
				auditEvent.Before = $"{document.DocumentId} - {document.Name} - {document.Description} - {document.Category} - {document.AdminsOnly}";

				document.Name = model.Name;
				document.Description = StringHelpers.SanitizeHtmlInString(model.Description);

				if (ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
					document.AdminsOnly = bool.Parse(model.AdminOnly);
				else
					document.AdminsOnly = false;

				if (!String.IsNullOrWhiteSpace(model.Category) && model.Category != "None")
					document.Category = model.Category;
				else
					document.Category = null;

				if (fileToUpload != null && fileToUpload.Length > 0)
				{
					document.Type = String.IsNullOrWhiteSpace(fileToUpload.ContentType) ? "application/octet-stream" : fileToUpload.ContentType;
					document.Filename = FileHelper.GetSafeFileName(fileToUpload.FileName);

					using (var uploadStream = fileToUpload.OpenReadStream())
					{
						document.Data = await FileHelper.ReadAllBytesAsync(uploadStream, cancellationToken);
					}
				}

				auditEvent.DepartmentId = DepartmentId;
				auditEvent.UserId = UserId;
				auditEvent.After = $"{document.DocumentId} - {document.Name} - {document.Description} - {document.Category} - {document.AdminsOnly}";
				auditEvent.Type = AuditLogTypes.DocumentEdited;
				auditEvent.Successful = true;
				auditEvent.IpAddress = IpAddressHelper.GetRequestIP(Request, true);
				auditEvent.ServerName = Environment.MachineName;
				auditEvent.UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}";
				_eventAggregator.SendMessage<AuditEvent>(auditEvent);

				await _documentsService.SaveDocumentAsync(document, cancellationToken);

				return RedirectToAction("ViewDocument", "Documents", new { Area = "User", documentId = document.DocumentId });
			}

			List<DocumentCategory> noteCategories = new List<DocumentCategory>();
			noteCategories.Add(new DocumentCategory { Name = "None" });
			noteCategories.AddRange(await _documentsService.GetAllCategoriesByDepartmentIdAsync(DepartmentId));
			// The posted value stays "None" (compared when the document is saved); only the shown text is translated.
			model.Categories = new SelectList(noteCategories.Select(c => new SelectListItem { Value = c.Name, Text = c.Name == "None" ? ScreenTexts.Get("Msg.None") : c.Name }), "Value", "Text");
			model.Document = document;
			model.UserId = UserId;
			model.Description = StringHelpers.SanitizeHtmlInString(model.Description);

			return View(model);
		}
	}
}
