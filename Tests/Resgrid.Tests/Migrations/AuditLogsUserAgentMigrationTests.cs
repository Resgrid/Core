using System.Collections.Generic;
using System.Data;
using System.Linq;
using FluentAssertions;
using FluentMigrator;
using FluentMigrator.Expressions;
using FluentMigrator.Infrastructure;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;

namespace Resgrid.Tests.Migrations
{
	/// <summary>
	/// M0505 widens AuditLogs.UserAgent from nvarchar(255) (M0017's AsString() default) after long Accept-Language headers made
	/// audit inserts fail with SQL error 2628. The width it sets and the width AuditLog clips to must stay the same.
	/// </summary>
	[TestFixture]
	public class AuditLogsUserAgentMigrationTests
	{
		private static List<IMigrationExpression> Expressions(IMigration migration, bool up)
		{
			var expressions = new List<IMigrationExpression>();
			var context = new Mock<IMigrationContext>();
			context.SetupGet(c => c.Expressions).Returns(expressions);
			context.SetupGet(c => c.QuerySchema).Returns(Mock.Of<IQuerySchema>());

			if (up)
				migration.GetUpExpressions(context.Object);
			else
				migration.GetDownExpressions(context.Object);

			return expressions;
		}

		[Test]
		public void SqlServer_up_widens_UserAgent_to_the_clip_width_and_keeps_it_nullable()
		{
			var expressions = Expressions(new M0505_WidenAuditLogsUserAgent(), up: true);

			// Alter.Table(...) queues an AlterTableExpression ahead of the column change; it carries no DDL of its own.
			expressions.Where(e => e is not AlterTableExpression).Should().HaveCount(1, "M0505 changes nothing but this column");
			var alter = expressions.OfType<AlterColumnExpression>().Should().ContainSingle().Subject;
			alter.TableName.Should().Be("AuditLogs");
			alter.Column.Name.Should().Be("UserAgent");
			alter.Column.Type.Should().Be(DbType.String);
			alter.Column.Size.Should().Be(AuditLog.UserAgentMaxLength, "AuditLog.ClipToColumnWidths clips to the column's width");
			alter.Column.IsNullable.Should().BeTrue("ALTER COLUMN must not turn the existing nullable column NOT NULL");
		}

		[Test]
		public void SqlServer_down_is_one_way()
		{
			// Shrinking back to nvarchar(255) would fail on, or truncate, longer user agents stored since.
			Expressions(new M0505_WidenAuditLogsUserAgent(), up: false).Should().BeEmpty();
		}

		[TestCase(true), TestCase(false)]
		public void Postgres_twin_is_a_no_op(bool up)
		{
			// auditlogs.useragent is citext (M0017 Pg), which has no length limit.
			Expressions(new M0505_WidenAuditLogsUserAgentPg(), up).Should().BeEmpty();
		}
	}
}
