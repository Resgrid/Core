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
	/// PR #596 review round 2 (fork C, IN4735336988): a Protected computed (ActivityDigest) field read from a draft follows the rule of a stored
	/// Protected value. It is sealed as finalize stores it and revealed for the caller; a caller without the reveal grant gets the withheld
	/// cell (sentinel, WithheldFieldKeys) and never the digest's references, counts or display text.
	/// </summary>
	[TestFixture]
	public class Pr596ForkCRecordComputedValueTests
	{
		private const string RecordId = "rec-1";

		private sealed class Source : IRecordActivityDigestSource
		{
			public Task<string> ComputeAsync(int departmentId, string recordId, string digestKind, CancellationToken cancellationToken = default, bool freezing = false)
			{
				var digest = new ShiftLogDigest { Kind = digestKind, ComputedOn = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc) };
				digest.Sources.Add(new ShiftLogDigestSource { Key = ShiftLogDigestSources.Calls, Count = 3, References = { new ShiftLogDigestReference { Id = "771" } } });
				return Task.FromResult(ShiftLogDigest.Serialize(digest));
			}
		}

		private readonly List<RmsRecordValue> _stored = new List<RmsRecordValue>();
		private readonly Dictionary<string, string> _sealedPlaintext = new Dictionary<string, string>();
		private Mock<IRecordsProtectionService> _protection;
		private bool _readerHoldsGrant;
		private RecordTypedValuesService _sut;

		[SetUp]
		public void SetUp()
		{
			_stored.Clear(); _sealedPlaintext.Clear(); _readerHoldsGrant = false;
			var values = new Mock<IRmsRecordValuesRepository>();
			values.Setup(v => v.GetForRecordAsync(Dept, RecordId, It.IsAny<string>())).ReturnsAsync(() => _stored.ToList());
			_protection = new Mock<IRecordsProtectionService>();
			// Seals as the real seam does under enforcement: a ProtectionRequired row packs its typed columns into its envelope.
			_protection.Setup(p => p.ProtectValuesAsync(Dept, It.IsAny<IReadOnlyList<RmsRecordValue>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((int _, IReadOnlyList<RmsRecordValue> rows, string _, CancellationToken _) =>
				{
					foreach (var row in rows.Where(r => r.ProtectionRequired))
					{
						_sealedPlaintext[row.RmsRecordValueId] = RmsRecordValuePack.Pack(row);
						row.ProtectedEnvelope = ProtectedDataEnvelope.Prefix + "sealed-" + row.RmsRecordValueId; row.IsProtected = true; RmsRecordValuePack.Clear(row);
					}
				})
				.Returns(Task.CompletedTask);
			// Reveals for a reader holding the grant (unpacks the envelope); refuses otherwise (the row keeps its envelope, as RevealValuesAsync leaves it).
			_protection.Setup(p => p.RevealValuesAsync(Dept, It.IsAny<IReadOnlyList<RmsRecordValue>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, IReadOnlyList<RmsRecordValue> rows, CancellationToken _) =>
				{
					var result = new ProtectedReadResult { IsProtected = true };
					foreach (var row in rows.Where(r => r.IsSealed))
					{
						if (!_readerHoldsGrant || !_sealedPlaintext.TryGetValue(row.RmsRecordValueId, out var plaintext)) { result.RedactedFields.Add(RmsProtectedFields.ValueFieldId); result.ProtectedReason = "step_up_required"; continue; }
						RmsRecordValuePack.Unpack(row, plaintext); row.ProtectedEnvelope = null;
					}
					return result;
				});
			var groups = new Mock<IRmsRecordValueGroupsRepository>();
			groups.Setup(g => g.GetForRecordAsync(Dept, RecordId, It.IsAny<string>())).ReturnsAsync(new List<RmsRecordValueGroup>());
			_sut = new RecordTypedValuesService(values.Object, groups.Object, Mock.Of<IRmsRecordAttachmentsRepository>(), Mock.Of<IDepartmentsService>(), Mock.Of<IUnitsService>(),
				Mock.Of<IDepartmentGroupsService>(), Mock.Of<IContactsService>(), Mock.Of<ICallsService>(), Mock.Of<IInventoryService>(), _protection.Object,
				new Lazy<IRecordActivityDigestSource>(() => new Source()));
		}

		private static RmsRecordDefinitionVersion Version(RmsFieldClassification classification) => new RmsRecordDefinitionVersion
		{
			RmsRecordDefinitionVersionId = "v1", DefinitionKey = "shift-log", Version = 1,
			Schema = Schema(Section("activity", "Activity", Field("digest", RmsFieldType.ActivityDigest, classification: classification, configure: f => f.ReferenceType = ShiftLogDigestKinds.Activity)))
		};

		[Test]
		public async Task Pr596R2_a_protected_computed_draft_cell_is_withheld_from_a_reader_without_the_reveal_grant()
		{
			var set = await _sut.HydrateAsync(Dept, RecordId, null, Version(RmsFieldClassification.Protected), true);

			var cell = set.Scalar("digest");
			cell.Withheld.Should().BeTrue();
			cell.Display.Should().Be(RecordTypedValuesService.Redacted);
			cell.Value.Should().BeNull("the snapshot never reaches the cell");
			cell.ReferenceId.Should().BeNull("nor its fingerprint");
			set.WithheldFieldKeys.Should().Contain("digest");
			_stored.Should().BeEmpty("a draft read stores nothing");
		}

		[Test]
		public async Task Pr596R2_a_protected_computed_draft_cell_shows_for_a_reader_holding_the_reveal_grant()
		{
			_readerHoldsGrant = true;
			var set = await _sut.HydrateAsync(Dept, RecordId, null, Version(RmsFieldClassification.Protected), true);

			var cell = set.Scalar("digest");
			cell.Withheld.Should().BeFalse();
			cell.Display.Should().Contain("Calls: 3");
			ShiftLogDigest.Parse(cell.Value).CountOf(ShiftLogDigestSources.Calls).Should().Be(3);
			set.WithheldFieldKeys.Should().BeEmpty();
		}

		[Test]
		public async Task Pr596R2_a_protected_computed_draft_cell_that_cannot_be_sealed_for_the_reader_is_withheld()
		{
			_protection.Setup(p => p.ProtectValuesAsync(Dept, It.IsAny<IReadOnlyList<RmsRecordValue>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new RecordProtectedContentException("step_up_required", "typed value"));
			var set = await _sut.HydrateAsync(Dept, RecordId, null, Version(RmsFieldClassification.Protected), true);

			var cell = set.Scalar("digest");
			cell.Withheld.Should().BeTrue("fail closed: never the plaintext");
			cell.Value.Should().BeNull();
			set.WithheldFieldKeys.Should().Contain("digest");
		}

		[Test]
		public async Task Pr596R2_a_standard_computed_draft_cell_is_neither_sealed_nor_withheld()
		{
			var set = await _sut.HydrateAsync(Dept, RecordId, null, Version(RmsFieldClassification.Standard), false);

			set.Scalar("digest").Withheld.Should().BeFalse();
			set.Scalar("digest").Display.Should().Contain("Calls: 3");
			_protection.Verify(p => p.ProtectValuesAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<RmsRecordValue>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Pr596R2_a_protected_computed_draft_cell_of_a_department_that_does_not_seal_shows_as_its_other_protected_values()
		{
			// Protection off: the seam passes the row through unsealed, as it does every other Protected value.
			_protection.Setup(p => p.ProtectValuesAsync(Dept, It.IsAny<IReadOnlyList<RmsRecordValue>>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
			var set = await _sut.HydrateAsync(Dept, RecordId, null, Version(RmsFieldClassification.Protected), true);

			set.Scalar("digest").Withheld.Should().BeFalse();
			set.Scalar("digest").Display.Should().Contain("Calls: 3");
		}
	}
}
