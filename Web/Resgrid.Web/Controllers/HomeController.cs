using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Models;

namespace Resgrid.Web.Controllers
{
	public class HomeController : Controller
	{
		private readonly IEmailService _emailService;

		public HomeController(IEmailService emailService)
		{
			_emailService = emailService;
		}

		public IActionResult Index()
		{
			return RedirectToAction("LogOn", "Account");
		}

		public IActionResult About()
		{
			return RedirectToAction("LogOn", "Account");
		}

		public IActionResult Contact()
		{
			if (Config.SystemBehaviorConfig.RedirectHomeToLogin)
				return RedirectToAction("LogOn", "Account");

			ContactView model = new ContactView();

			return View(model);
		}

		public IActionResult Error()
		{
			return View();
		}

		public IActionResult Apps()
		{
			return RedirectToAction("LogOn", "Account");
		}

		public IActionResult Features()
		{
			return RedirectToAction("LogOn", "Account");
		}

		public IActionResult OpenSource()
		{
			return RedirectToAction("LogOn", "Account");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Contact(ContactView model)
		{
			CaptchaResponse response = await ValidateCaptchaAsync(Request.Form["g-recaptcha-response"]);

			if (response.Success && ModelState.IsValid)
			{
				try
				{
					EmailNotification email = new EmailNotification();
					email.Name = model.Name;
					email.Subject = "Message from Resgrid Contact Form";
					email.From = model.Email;
					email.Body = model.Message;

					await _emailService.Notify(email);

					model.Result = "Your message has been sent. We will get back to you within 48 hours M-F.";
					model.Name = String.Empty;
					model.Email = String.Empty;
					model.Message = String.Empty;
				}
				catch (Exception ex)
				{

				}


				return View(model);
			}

			return View(model);
		}

		private static readonly HttpClient CaptchaClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

		private static async Task<CaptchaResponse> ValidateCaptchaAsync(string response)
		{
			// A form keeps the secret out of the address and the answer from adding parameters of its own.
			using var content = new FormUrlEncodedContent(new Dictionary<string, string>
			{
				["secret"] = Resgrid.Config.WebConfig.RecaptchaPrivateKey,
				["response"] = response ?? string.Empty
			});

			try
			{
				using var result = await CaptchaClient.PostAsync("https://www.google.com/recaptcha/api/siteverify", content);
				return JsonConvert.DeserializeObject<CaptchaResponse>(await result.Content.ReadAsStringAsync()) ?? new CaptchaResponse();
			}
			catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is JsonException)
			{
				Resgrid.Framework.Logging.LogException(ex);
				return new CaptchaResponse();
			}
		}

		public IActionResult Pricing()
		{
			return RedirectToAction("LogOn", "Account");
		}

		public IActionResult Why()
		{
			return RedirectToAction("LogOn", "Account");
		}

	}

	public class CaptchaResponse
	{
		[JsonProperty("success")]
		public bool Success
		{
			get;
			set;
		}
		[JsonProperty("error-codes")]
		public List<string> ErrorMessage
		{
			get;
			set;
		}
	}
}
