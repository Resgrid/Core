using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Contacts;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Editing contacts on the web: only the department's own contact, a mailing address never written over the physical one it
	/// shared a row with, a new category never saved over an existing one, and every edit behind the contact edit right.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class ContactsControllerEditTests
	{
		private const int DepartmentId = 12;
		private const string UserId = "editor-1";

		private Dictionary<Type, Mock> _mocks;
		private Contact _stored;
		private List<(int AddressId, string Address1)> _savedAddresses;

		[SetUp]
		public void SetUp()
		{
			_mocks = new Dictionary<Type, Mock>();
			_savedAddresses = new List<(int AddressId, string Address1)>();
			_stored = new Contact { ContactId = "c1", DepartmentId = DepartmentId, ContactType = 1, CompanyName = "Acme", PhysicalAddressId = 5, MailingAddressId = 5 };

			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = DepartmentId });
			M<IContactsService>().Setup(x => x.GetContactCategoriesForDepartmentAsync(DepartmentId)).ReturnsAsync(new List<ContactCategory>());
			M<IContactsService>().Setup(x => x.GetContactByIdAsync("c1")).ReturnsAsync(() => _stored);
			M<IContactsService>().Setup(x => x.SaveContactAsync(It.IsAny<Contact>(), It.IsAny<CancellationToken>())).ReturnsAsync((Contact c, CancellationToken _) => c);
			M<IContactsService>().Setup(x => x.SaveContactCategoryAsync(It.IsAny<ContactCategory>(), It.IsAny<CancellationToken>())).ReturnsAsync((ContactCategory c, CancellationToken _) => c);
			M<IAddressService>().Setup(x => x.GetAddressByIdAsync(It.IsAny<int>())).ReturnsAsync((int id) => new Address { AddressId = id, Address1 = "Stored" });
			M<IAddressService>().Setup(x => x.SaveAddressAsync(It.IsAny<Address>(), It.IsAny<CancellationToken>())).ReturnsAsync((Address a, CancellationToken _) =>
			{
				if (a.AddressId == 0)
					a.AddressId = 77;
				_savedAddresses.Add((a.AddressId, a.Address1));
				return a;
			});
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		private Mock<T> M<T>() where T : class
		{
			if (!_mocks.TryGetValue(typeof(T), out var mock))
			{
				mock = new Mock<T>();
				_mocks[typeof(T)] = mock;
			}

			return (Mock<T>)mock;
		}

		private ContactsController Build()
		{
			var constructor = typeof(ContactsController).GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
			var arguments = constructor.GetParameters().Select(p =>
			{
				if (!_mocks.TryGetValue(p.ParameterType, out var mock))
				{
					mock = (Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(p.ParameterType));
					_mocks[p.ParameterType] = mock;
				}

				return mock.Object;
			}).ToArray();

			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
			http.Request.Form = new FormCollection(new Dictionary<string, StringValues>());
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = (ContactsController)constructor.Invoke(arguments);
			controller.ControllerContext = new ControllerContext { HttpContext = http };
			controller.TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>());
			return controller;
		}

		private static EditContactView EditForm(bool sameAsPhysical = false) => new EditContactView
		{
			Contact = new Contact { ContactId = "c1", ContactType = 1, CompanyName = "Acme Plant" },
			PhysicalAddress1 = "1 Main St", PhysicalCity = "Reno", PhysicalState = "NV", PhysicalPostalCode = "89501", PhysicalCountry = "United States",
			MailingAddress1 = "PO Box 9", MailingCity = "Sparks", MailingState = "NV", MailingPostalCode = "89431", MailingCountry = "United States",
			MailingAddressSameAsPhysical = sameAsPhysical
		};

		[Test]
		public async Task A_note_expiry_typed_in_department_time_is_saved_as_utc()
		{
			M<IDepartmentsService>().Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, TimeZone = "Pacific Standard Time" });
			ContactNote saved = null;
			M<IContactsService>().Setup(x => x.SaveContactNoteAsync(It.IsAny<ContactNote>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((ContactNote n, CancellationToken _) => saved = n);

			await Build().AddNote(new AddContactNoteView { ContactId = "c1", Note = "Gate code", ExpiresOn = new DateTime(2026, 12, 31, 17, 0, 0) }, CancellationToken.None);

			saved.ExpiresOn.Should().Be(new DateTime(2027, 1, 1, 1, 0, 0));
		}

		[Test]
		public async Task A_mailing_address_that_shared_the_physical_row_gets_a_row_of_its_own()
		{
			(await Build().Edit(EditForm(), CancellationToken.None)).Should().BeOfType<RedirectToActionResult>();

			_savedAddresses.Should().Equal((5, "1 Main St"), (77, "PO Box 9"));
			_stored.PhysicalAddressId.Should().Be(5);
			_stored.MailingAddressId.Should().Be(77);
		}

		[Test]
		public async Task A_mailing_address_with_its_own_row_keeps_it()
		{
			_stored.MailingAddressId = 6;

			await Build().Edit(EditForm(), CancellationToken.None);

			_savedAddresses.Should().Equal((5, "1 Main St"), (6, "PO Box 9"));
			_stored.MailingAddressId.Should().Be(6);
		}

		[Test]
		public async Task A_contact_kept_as_same_as_physical_keeps_sharing_one_row()
		{
			await Build().Edit(EditForm(sameAsPhysical: true), CancellationToken.None);

			_savedAddresses.Should().Equal((5, "1 Main St"));
			_stored.MailingAddressId.Should().Be(5);
		}

		[TestCase("other-department")]
		[TestCase("deleted")]
		[TestCase("missing")]
		public async Task A_contact_the_department_does_not_have_is_not_edited(string which)
		{
			if (which == "other-department")
				_stored.DepartmentId = 99;
			else if (which == "deleted")
				_stored.IsDeleted = true;
			else
				_stored = null;

			(await Build().Edit(EditForm(), CancellationToken.None)).Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");

			M<IContactsService>().Verify(x => x.SaveContactAsync(It.IsAny<Contact>(), It.IsAny<CancellationToken>()), Times.Never);
			_savedAddresses.Should().BeEmpty();
		}

		[Test]
		public async Task A_new_category_never_saves_over_the_category_a_posted_id_names()
		{
			var model = new AddCategoryView { Category = new ContactCategory { ContactCategoryId = "theirs", Name = "Vendors" } };

			await Build().AddCategory(model, CancellationToken.None);

			M<IContactsService>().Verify(x => x.SaveContactCategoryAsync(It.Is<ContactCategory>(c => c.ContactCategoryId == null && c.DepartmentId == DepartmentId && c.Name == "Vendors"),
				It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCase("Edit")]
		[TestCase("EditCategory")]
		[TestCase("AddNote")]
		public void Changing_a_contact_needs_the_contact_edit_right(string action)
		{
			var overloads = typeof(ContactsController).GetMethods().Where(m => m.Name == action && m.GetCustomAttribute<HttpPostAttribute>() != null).ToList();

			overloads.Should().NotBeEmpty();
			overloads.Should().OnlyContain(m => m.GetCustomAttribute<AuthorizeAttribute>().Policy == ResgridResources.Contacts_Update);
		}
	}
}
