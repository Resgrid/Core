using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Saving a call never hands the repository the notes and attachments already stored: it deletes every stored child
	/// missing from a list and rewrites the rest, so a restricted voice recording left out of the list, or a note added while
	/// the call was being edited, was lost. Also the call priorities: cached, never shared as one mutable list, and the
	/// department's own name before the built-in one.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class CallsServiceStoredContentTests
	{
		private const int DepartmentId = 10;

		private Mock<ICallsRepository> _calls;
		private Mock<IDepartmentCallPriorityRepository> _priorities;
		private Mock<ICacheProvider> _cache;
		private Mock<IIndoorMapService> _indoorMaps;
		private Mock<IProtectedWriteService> _protectedWrites;
		private CallsService _service;
		private List<(List<CallAttachment> Attachments, List<CallNote> Notes, int Dispatches)> _persisted;
		private bool _cacheEnabled;

		[SetUp]
		public void SetUp()
		{
			_cacheEnabled = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = false;

			_persisted = new List<(List<CallAttachment> Attachments, List<CallNote> Notes, int Dispatches)>();
			_calls = new Mock<ICallsRepository>();
			_calls.Setup(x => x.SaveOrUpdateAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Call c, CancellationToken _, bool __) =>
				{
					// A copy: the lists go back on the call after the save.
					_persisted.Add((c.Attachments?.ToList(), c.CallNotes?.ToList(), c.Dispatches?.Count ?? 0));
					return c;
				});

			_protectedWrites = new Mock<IProtectedWriteService>();
			_protectedWrites.Setup(x => x.PrepareCallWriteAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<Call>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ProtectedWriteResult.Allowed());

			_priorities = new Mock<IDepartmentCallPriorityRepository>();
			_cache = new Mock<ICacheProvider>();
			_indoorMaps = new Mock<IIndoorMapService>();

			_service = new CallsService(
				_calls.Object, Mock.Of<ICommunicationService>(), Mock.Of<ICallDispatchesRepository>(),
				Mock.Of<ICallTypesRepository>(), Mock.Of<ICallEmailFactory>(), _cache.Object,
				Mock.Of<ICallNotesRepository>(), Mock.Of<ICallAttachmentRepository>(), Mock.Of<ICallDispatchGroupRepository>(),
				Mock.Of<ICallDispatchUnitRepository>(), Mock.Of<ICallDispatchRoleRepository>(), _priorities.Object,
				Mock.Of<IShortenUrlProvider>(), Mock.Of<ICallProtocolsRepository>(), Mock.Of<IGeoLocationProvider>(),
				Mock.Of<IDepartmentsService>(), Mock.Of<ICallReferencesRepository>(), Mock.Of<ICallContactsRepository>(),
				_indoorMaps.Object, Mock.Of<ICallVideoFeedRepository>(), Mock.Of<ICallNumberingService>(),
				new Lazy<IProtectedWriteService>(() => _protectedWrites.Object));
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _cacheEnabled;

		private static Call StoredCall() => new Call
		{
			CallId = 42, DepartmentId = DepartmentId, Number = "26-100", Name = "Structure Fire", LoggedOn = DateTime.UtcNow,
			Attachments = new List<CallAttachment> { new CallAttachment { CallAttachmentId = 7, CallId = 42, FileName = "scene.jpg" } },
			CallNotes = new List<CallNote> { new CallNote { CallNoteId = 8, CallId = 42, Note = "On scene" } },
			Dispatches = new List<CallDispatch> { new CallDispatch { CallDispatchId = 9, CallId = 42, UserId = "responder" } }
		};

		[Test]
		public async Task Saving_a_stored_call_leaves_its_stored_notes_and_attachments_alone()
		{
			var call = StoredCall();

			var saved = await _service.SaveCallAsync(call);

			_persisted.Should().ContainSingle();
			_persisted[0].Attachments.Should().BeNull("a list with stored rows makes the repository delete every other attachment of the call");
			_persisted[0].Notes.Should().BeNull("a list with stored rows makes the repository delete every other note of the call");
			_persisted[0].Dispatches.Should().Be(1, "who is on the call is still saved with it");

			// The callers read them after the save (the dispatch queue reads the dispatch audio).
			saved.Attachments.Should().ContainSingle().Which.CallAttachmentId.Should().Be(7);
			saved.CallNotes.Should().ContainSingle().Which.CallNoteId.Should().Be(8);
		}

		[Test]
		public async Task Only_the_new_notes_and_attachments_of_a_stored_call_are_saved_with_it()
		{
			var call = StoredCall();
			call.Attachments.Add(new CallAttachment { FileName = "new.jpg" });
			call.CallNotes.Add(new CallNote { Note = "Just typed" });

			await _service.SaveCallAsync(call);

			_persisted[0].Attachments.Should().ContainSingle().Which.FileName.Should().Be("new.jpg");
			_persisted[0].Notes.Should().ContainSingle().Which.Note.Should().Be("Just typed");
			call.Attachments.Should().HaveCount(2);
			call.CallNotes.Should().HaveCount(2);
		}

		[Test]
		public async Task A_new_call_is_saved_with_everything_on_it()
		{
			var call = StoredCall();
			call.CallId = 0;
			call.Attachments = new List<CallAttachment> { new CallAttachment { FileName = "email.pdf" } };
			call.CallNotes = new List<CallNote> { new CallNote { Note = "From the email" } };

			await _service.SaveCallAsync(call);

			_persisted[0].Attachments.Should().ContainSingle();
			_persisted[0].Notes.Should().ContainSingle();
		}

		[Test]
		public async Task The_lists_are_put_back_when_the_save_fails()
		{
			_calls.Setup(x => x.SaveOrUpdateAsync(It.IsAny<Call>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new TimeoutException());
			var call = StoredCall();

			await ((Func<Task>)(() => _service.SaveCallAsync(call))).Should().ThrowAsync<TimeoutException>();

			call.Attachments.Should().ContainSingle();
			call.CallNotes.Should().ContainSingle();
		}

		[TestCase(DepartmentId, "zone-1")]
		[TestCase(99, null)]
		public async Task An_indoor_zone_is_kept_only_when_the_department_owns_it(int zoneDepartmentId, string expectedZoneId)
		{
			_indoorMaps.Setup(x => x.GetZoneByIdAsync("zone-1")).ReturnsAsync(new IndoorMapZone { IndoorMapZoneId = "zone-1", IndoorMapFloorId = "floor-1", CenterLatitude = 1, CenterLongitude = 2 });
			_indoorMaps.Setup(x => x.GetFloorByIdAsync("floor-1")).ReturnsAsync(new IndoorMapFloor { IndoorMapFloorId = "floor-1", IndoorMapId = "map-1" });
			_indoorMaps.Setup(x => x.GetIndoorMapByIdAsync("map-1")).ReturnsAsync(new IndoorMap { IndoorMapId = "map-1", DepartmentId = zoneDepartmentId });
			_indoorMaps.Setup(x => x.GetZoneDisplayNameAsync("zone-1")).ReturnsAsync("Mall, floor 1, food court");
			var call = StoredCall();
			call.IndoorMapZoneId = "zone-1";

			var saved = await _service.SaveCallAsync(call);

			saved.IndoorMapZoneId.Should().Be(expectedZoneId);
			saved.IndoorMapFloorId.Should().Be(expectedZoneId == null ? null : "floor-1");
			saved.Address.Should().Be(expectedZoneId == null ? null : "Mall, floor 1, food court");
		}

		private void DepartmentPriorities(params DepartmentCallPriority[] priorities) =>
			_priorities.Setup(x => x.GetAllByDepartmentIdAsync(DepartmentId)).ReturnsAsync(priorities);

		[Test]
		public async Task Cached_priorities_are_answered_from_the_cache()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
			var cached = new List<DepartmentCallPriority> { new DepartmentCallPriority { DepartmentCallPriorityId = 55, DepartmentId = DepartmentId, Name = "Priority 1" } };
			_cache.Setup(x => x.RetrieveAsync(It.IsAny<string>(), It.IsAny<Func<Task<List<DepartmentCallPriority>>>>(), It.IsAny<TimeSpan>())).ReturnsAsync(cached);

			var priorities = await _service.GetCallPrioritiesForDepartmentAsync(DepartmentId);

			priorities.Select(x => x.DepartmentCallPriorityId).Should().Equal(55);
			_priorities.Verify(x => x.GetAllByDepartmentIdAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public void Changing_a_built_in_priority_reaches_no_other_caller()
		{
			var first = _service.GetDefaultCallPriorities();
			first[0].Name = "Changed";
			first.RemoveAt(3);

			var second = _service.GetDefaultCallPriorities();

			second.Select(x => x.DepartmentCallPriorityId).Should().Equal(0, 1, 2, 3);
			second.Select(x => x.BaseType).Should().Equal(0, 1, 2, 3);
			second[0].Name.Should().NotBe("Changed");
			second.Should().OnlyContain(x => x.IsSystemPriority);
		}

		[Test]
		public async Task A_department_that_owns_a_built_in_priority_number_sees_its_own_name_and_color()
		{
			DepartmentPriorities(new DepartmentCallPriority { DepartmentCallPriorityId = 3, DepartmentId = DepartmentId, Name = "Routine", Color = "#123456" });

			(await _service.CallPriorityToStringAsync(3, DepartmentId)).Should().Be("Routine");
			(await _service.CallPriorityToColorAsync(3, DepartmentId)).Should().Be("#123456");
			(await _service.CallPriorityToStringAsync(2, DepartmentId)).Should().Be("High");
		}

		[Test]
		public async Task A_department_without_priorities_sees_the_built_in_names()
		{
			DepartmentPriorities();

			(await _service.CallPriorityToStringAsync(0, DepartmentId)).Should().Be("Low");
			(await _service.CallPriorityToStringAsync(3, DepartmentId)).Should().Be("Emergency");
			(await _service.CallPriorityToColorAsync(3, DepartmentId)).Should().Be("#FF0000");
			(await _service.CallPriorityToStringAsync(777, DepartmentId)).Should().Be("Low");
		}
	}
}
