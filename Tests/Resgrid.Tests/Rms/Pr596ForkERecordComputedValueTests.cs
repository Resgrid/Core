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
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Records;
using static Resgrid.Tests.Rms.RmsDefinitionHarness;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// PR #596 review (fork E): a computed (ActivityDigest) field classified Protected is sealed before finalize stores it, as every other
	/// Protected typed value is; and the Records seam is told whether it is computing for a draft read or for the freeze.
	/// </summary>
	[TestFixture]
	public class Pr596ForkERecordComputedValueTests
	{
		private const string RecordId = "rec-1";

		private sealed class Source : IRecordActivityDigestSource
		{
			public readonly List<bool> Calls = new List<bool>();
			public Task<string> ComputeAsync(int departmentId, string recordId, string digestKind, CancellationToken cancellationToken = default, bool freezing = false)
			{
				Calls.Add(freezing);
				var digest = new ShiftLogDigest { Kind = digestKind, ComputedOn = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc) };
				digest.Sources.Add(new ShiftLogDigestSource { Key = ShiftLogDigestSources.Calls, Count = 1, References = { new ShiftLogDigestReference { Id = "77" } } });
				return Task.FromResult(ShiftLogDigest.Serialize(digest));
			}
		}

		private readonly List<RmsRecordValue> _stored = new List<RmsRecordValue>();
		private readonly List<string> _sequence = new List<string>();
		private Mock<IRmsRecordValuesRepository> _values;
		private Mock<IRecordsProtectionService> _protection;
		private Source _source;
		private RecordTypedValuesService _sut;

		[SetUp]
		public void SetUp()
		{
			_stored.Clear(); _sequence.Clear();
			_values = new Mock<IRmsRecordValuesRepository>();
			_values.Setup(v => v.GetForRecordAsync(Dept, RecordId, It.IsAny<string>())).ReturnsAsync(() => _stored.ToList());
			_values.Setup(v => v.InsertAsync(It.IsAny<RmsRecordValue>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((RmsRecordValue row, CancellationToken _, bool _) => { _sequence.Add("insert:" + row.FieldKey); _stored.Add(row); return row; });
			_protection = new Mock<IRecordsProtectionService>();
			// Seals as the real seam does: a ProtectionRequired row packs its typed columns into its envelope and keeps none in plaintext.
			_protection.Setup(p => p.ProtectValuesAsync(Dept, It.IsAny<IReadOnlyList<RmsRecordValue>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((int _, IReadOnlyList<RmsRecordValue> rows, string _, CancellationToken _) =>
				{
					foreach (var row in rows)
					{
						_sequence.Add("protect:" + row.FieldKey);
						if (!row.ProtectionRequired) continue;
						row.ProtectedEnvelope = ProtectedDataEnvelope.Prefix + "sealed"; row.IsProtected = true; RmsRecordValuePack.Clear(row);
					}
				})
				.Returns(Task.CompletedTask);
			_protection.Setup(p => p.RevealValuesAsync(Dept, It.IsAny<IReadOnlyList<RmsRecordValue>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProtectedReadResult());
			_source = new Source();
			var groups = new Mock<IRmsRecordValueGroupsRepository>();
			groups.Setup(g => g.GetForRecordAsync(Dept, RecordId, It.IsAny<string>())).ReturnsAsync(new List<RmsRecordValueGroup>());
			_sut = new RecordTypedValuesService(_values.Object, groups.Object, Mock.Of<IRmsRecordAttachmentsRepository>(), Mock.Of<IDepartmentsService>(), Mock.Of<IUnitsService>(),
				Mock.Of<IDepartmentGroupsService>(), Mock.Of<IContactsService>(), Mock.Of<ICallsService>(), Mock.Of<IInventoryService>(), _protection.Object,
				new Lazy<IRecordActivityDigestSource>(() => _source));
		}

		private static RmsRecordDefinitionVersion Version(RmsFieldClassification classification) => new RmsRecordDefinitionVersion
		{
			RmsRecordDefinitionVersionId = "v1", DefinitionKey = "shift-log", Version = 1,
			Schema = Schema(Section("activity", "Activity", Field("digest", RmsFieldType.ActivityDigest, classification: classification, configure: f => f.ReferenceType = ShiftLogDigestKinds.Activity)))
		};

		[Test]
		public async Task Pr596_a_protected_computed_field_is_sealed_before_finalize_stores_it()
		{
			(await _sut.FreezeComputedValuesAsync(Dept, RecordId, Version(RmsFieldClassification.Protected))).Should().Be(1);

			var row = _stored.Single();
			row.ProtectionRequired.Should().BeTrue("the field is Protected");
			row.IsSealed.Should().BeTrue();
			row.ReferenceSnapshotJson.Should().BeNull("the digest is never stored in plaintext");
			_sequence.Should().Equal("protect:digest", "insert:digest");
			_source.Calls.Should().Equal(true);
		}

		[Test]
		public async Task Pr596_a_standard_computed_field_is_stored_as_it_was()
		{
			await _sut.FreezeComputedValuesAsync(Dept, RecordId, Version(RmsFieldClassification.Standard));
			var row = _stored.Single();
			row.ProtectionRequired.Should().BeFalse();
			row.IsSealed.Should().BeFalse();
			ShiftLogDigest.Parse(row.ReferenceSnapshotJson).CountOf(ShiftLogDigestSources.Calls).Should().Be(1);
		}

		[Test]
		public async Task Pr596_a_draft_read_asks_the_seam_for_a_read_and_finalize_for_the_freeze()
		{
			var set = await _sut.HydrateAsync(Dept, RecordId, null, Version(RmsFieldClassification.Standard), true);
			set.Scalar("digest").Display.Should().Contain("Calls: 1");
			_source.Calls.Should().Equal(false);
			_stored.Should().BeEmpty("a draft read stores nothing");
		}
	}
}
