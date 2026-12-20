using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository;
using Resgrid.Repositories.DataRepository.Extensions;
using Resgrid.Repositories.DataRepository.Servers.SqlServer;

namespace Resgrid.Tests.Models
{
	/// <summary>
	/// AuditLogs.UserAgent was nvarchar(255) on SQL Server and writers fill it with the User-Agent and Accept-Language headers.
	/// A long Accept-Language list made the insert fail with error 2628 ("String or binary data would be truncated in table
	/// 'Resgrid.dbo.AuditLogs', column 'UserAgent'") and the audit row was lost. M0505 widened the column to nvarchar(1024);
	/// both headers are client-controlled, so anything longer is still clipped before the write.
	/// </summary>
	[TestFixture]
	public class AuditLogColumnWidthTests
	{
		private const string AndroidChrome = "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/159.0.0.0 Mobile Safari/537.36";

		private static readonly string LongAcceptLanguage =
			"en-US,en;q=0.9,es-US;q=0.8,es;q=0.7,fr-CA;q=0.6,fr;q=0.5,de-DE;q=0.4,de;q=0.3,pt-BR;q=0.2,pt;q=0.1,it-IT;q=0.1,ja-JP;q=0.1,zh-CN;q=0.1,nl-NL;q=0.1,pl-PL;q=0.1";

		/// <summary>The production failure: a phone browser with a long language list, past the old 255.</summary>
		private static string RequestUserAgent() => $"{AndroidChrome} {LongAcceptLanguage}";

		/// <summary>A header pair no real browser sends, past even the widened column.</summary>
		private static string OversizeUserAgent() => $"{AndroidChrome} {string.Join(",", Enumerable.Repeat(LongAcceptLanguage, 10))}";

		[Test]
		public void ClipToColumnWidths_UserAgentWithLongAcceptLanguage_FitsTheWidenedColumnWhole()
		{
			var value = RequestUserAgent();
			value.Length.Should().BeGreaterThan(255, "the fixture must reproduce the value the old nvarchar(255) rejected");
			var log = new AuditLog { UserAgent = value };

			log.ClipToColumnWidths();

			log.UserAgent.Should().Be(value);
		}

		[Test]
		public void ClipToColumnWidths_OversizeUserAgent_KeepsTheBrowserStringWithinTheColumn()
		{
			var value = OversizeUserAgent();
			value.Length.Should().BeGreaterThan(AuditLog.UserAgentMaxLength, "the fixture must overflow the widened column");
			var log = new AuditLog { UserAgent = value };

			log.ClipToColumnWidths();

			log.UserAgent.Should().HaveLength(AuditLog.UserAgentMaxLength);
			log.UserAgent.Should().StartWith(AndroidChrome + " en-US");
			value.Should().StartWith(log.UserAgent);
		}

		[Test]
		public void ClipToColumnWidths_ValuesThatFit_AreLeftAlone()
		{
			var log = new AuditLog { UserAgent = AndroidChrome + " en-US", IpAddress = "203.0.113.9", ObjectId = "user-1", ServerName = "resgrid-event" };

			log.ClipToColumnWidths();

			log.UserAgent.Should().Be(AndroidChrome + " en-US");
			log.IpAddress.Should().Be("203.0.113.9");
			log.ObjectId.Should().Be("user-1");
			log.ServerName.Should().Be("resgrid-event");
		}

		[Test]
		public void ClipToColumnWidths_NullsAndExactWidths_AreLeftAlone()
		{
			var exact = new string('a', AuditLog.UserAgentMaxLength);
			var log = new AuditLog { UserAgent = exact };

			log.ClipToColumnWidths();

			log.UserAgent.Should().BeSameAs(exact);
			log.IpAddress.Should().BeNull();
			log.ObjectId.Should().BeNull();
			log.ServerName.Should().BeNull();
		}

