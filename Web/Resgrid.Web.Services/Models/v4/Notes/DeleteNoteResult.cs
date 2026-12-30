namespace Resgrid.Web.Services.Models.v4.Notes;

/// <summary>
/// The result of deleting a note
/// </summary>
public class DeleteNoteResult : StandardApiResponseV4Base
{
	/// <summary>
	/// Identifier of the deleted note
	/// </summary>
	public string Id { get; set; }
}
