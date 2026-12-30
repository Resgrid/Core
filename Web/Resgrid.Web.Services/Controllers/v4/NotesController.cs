using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Web.Services.Helpers;
using Resgrid.Model;
using System.Collections.Generic;
using Resgrid.Web.Services.Models.v4.Notes;
using Resgrid.Model.Helpers;
using System;
using System.Threading;
using Resgrid.Framework;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// The options for Notes in the Resgrid system
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class NotesController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private readonly IDepartmentsService _departmentsService;
		private readonly INotesService _notesService;

		private readonly IAuthorizationService _authorizationService;
		private readonly IEventAggregator _eventAggregator;

		public NotesController(IDepartmentsService departmentsService, INotesService notesService,
			IAuthorizationService authorizationService, IEventAggregator eventAggregator)
		{
			_departmentsService = departmentsService;
			_notesService = notesService;
			_authorizationService = authorizationService;
			_eventAggregator = eventAggregator;
		}
		#endregion Members and Constructors

		/// <summary>
		/// Gets all notes for a department
		/// </summary>
		/// <returns></returns>
		[HttpGet("GetAllNotes")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Notes_View)]
		public async Task<ActionResult<GetAllNotesResult>> GetAllNotes()
		{
			var result = new GetAllNotesResult();
			result.Data = new List<NotesResultData>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var notes = await _notesService.GetNotesForDepartmentFilteredAsync(DepartmentId, department.IsUserAnAdmin(UserId));

			if (notes != null && notes.Any())
			{

				foreach (var n in notes)
				{
					result.Data.Add(ConvertNoteData(n, department, CanDelete(n, department)));
				}

				result.Data = result.Data.OrderByDescending(x => x.AddedOn).ToList();

				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Gets the dispatch note (if any). A dispatch note is a Department note with the
		/// title of "Dispatch" or a note in a Category of "Dispatch".
		/// </summary>
		/// <returns></returns>
		[HttpGet("GetDispatchNote")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Notes_View)]
		public async Task<ActionResult<GetNoteResult>> GetDispatchNote()
		{
			var result = new GetNoteResult();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var notes = await _notesService.GetNotesForDepartmentFilteredAsync(DepartmentId, false);

			if (notes != null && notes.Any())
			{
				var explicitDispatchNote = notes.FirstOrDefault(x => x.Title == "Dispatch");
				var dispatchCategoryNote = notes.FirstOrDefault(x => x.Category == "Dispatch");

				if (explicitDispatchNote != null && (!explicitDispatchNote.ExpiresOn.HasValue || explicitDispatchNote.ExpiresOn.Value >= System.DateTime.UtcNow))
				{
					result.Data = ConvertNoteData(explicitDispatchNote, department, CanDelete(explicitDispatchNote, department));

					result.PageSize = 1;
					result.Status = ResponseHelper.Success;
				}
				else if (dispatchCategoryNote != null && (!dispatchCategoryNote.ExpiresOn.HasValue || dispatchCategoryNote.ExpiresOn.Value >= System.DateTime.UtcNow))
				{
					result.Data = ConvertNoteData(dispatchCategoryNote, department, CanDelete(dispatchCategoryNote, department));

					result.PageSize = 1;
					result.Status = ResponseHelper.Success;
				}
				else
				{
					result.PageSize = 0;
					result.Status = ResponseHelper.NotFound;
				}
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Get's all the notes in a department that are not expired by a category
		/// </summary>
		/// <param name="category">Category name to get notes for</param>
		/// <param name="includeUnCategorized">Also include notes that do not have a </param>
		/// <returns></returns>
		[HttpGet("GetAllUnexpiredNotesByCategory")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Notes_View)]
		public async Task<ActionResult<GetAllNotesResult>> GetAllUnexpiredNotesByCategory(string category, bool includeUnCategorized)
		{
			var result = new GetAllNotesResult();
			result.Data = new List<NotesResultData>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var notes = await _notesService.GetNotesForDepartmentFilteredAsync(DepartmentId, department.IsUserAnAdmin(UserId));

			if (notes != null && notes.Any())
			{
				foreach (var n in notes)
				{
					if ((!n.StartsOn.HasValue || n.StartsOn.Value <= DateTime.UtcNow) && (!n.ExpiresOn.HasValue || n.ExpiresOn.Value >= DateTime.UtcNow))
					{
						if (!String.IsNullOrWhiteSpace(category) && !String.IsNullOrWhiteSpace(n.Category) && n.Category.Trim().Equals(category, StringComparison.InvariantCultureIgnoreCase))
						{
							result.Data.Add(ConvertNoteData(n, department, CanDelete(n, department)));
						}
						else if (includeUnCategorized && String.IsNullOrWhiteSpace(n.Category))
						{
							result.Data.Add(ConvertNoteData(n, department, CanDelete(n, department)));
						}
					}
				}

				result.Data = result.Data.OrderBy(x => x.AddedOn).ToList();

				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Gets the dispatch note (if any). A dispatch note is a Department note with the
		/// title of "Dispatch" or a note in a Category of "Dispatch".
		/// </summary>
		/// <param name="noteId">Id of the note to get</param>
		/// <returns></returns>
		[HttpGet("GetNote")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Notes_View)]
		public async Task<ActionResult<GetNoteResult>> GetNote(int noteId)
		{
			var result = new GetNoteResult();

			var note = await _notesService.GetNoteByIdAsync(noteId);
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

			if (note != null)
			{
				// Admin-only notes are left out of the lists, so one is not readable by its id either.
				if (note.DepartmentId != DepartmentId || (note.IsAdminOnly && !department.IsUserAnAdmin(UserId)))
					return Unauthorized();

				result.Data = ConvertNoteData(note, department, CanDelete(note, department));

				result.PageSize = 1;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// Saves a new note in the system
		/// </summary>
		/// <param name="newNoteInput">Input data to send a new note</param>
		/// <returns>Created result if the note was saved</returns>
		[HttpPost("SaveNote")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Notes_Create)]
		public async Task<ActionResult<SaveNoteResult>> SaveNote([FromBody] NewNoteInput newNoteInput,
			CancellationToken cancellationToken)
		{
			var result = new SaveNoteResult();

			if (newNoteInput != null)
			{

				try
				{
					var note = new Note();
					note.DepartmentId = DepartmentId;
					note.AddedOn = DateTime.UtcNow;
					note.IsAdminOnly = newNoteInput.IsAdminOnly;
					note.Category = newNoteInput.Category;
					note.Title = newNoteInput.Title;
					note.Body = newNoteInput.Body;

					if (newNoteInput.ExpiresOn.HasValue)
						note.ExpiresOn = newNoteInput.ExpiresOn.Value;

					note.UserId = UserId;

					var saved = await _notesService.SaveAsync(note, cancellationToken);

					result.Id = saved.NoteId.ToString();
					result.PageSize = 0;
					result.Status = ResponseHelper.Created;
				}
				catch (Exception ex)
				{
					result.Id = "";
					result.PageSize = 0;
					result.Status = ResponseHelper.Failure;
				}
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>
		/// Deletes a note. Department administrators can delete any note of the department, everyone else the notes they wrote.
		/// </summary>
		/// <param name="noteId">Id of the note to delete</param>
		/// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
		/// <returns>Deleted result with the id of the note, or not found when the note no longer exists</returns>
		[HttpDelete("DeleteNote")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[Authorize(Policy = ResgridResources.Notes_Delete)]
		public async Task<ActionResult<DeleteNoteResult>> DeleteNote(int noteId, CancellationToken cancellationToken)
		{
			var result = new DeleteNoteResult();
			var note = await _notesService.GetNoteByIdAsync(noteId);

			if (note == null)
			{
				ResponseHelper.PopulateV4ResponseNotFound(result);
				return Ok(result);
			}

			if (!await _authorizationService.CanUserDeleteNoteAsync(UserId, noteId, DepartmentId))
				return Unauthorized();

			var auditEvent = new AuditEvent
			{
				DepartmentId = DepartmentId,
				UserId = UserId,
				Before = note.CloneJsonToString(),
				Type = AuditLogTypes.NoteRemoved,
				Successful = true,
				IpAddress = IpAddressHelper.GetRequestIP(Request, true),
				ServerName = Environment.MachineName,
				UserAgent = $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}"
			};

			await _notesService.DeleteAsync(note, cancellationToken);
			_eventAggregator.SendMessage<AuditEvent>(auditEvent);

			result.Id = noteId.ToString();
			result.PageSize = 0;
			result.Status = ResponseHelper.Deleted;
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		/// <summary>
		/// Get's all the note Categories for a Department
		/// </summary>
		/// <returns>List of string of distinct note category.</returns>
		[HttpGet("GetNoteCategories")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<GetNoteCategoriesResult>> GetNoteCategories()
		{
			var result = new GetNoteCategoriesResult();
			var categories = await _notesService.GetDistinctCategoriesByDepartmentIdAsync(DepartmentId);

			if (categories != null && categories.Any())
			{

				result.Data = new List<NoteCategoryData>();

				foreach (var item in categories)
				{
					var data = new NoteCategoryData();
					data.Category = item;

					result.Data.Add(data);
				}

				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);

			return result;
		}

		/// <summary>
		/// What <see cref="DeleteNote"/> would answer for the caller, so an app offers Delete only where it works.
		/// </summary>
		private bool CanDelete(Note note, Department department)
		{
			return User.HasClaim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete)
				&& note.CanBeDeletedBy(UserId, department.IsUserAnAdmin(UserId));
		}

		public static NotesResultData ConvertNoteData(Note note, Department department, bool canDelete = false)
		{
			var noteResult = new NotesResultData();
			noteResult.NoteId = note.NoteId.ToString();
			noteResult.UserId = note.UserId;
			noteResult.Title = note.Title;
			noteResult.Body = note.Body;
			noteResult.AddedOn = note.AddedOn.TimeConverter(department);
			noteResult.Category = note.Category;
			noteResult.Color = note.Color;
			noteResult.CanDelete = canDelete;

			if (note.ExpiresOn.HasValue)
				noteResult.ExpiresOn = note.ExpiresOn.Value.TimeConverter(department); ;

			return noteResult;
		}
	}
}