		[Test]
		public void ClipToColumnWidths_DoesNotSplitASurrogatePair()
		{
			// The emoji's high surrogate sits at the last index that fits; its low surrogate would be the first one cut.
			var log = new AuditLog { UserAgent = new string('a', AuditLog.UserAgentMaxLength - 1) + "\U0001F692 tail" };

			log.ClipToColumnWidths();

			log.UserAgent.Should().HaveLength(AuditLog.UserAgentMaxLength - 1);
			log.UserAgent.Should().NotContain("\uD83D");
		}

		[Test]
		public void ClipToColumnWidths_ClipsEveryBoundedColumn()
		{
			var log = new AuditLog
			{
				UserAgent = new string('u', 2000),
				IpAddress = new string('i', 2000),
				ObjectId = new string('o', 2000),
				ServerName = new string('s', 2000),
				Message = new string('m', 2000),
				Data = new string('d', 2000)
			};

			log.ClipToColumnWidths();

			log.UserAgent.Should().HaveLength(AuditLog.UserAgentMaxLength);
			log.IpAddress.Should().HaveLength(AuditLog.IpAddressMaxLength);
			log.ObjectId.Should().HaveLength(AuditLog.ObjectIdMaxLength);
			log.ServerName.Should().HaveLength(AuditLog.ServerNameMaxLength);
			log.Message.Should().HaveLength(2000, "Message is nvarchar(max)");
			log.Data.Should().HaveLength(2000, "Data is nvarchar(max)");
		}

		[Test]
		public void WidthConstants_AreNotWrittenAsColumns()
		{
			var log = new AuditLog();

			var columns = log.GetColumns(new SqlServerConfiguration(), ignoreProperties: log.IgnoredProperties).ToList();

			columns.Should().NotContain(c => c.Contains("MaxLength"));
			columns.Should().Contain(c => c.Contains("UserAgent"));
		}

		// The repository is the one path every audit writer shares (the queue worker, AuditService.SaveAuditLogAsync and the
		// services that insert rows themselves), so the clip must happen there, before the row is bound to the command.

		private static (AuditLogsRepository Repository, AuditLog Log) RepositoryThatStopsBeforeTheDatabase(int auditLogId)
		{
			var unitOfWork = new Mock<IUnitOfWork>();
			unitOfWork.SetupGet(x => x.Connection).Throws(new InvalidOperationException("stop before the database"));

			var repository = new AuditLogsRepository(Mock.Of<IConnectionProvider>(), new SqlServerConfiguration(), unitOfWork.Object, Mock.Of<IQueryFactory>());
			return (repository, new AuditLog { AuditLogId = auditLogId, DepartmentId = 1, UserAgent = OversizeUserAgent() });
		}

		[Test]
		public async Task SaveOrUpdateAsync_NewRow_ClipsBeforeInsert()
		{
			var (repository, log) = RepositoryThatStopsBeforeTheDatabase(0);

			Func<Task> save = () => repository.SaveOrUpdateAsync(log, CancellationToken.None);

			await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("stop before the database");
			log.UserAgent.Should().HaveLength(AuditLog.UserAgentMaxLength);
		}

		[Test]
		public async Task InsertAsync_ClipsBeforeInsert()
		{
			var (repository, log) = RepositoryThatStopsBeforeTheDatabase(0);

			Func<Task> insert = () => repository.InsertAsync(log, CancellationToken.None);

			await insert.Should().ThrowAsync<InvalidOperationException>().WithMessage("stop before the database");
			log.UserAgent.Should().HaveLength(AuditLog.UserAgentMaxLength);
		}

		[Test]
		public async Task UpdateAsync_ClipsBeforeUpdate()
		{
			var (repository, log) = RepositoryThatStopsBeforeTheDatabase(42);

			Func<Task> update = () => repository.UpdateAsync(log, CancellationToken.None);

			await update.Should().ThrowAsync<InvalidOperationException>().WithMessage("stop before the database");
			log.UserAgent.Should().HaveLength(AuditLog.UserAgentMaxLength);
		}
	}
}
