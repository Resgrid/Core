using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Services;
using System;
using System.IO;
using System.Net.Mime;
using System.Threading.Tasks;

using Resgrid.Web.Services.Models;
using Resgrid.Web.ServicesCore.Helpers;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;


namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Used to interact with the user avatars (profile pictures) in the Resgrid system. Reading avatars does not
	/// require authentication (they are embedded in pages via img tags), but uploading/cropping requires a
	/// bearer token and the caller must be allowed to edit the member named: the EditUserProfile rule (your own,
	/// or a member of your department you administer as a department or group admin). Only avatars live here;
	/// the department logo is uploaded and served by Department > Profile (DepartmentProfileMediaService), so
	/// the old department image type (2) is refused.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	//[EnableCors("_resgridWebsiteAllowSpecificOrigins")]
	public class AvatarsController : ControllerBase
	{
		private readonly IImageService _imageService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private static byte[] _defaultProfileImage;

		public AvatarsController(IImageService imageService, Model.Services.IAuthorizationService authorizationService)
		{
			_imageService = imageService;
			_authorizationService = authorizationService;
		}

		/// <summary>
		/// Get a users avatar from the Resgrid system based on their ID
		/// </summary>
		/// <param name="id">ID of the user</param>
		/// <returns></returns>
		[HttpGet("Get")]
		[Produces(MediaTypeNames.Image.Jpeg)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult> Get(string id, int? type)
		{
			// Avatars only: the department image type never had a store behind it (ImageService throws for it).
			if (!IsAvatar(type))
				return NotFound();

			var data = await _imageService.GetImageAsync(ImageTypes.Avatar, id);

			if (data == null || data.Length <= 0)
				return File(GetDefaultProfileImage(), "image/png");

			return File(data, "image/jpeg");
		}

		[HttpPost("Upload")]
		[Authorize(AuthenticationSchemes = OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		public async Task<ActionResult> Upload([FromQuery] string id, int? type)
		{
			// Both checks run before the posted file is read: a refused caller learns nothing about the upload itself.
			if (!IsAvatar(type))
				return BadRequest("Only avatars can be uploaded here; the department logo is managed in Department > Profile.");

			if (!await CanChangeAvatarAsync(id))
				return Unauthorized();

			var img = HttpContext.Request.Form.Files.Count > 0 ?
				HttpContext.Request.Form.Files[0] : null;

			if (img == null)
				return BadRequest();

			// check for a valid mediatype
			if (!img.ContentType.StartsWith("image/"))
				return BadRequest();

			if (img.Length > 10000000)
				return BadRequest();

			// load the image from the upload and generate a new filename
			//var image = Image.FromStream(img.OpenReadStream());
			var extension = Path.GetExtension(img.FileName);
			byte[] imgArray;
			int width = 0;
			int height = 0;

			byte[] uploaded;
			using (var source = new MemoryStream())
			{
				await img.CopyToAsync(source);
				uploaded = source.ToArray();
			}

			if (!SafeImages.TryValidate(uploaded, SafeImages.MaxPixels, out _))
				return BadRequest();

			using (Image image = SafeImages.Load(uploaded))
			{
				//image.Mutate(x => x
				//	 .Resize(image.Width / 2, image.Height / 2)
				//	 .Grayscale());

				width = image.Width;
				height = image.Height;

				MemoryStream ms = new MemoryStream();
				await image.SaveAsPngAsync(ms);
				imgArray = ms.ToArray();

				//image.Save()"output/fb.png"); // Automatic encoder selected based on extension.
			}

			//ImageConverter converter = new ImageConverter();
			//byte[] imgArray = (byte[])converter.ConvertTo(image, typeof(byte[]));

			await _imageService.SaveImageAsync(ImageTypes.Avatar, id, imgArray);

			var baseUrl = Config.SystemBehaviorConfig.ResgridApiBaseUrl;

			string url;

			if (type == null)
				url = baseUrl + "/api/v4/Avatars/Get?id=" + id;
			else
				url = baseUrl + "/api/v4/Avatars/Get?id=" + id + "&type=" + type.Value;

			var obj = new
			{
				status = CroppicStatuses.Success,
				url = url,
				width = width,
				height = height
			};

			return CreatedAtAction(nameof(Upload), new { id = obj.url }, obj);
		}

		[HttpPut("Crop")]
		[Authorize(AuthenticationSchemes = OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status201Created)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[ProducesResponseType(StatusCodes.Status500InternalServerError)]
		public async Task<ActionResult> Crop([FromBody] CropRequest model)
		{
			// extract original image ID and generate a new filename for the cropped result
			if (model == null || string.IsNullOrWhiteSpace(model.imgUrl) ||
				!Uri.TryCreate(model.imgUrl, UriKind.Absolute, out var originalUri))
				return BadRequest();

			// The URL Upload returned: "?id=…", with "&type=1" after it when the client sent a type.
			var originalId = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(originalUri.Query).TryGetValue("id", out var ids) ? ids.ToString() : null;

			// The crop overwrites the avatar the URL names, so that member is the one checked, not the URL's host.
			if (!await CanChangeAvatarAsync(originalId))
				return Unauthorized();

			if (!SafeImages.IsScaledSizeAllowed(model.imgW, model.imgH))
				return BadRequest();

			try
			{
				byte[] imgArray;

				using (var image = SafeImages.Load(await _imageService.GetImageAsync(ImageTypes.Avatar, originalId)))
				{
					// load the original picture and resample it to the scaled values
					using var bitmap = ImageUtils.Resize(image, (int)model.imgW, (int)model.imgH);

					using var croppedBitmap = ImageUtils.Crop(bitmap, model.imgX1, model.imgY1, model.cropW, model.cropH);

					using (var ms2 = new MemoryStream())
					{
						await croppedBitmap.SaveAsPngAsync(ms2);
						imgArray = ms2.ToArray();
					}
				}

				await _imageService.SaveImageAsync(ImageTypes.Avatar, originalId, imgArray);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Error cropping avatar image for ID: {originalId}");
				return StatusCode(StatusCodes.Status500InternalServerError, "An error occurred while cropping the image");
			}

			var obj = new
			{
				status = CroppicStatuses.Success,
				url = originalId
			};

			return CreatedAtAction(nameof(Crop), new { id = obj.url }, obj);
		}

		/// <summary>No type, or the avatar type (1). Anything else, the retired department image type (2) included, is not served here.</summary>
		private static bool IsAvatar(int? type) => type == null || type.Value == (int)ImageTypes.Avatar;

		/// <summary>
		/// Whether the caller may overwrite the avatar Upload or Crop is about to save: the EditUserProfile rule
		/// (CanUserEditProfileAsync), your own or a member of this department you administer as a department or
		/// group admin, so an admin of one department cannot reach a member of another. A blank id is refused.
		/// </summary>
		private async Task<bool> CanChangeAvatarAsync(string id)
		{
			if (string.IsNullOrWhiteSpace(id))
				return false;

			return await _authorizationService.CanUserEditProfileAsync(ClaimsAuthorizationHelper.GetUserId(), ClaimsAuthorizationHelper.GetDepartmentId(), id);
		}

		private byte[] GetDefaultProfileImage()
		{
			if (_defaultProfileImage == null)
				_defaultProfileImage = EmbeddedResources.GetApiRequestFile(typeof(AvatarsController), "Resgrid.Web.Services.Properties.Resources.defaultProfile.png");

			return _defaultProfileImage;
		}
	}

	internal static class CroppicStatuses
	{
		public const string Success = "success";
		public const string Error = "error";
	}
}
