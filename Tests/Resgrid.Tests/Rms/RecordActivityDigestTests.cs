using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Services.Records;
using static Resgrid.Tests.Rms.RmsDefinitionHarness;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// Workforce Pro SM12 in the Records engine: RmsFieldType.ActivityDigest is read-only (never accepted from input), computed on read while
	/// the record is a draft, frozen into the record at finalize (references and counts, part of the revision checksum), and kept frozen
	/// through an amendment. The add-on template is installable only through its own path and floors its narrative fields at Protected.
	/// </summary>
	[TestFixture]
	public class RecordActivityDigestTests
	{
		/// <summary>A digest source whose counts the test changes (the module data moving after finalize).</summary>
		private sealed class Source : IRecordActivityDigestSource
		{
			public int Calls = 3;
			public int Reads;
			public Task<string> ComputeAsync(int departmentId, string recordId, string digestKind, CancellationToken cancellationToken = default, bool freezing = false)
			{
				Reads++;
				if (digestKind != ShiftLogDigestKinds.Activity) return Task.FromResult<string>(null);
				var digest = new ShiftLogDigest
				{
					Kind = digestKind, WindowStartUtc = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc), WindowEndUtc = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc),
					ComputedOn = new DateTime(2026, 11, 28, 18, 0, 0, DateTimeKind.Utc),
					Sources = { new ShiftLogDigestSource { Key = ShiftLogDigestSources.Calls, Count = Calls, References = Enumerable.Range(1, Calls).Select(i => new ShiftLogDigestReference { Id = (100 + i).ToString() }).ToList() } }
				};
				return Task.FromResult(ShiftLogDigest.Serialize(digest));
			}
		}

		private RmsDefinitionHarness _h;
		private Source _source;
		private RecordTypedValuesService _typed;
		private RecordDefinitionsService _definitions;
		private RecordsService _records;

		[SetUp]
		public void SetUp()
		{
			_h = new RmsDefinitionHarness();
			_source = new Source();
			// The harness's services, rebuilt with a digest source (what the add-on registers in production).
			_typed = new RecordTypedValuesService(_h.Defs.ValuesRepo.Object, _h.Defs.GroupsRepo.Object, _h.Store.AttachmentsRepo.Object, _h.Departments.Object, _h.Units.Object,
				_h.Groups.Object, _h.Contacts.Object, _h.Calls.Object, _h.Inventory.Object, _h.Protection, new Lazy<IRecordActivityDigestSource>(() => _source));
			_definitions = new RecordDefinitionsService(_h.Defs.DefinitionsRepo.Object, _h.Defs.VersionsRepo.Object, _h.Defs.SectionsRepo.Object, _h.Defs.FieldsRepo.Object,
				_h.Store.RecordsRepo.Object, _h.Defs.ValuesRepo.Object, _typed, _h.Templates, _h.Authorization.Object, _h.Protection, _h.Outbox, _h.Flags.Object, _h.Store.AuditsRepo.Object, _h.Store.UnitOfWork.Object);
			_records = new RecordsService(_h.Store.RecordsRepo.Object, new RmsRecordValueService(_h.Store.DetailsRepo.Object), _h.Store.ParticipantsRepo.Object, _h.Store.UnitsRepo.Object,
				_h.Store.AttachmentsRepo.Object, _h.Store.RevisionsRepo.Object, _h.Evidence.Object, _h.Store.ScopesRepo.Object, _h.Store.SharesRepo.Object, _h.Store.ProjectionsRepo.Object,
				_h.Store.AuditsRepo.Object, _h.Outbox, _h.Cutover.Object, _h.Settings.Object, _h.Groups.Object, _h.Profiles.Object, _h.Units.Object, _h.Calls.Object, _h.Adp.Object,
				_h.Store.UnitOfWork.Object, _h.OutboundQueue.Object, new NullRecordAttachmentScanner(), _h.Authorization.Object, Mock.Of<IRecordsUdfService>(), _h.Protection, _definitions, _typed, _h.Roles.Object, _h.Departments.Object);
		}

		private async Task<RmsRecordDefinitionVersion> InstallAsync()
		{
			var created = await _definitions.CreateFromAddOnTemplateAsync(Dept, Admin, new RecordDefinitionCreateInput { DefinitionKey = ShiftLogRules.DefinitionKey, Name = "Shift log", TemplateKey = ShiftLogRules.TemplateKey });
			return await _definitions.PublishAsync(Dept, Admin, ShiftLogRules.DefinitionKey, created.Draft.Version, created.Draft.RowVersion);
		}

		private Task<RecordAggregate> NewLogAsync(params RecordValueInput[] values) => _records.CreateDraftAsync(Dept, Admin, new RecordDraftInput { DefinitionKey = ShiftLogRules.DefinitionKey, Values = values.ToList() });

		[Test]
		public async Task The_add_on_template_is_not_offered_but_installs_through_its_own_path_with_protected_narrative()
		{
			RecordTemplateCatalog.Packs.Should().NotContain(p => p.Key == ShiftLogRules.TemplateKey, "never offered in the template catalog");
			RecordTemplateCatalog.Find(ShiftLogRules.TemplateKey).Should().BeNull();
			RecordTemplateCatalog.FindAny(ShiftLogRules.TemplateKey).Should().NotBeNull("an installed definition keeps its pack floors");
			Func<Task> generic = () => _definitions.CreateAsync(Dept, Admin, new RecordDefinitionCreateInput { DefinitionKey = "sneaky", Name = "Shift log", TemplateKey = ShiftLogRules.TemplateKey });
			await generic.Should().ThrowAsync<ArgumentException>("the designer cannot clone the add-on template");

			var version = await InstallAsync();
			version.IsPublished.Should().BeTrue();
			var schema = version.Schema;
			schema.FindField("digest").Type.Should().Be(RmsFieldType.ActivityDigest);
			schema.FindField("digest").ReferenceType.Should().Be(ShiftLogDigestKinds.Activity);
			schema.FindField("text").Classification.Should().Be(RmsFieldClassification.Protected);
			schema.FindField("summary").Classification.Should().Be(RmsFieldClassification.Protected);
			schema.SectionOf("text").Repeating.Should().BeTrue();
			RecordTemplateCatalog.FindAny(ShiftLogRules.TemplateKey).FloorFor("text").Should().Be(RmsFieldClassification.Protected);
		}

		[Test]
		public async Task An_activity_digest_is_never_accepted_from_input()
		{
			var version = await InstallAsync();
			var validation = await _typed.ValidateAsync(Dept, version, new List<RecordValueInput> { Value("activity", "digest", "{\"Sources\":[]}") }, false);
			validation.IsValid.Should().BeFalse();
			validation.Issues.Should().Contain(i => i.Code == "computed_field" && i.FieldKey == "digest");
			var referenced = await _typed.ValidateAsync(Dept, version, new List<RecordValueInput> { Reference("activity", "digest", "forged") }, false);
			referenced.Issues.Should().Contain(i => i.Code == "computed_field");

			Func<Task> create = () => NewLogAsync(Value("activity", "digest", "forged"));
			await create.Should().ThrowAsync<ArgumentException>();
			_h.Defs.Values.Should().BeEmpty();
		}

		[Test]
		public async Task A_draft_computes_the_digest_on_read_and_never_round_trips_it()
		{
			await InstallAsync();
			var draft = await NewLogAsync();
			_h.Defs.Values.Should().NotContain(v => v.FieldKey == "digest", "nothing is stored while the log is open");
			var cell = draft.Values.Scalar("digest");
			cell.Display.Should().Contain("Calls: 3");
			draft.Values.ToInputs().Should().NotContain(i => i.FieldKey == "digest");

			_source.Calls = 5;
			(await _records.GetAsync(Dept, draft.Record.RmsOperationalRecordId)).Values.Scalar("digest").Display.Should().Contain("Calls: 5", "live while open");
		}

		[Test]
		public async Task Finalize_freezes_the_references_into_the_revision_and_later_module_changes_do_not_change_it()
		{
			await InstallAsync();
			var draft = await NewLogAsync(Value("entries", "time", "2026-11-28T13:00:00Z", "e1"), Value("entries", "category", "general", "e1"),
				Value("entries", "text", "Engine 1 back in service", "e1"), Reference("entries", "author", Author, null, "e1"));
			_h.Defs.Values.Single(v => v.FieldKey == "text").ProtectionRequired.Should().BeTrue("entry text is ProtectionRequired");

			var finalized = await _records.FinalizeAsync(Dept, Admin, draft.Record.RmsOperationalRecordId, draft.Record.RowVersion, "1", null, null);
			finalized.Record.State.Should().Be((int)RmsRecordState.Finalized);
			var frozen = _h.Defs.Values.Where(v => v.FieldKey == "digest").ToList();
			frozen.Should().HaveCount(2, "the draft row and its revision copy");
			frozen.Should().OnlyContain(v => v.ValueType == (int)RmsFieldType.ActivityDigest && v.ReferenceType == ShiftLogDigestKinds.Activity && v.PopulatedColumnGroups() == 1);
			var stored = ShiftLogDigest.Parse(frozen[0].ReferenceSnapshotJson);
			stored.CountOf(ShiftLogDigestSources.Calls).Should().Be(3);
			stored.Source(ShiftLogDigestSources.Calls).References.Select(r => r.Id).Should().Equal("101", "102", "103");
			frozen[0].ReferenceId.Should().Be(ShiftLogDigest.Fingerprint(frozen[0].ReferenceSnapshotJson));

			var revision = _h.Store.Revisions.Single();
			revision.SnapshotJson.Should().Contain("Calls: 3").And.Contain(frozen[0].ReferenceId.Substring(0, 16), "the checksum covers the references through their fingerprint");

			_source.Calls = 9;
			var reads = _source.Reads;
			var after = await _records.GetAsync(Dept, draft.Record.RmsOperationalRecordId);
			after.Values.Scalar("digest").Display.Should().Contain("Calls: 3", "a finalized log is immutable");
			_source.Reads.Should().Be(reads + 0, "a stored digest is never recomputed");
			after.Values.Section("entries").Rows.Single().Cell("text").Value.Should().Be("Engine 1 back in service");
		}

		[Test]
		public async Task An_amendment_keeps_the_frozen_digest()
		{
			await InstallAsync();
			var draft = await NewLogAsync();
			var finalized = await _records.FinalizeAsync(Dept, Admin, draft.Record.RmsOperationalRecordId, draft.Record.RowVersion, "1", null, null);
			var fingerprint = _h.Defs.Values.First(v => v.FieldKey == "digest").ReferenceId;
			_source.Calls = 7;

			var amendment = await _records.OpenAmendmentAsync(Dept, Admin, draft.Record.RmsOperationalRecordId);
			var saved = await _records.SaveDraftAsync(Dept, Admin, draft.Record.RmsOperationalRecordId, amendment.Record.RowVersion, new RecordDraftInput
			{
				DefinitionKey = ShiftLogRules.DefinitionKey, Values = amendment.Values.ToInputs().Concat(new[] { Value("handover", "summary", "Corrected handover") }).ToList()
			});
			saved.Values.Scalar("digest").Display.Should().Contain("Calls: 3");
			await _records.FinalizeAsync(Dept, Admin, draft.Record.RmsOperationalRecordId, saved.Record.RowVersion, "1", "correction", null);
			_h.Defs.Values.Where(v => v.FieldKey == "digest").Select(v => v.ReferenceId).Distinct().Should().Equal(fingerprint);
		}

		[Test]
		public async Task A_computed_field_cannot_repeat_be_required_searched_or_lack_a_kind()
		{
			RecordFieldSchema Digest(Action<RecordFieldSchema> configure = null) => Field("d", RmsFieldType.ActivityDigest, configure: f => { f.ReferenceType = ShiftLogDigestKinds.Activity; configure?.Invoke(f); });
			async Task<IEnumerable<string>> Codes(RecordDefinitionSchema schema) =>
				(await _definitions.ValidateAsync(Dept, new RecordDefinitionDraftInput { Name = "x", Schema = schema })).Issues.Where(i => i.Severity == "error").Select(i => i.Code);

			(await Codes(Schema(Section("main", "Main", Digest())))).Should().NotContain("computed_field");
			(await Codes(Schema(Rows("rows", "Rows", null, 5, Digest())))).Should().Contain("computed_field");
			(await Codes(Schema(Section("main", "Main", Digest(f => f.RequiredToFinalize = true))))).Should().Contain("computed_field");
			(await Codes(Schema(Section("main", "Main", Digest(f => f.Searchable = true))))).Should().Contain("computed_field");
			(await Codes(Schema(Section("main", "Main", Digest(f => f.ReferenceType = null))))).Should().Contain("computed_field");
		}
	}
}
