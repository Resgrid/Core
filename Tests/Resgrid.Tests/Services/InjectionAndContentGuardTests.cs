using System.IO;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Providers.GeoLocationProvider;
using Resgrid.Repositories.DataRepository.Queries.UserProfiles;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;
using File = System.IO.File;

namespace Resgrid.Tests.Services
{
	/// <summary>Values other people write (stored user ids, call names, uploaded archives) stay data.</summary>
	[TestFixture]
	public class InjectionAndContentGuardTests
	{
		[Test]
		public void Profiles_by_id_takes_the_ids_as_a_parameter()
		{
			// Dapper expands "IN @UserIds" only without parentheses of its own; PostgreSQL takes the array.
			new SelectProfilesByIdsQuery(new SqlServerConfiguration()).GetQuery().Should().Contain("[UserId] IN @UserIds").And.NotContain("(@UserIds)");
			new SelectProfilesByIdsQuery(new PostgreSqlConfiguration()).GetQuery().ToLowerInvariant().Should().Contain("= any(@userids::citext[])");
		}

		[Test]
		public void The_profile_repository_never_writes_ids_into_the_statement()
		{
			var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "Repositories", "Resgrid.Repositories.DataRepository", "UserProfilesRepository.cs"));

			source.Should().NotContain("$\"'{").And.NotContain("query.Replace(");
		}

		[TestCase("Fire\r\nBcc: someone@example.com", "Fire Bcc: someone@example.com")]
		[TestCase("Two\nlines", "Two lines")]
		[TestCase("Plain", "Plain")]
		[TestCase(null, null)]
		public void An_email_subject_is_one_line(string subject, string expected)
		{
			new Email { Subject = subject }.Subject.Should().Be(expected);
		}

		[Test]
		public void A_kmz_that_inflates_past_the_limit_is_refused()
		{
			var bomb = Kmz(archive =>
			{
				using var entry = archive.CreateEntry("doc.kml", CompressionLevel.Fastest).Open();
				var zeros = new byte[1024 * 1024];
				for (long written = 0; written <= MapLayerFileLimits.MaxFileBytes * 4; written += zeros.Length)
					entry.Write(zeros);
			});

			bomb.Length.Should().BeLessThan((int)MapLayerFileLimits.MaxFileBytes);
			FluentActions.Invoking(() => KmlDocumentReader.ReadRoot(bomb)).Should().Throw<InvalidDataException>();
		}

		[Test]
		public void A_kmz_reads_its_first_kml_and_one_without_any_reads_as_empty()
		{
			var kmz = Kmz(archive =>
			{
				using (var image = archive.CreateEntry("files/icon.png").Open()) image.WriteByte(1);
				using var kml = archive.CreateEntry("Folder/Map.KML").Open();
				kml.Write(Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><kml xmlns=\"http://www.opengis.net/kml/2.2\"><Placemark><name>A</name></Placemark></kml>"));
			});

			KmlDocumentReader.ReadRoot(kmz).Should().NotBeNull();
			KmlDocumentReader.ReadRoot(Kmz(archive => archive.CreateEntry("readme.txt").Open().Dispose())).Should().BeNull();
		}

		private static byte[] Kmz(System.Action<ZipArchive> fill)
		{
			using var stream = new MemoryStream();
			using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true)) fill(archive);
			return stream.ToArray();
		}

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln"))) directory = directory.Parent;
			return directory!.FullName;
		}
	}
}
