using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Lms;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Copies Resgrid templates and bundled courses into department drafts with attribution. SCORM files go through the same
	/// tenant-scoped import pipeline as uploaded packages.
	/// </summary>
	public class LmsStarterCourseService : ILmsStarterCourseService
	{
		private readonly ILmsCourseService _courses;
		private readonly ILmsQuestionBankService _banks;
		private readonly ILmsCourseOriginsRepository _origins;
		private readonly IEventAggregator _eventAggregator;
		private readonly ILmsContentPackageService _packages;
		private readonly ILearningRecordService _learningRecords;

		public LmsStarterCourseService(ILmsCourseService courses, ILmsQuestionBankService banks, ILmsCourseOriginsRepository origins,
			IEventAggregator eventAggregator, ILmsContentPackageService packages, ILearningRecordService learningRecords)
		{
			_courses = courses;
			_banks = banks;
			_origins = origins;
			_eventAggregator = eventAggregator;
			_packages = packages;
			_learningRecords = learningRecords;
		}

		public IReadOnlyList<LmsStarterCourseManifest> GetCatalog() => LmsStarterCourseCatalog.All;

		public IReadOnlyList<LmsStarterCourseManifest> GetCatalog(string culture) => LmsStarterCourseCatalog.AllFor(culture);

		private static string PackageFileName(LmsStarterCourseManifest manifest) =>
			$"{manifest.Key}.v{manifest.Revision.ToString(CultureInfo.InvariantCulture)}.zip";

		private static Stream OpenPackage(LmsStarterCourseManifest manifest) =>
			typeof(LmsStarterCourseService).Assembly.GetManifestResourceStream("Resgrid.Services.LmsStarterPackages." + PackageFileName(manifest));

		public byte[] GetPrintableMaterial(string starterKey, bool instructorPlan)
		{
			var manifest = LmsStarterCourseCatalog.Find(starterKey);
			if (manifest?.IsScormCourse != true)
				return null;

			using var package = OpenPackage(manifest);
			if (package == null)
				return null;

			using var archive = new ZipArchive(package, ZipArchiveMode.Read);
			using var pdf = archive.GetEntry(instructorPlan ? "instructor-plan.pdf" : "learner-handout.pdf")?.Open();
			if (pdf == null)
				return null;

			using var material = new MemoryStream();
			pdf.CopyTo(material);
			return material.ToArray();
		}

		/// <summary>The attribution line recorded on a clone and shown on its overview.</summary>
		public static string AttributionFor(LmsStarterCourseManifest manifest, string locale) =>
			string.Format(CultureInfo.InvariantCulture, LmsText.Get(manifest.IsScormCourse ? "Studio.ScormStarterAttribution" : "Studio.StarterAttribution", locale),
				manifest.Title, manifest.Revision);

		/// <summary>A starter as a course plan: its modules and lessons, its check as a question bank and a closing assessment, the attribution kept.</summary>
		public static LmsCoursePlan PlanFor(LmsStarterCourseManifest manifest, string locale)
		{
			// Round 9C: the clone carries the starter's text in the author's language (machine-translated variants; English otherwise).
			manifest = LmsStarterCourseCatalog.Localized(manifest, locale);
			var attribution = AttributionFor(manifest, locale);
			var plan = new LmsCoursePlan
			{
				Title = manifest.Title,
				Code = manifest.Code,
				Summary = manifest.Summary,
				Tags = manifest.Tags,
				Hours = manifest.Hours,
				OverviewHtml = (manifest.OverviewHtml ?? string.Empty) + "<p><em>" + WebUtility.HtmlEncode(attribution) + "</em></p>",
				Modules = (manifest.Modules ?? new List<LmsStarterModule>()).Select(m => new LmsCoursePlanModule
				{
					Title = m.Title,
					Lessons = (m.Lessons ?? new List<LmsStarterLesson>()).Select(l => new LmsCoursePlanLesson { Title = l.Title, Html = l.Html }).ToList()
				}).ToList()
			};

			if (manifest.IsScormCourse)
			{
				plan.Modules.Add(new LmsCoursePlanModule
				{
					Title = manifest.Title,
					Lessons = [new LmsCoursePlanLesson { Title = manifest.Title }]
				});
				return plan;
			}

			if (manifest.Check?.Questions?.Count > 0)
			{
				plan.BankName = string.Format(CultureInfo.InvariantCulture, LmsText.Get("Studio.StarterBankName", locale), manifest.Title);
				plan.BankDescription = attribution;
				plan.CheckModuleTitle = manifest.Check.Module;
				plan.CheckLessonTitle = manifest.Check.Title;
				plan.CheckPassMark = manifest.Check.PassMark;
				plan.Questions = manifest.Check.Questions.Select(q => new LmsCoursePlanQuestion
				{
					Text = q.Text,
					Options = q.Options.ToList(),
					CorrectIndex = q.Correct,
					Explanation = q.Explanation,
					Kind = q.IsTrueFalse ? (int)LmsQuestionKinds.TrueFalse : (int)LmsQuestionKinds.SingleChoice
				}).ToList();
			}
			return plan;
		}

		public async Task<LmsCourseDraftResult> CloneAsync(LmsActor actor, string starterKey, string locale, CancellationToken cancellationToken = default)
		{
			var manifest = LmsStarterCourseCatalog.Find(starterKey);
			if (manifest == null || manifest.IsPartnerSlot)
				return new LmsCourseDraftResult { Outcome = LmsStudioOutcomes.NotFound };
			if (actor == null || !actor.IsCurrentMember || actor.Gate?.CanAuthor != true)
				return new LmsCourseDraftResult { Outcome = LmsStudioOutcomes.NotEntitled };
			if (!actor.MayManage)
				return new LmsCourseDraftResult { Outcome = LmsStudioOutcomes.NotAllowed };

			int? packageId = null;
			int? categoryId = null;
			if (manifest.IsScormCourse)
			{
				if (!string.IsNullOrEmpty(manifest.CategoryCode))
				{
					var categories = await _learningRecords.GetCategoriesAsync(actor.DepartmentId);
					categoryId = categories?.FirstOrDefault(c => c.DepartmentId == actor.DepartmentId && !c.IsDeleted &&
						string.Equals(c.Code, manifest.CategoryCode, StringComparison.OrdinalIgnoreCase))?.TrainingCategoryId;
				}

				var package = await EnsurePackageAsync(actor, manifest, cancellationToken);
				if (package == null)
					return new LmsCourseDraftResult { Outcome = LmsStudioOutcomes.StarterPackageUnavailable };

				packageId = package.LmsContentPackageId;
			}

			var written = await LmsCoursePlanWriter.WriteAsync(_courses, _banks, actor, PlanFor(manifest, locale), cancellationToken, packageId, categoryId);
			if (!written.Succeeded)
				return new LmsCourseDraftResult { Outcome = LmsStudioOutcomes.NotSaved };

			var origin = new LmsCourseOrigin
			{
				DepartmentId = actor.DepartmentId,
				LmsCourseId = written.Course.LmsCourseId,
				LmsCourseVersionId = written.Version.LmsCourseVersionId,
				OriginKind = (int)LmsCourseOriginKinds.Starter,
				SourceKey = manifest.SourceKey,
				SourceName = LmsStarterCourseCatalog.SourceName,
				SourceVersion = manifest.Revision.ToString(CultureInfo.InvariantCulture),
				License = manifest.License,
				Attribution = AttributionFor(manifest, locale),
				CreatedOn = DateTime.UtcNow,
				CreatedByUserId = actor.UserId
			};
			try
			{
				await _origins.InsertAsync(origin, cancellationToken, true);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				// The overview carries the attribution line either way.
				Logging.LogException(ex, $"The attribution of cloned starter course {written.Course.LmsCourseId} could not be saved.");
			}

			_eventAggregator?.SendMessage<AuditEvent>(new AuditEvent
			{
				DepartmentId = actor.DepartmentId,
				UserId = actor.UserId,
				Type = AuditLogTypes.LmsStarterCourseCloned,
				After = JsonConvert.SerializeObject(new { written.Course.LmsCourseId, written.Version.LmsCourseVersionId, origin.SourceKey, origin.SourceVersion, origin.License }),
				Successful = true,
				ServerName = Environment.MachineName
			});

			return new LmsCourseDraftResult
			{
				Outcome = LmsStudioOutcomes.Created,
				LmsCourseId = written.Course.LmsCourseId,
				LmsCourseVersionId = written.Version.LmsCourseVersionId,
				LmsQuestionBankId = written.LmsQuestionBankId,
				LmsContentPackageId = packageId,
				Modules = written.Modules,
				Lessons = written.Lessons,
				Questions = written.Questions
			};
		}

		private async Task<LmsContentPackage> EnsurePackageAsync(LmsActor actor, LmsStarterCourseManifest manifest, CancellationToken cancellationToken)
		{
			if (!_packages.IsStoreConfigured)
				return null;

			try
			{
				using var stream = OpenPackage(manifest);
				if (stream == null)
					return null;

				var sha = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
				var packages = await _packages.GetPackagesAsync(actor.DepartmentId);
				var existing = packages.Where(p => p.DepartmentId == actor.DepartmentId && !p.IsDeleted &&
						p.Standard == (int)LmsContentStandards.Scorm12 &&
						(p.Status is (int)LmsContentPackageStatuses.Queued or (int)LmsContentPackageStatuses.Processing or (int)LmsContentPackageStatuses.Ready) &&
						string.Equals(p.Sha256, sha, StringComparison.OrdinalIgnoreCase))
					.OrderByDescending(p => p.Status)
					.FirstOrDefault();
				if (existing != null)
					return existing;

				stream.Position = 0;
				var uploaded = await _packages.UploadAsync(actor, PackageFileName(manifest), stream, stream.Length, cancellationToken);
				return uploaded.Succeeded ? uploaded.Value as LmsContentPackage : null;
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
			{
				Logging.LogException(ex, $"The bundled LMS course {manifest.Key} could not be imported for department {actor.DepartmentId}.");
				return null;
			}
		}
	}
}
