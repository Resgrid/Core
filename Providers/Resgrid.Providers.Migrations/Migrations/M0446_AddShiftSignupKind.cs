using FluentMigrator;

namespace Resgrid.Providers.Migrations.Migrations
{
	/// <summary>
	/// Shifts D20 / SF-05 (shifts-scheduling-modernization-plan.md §4.3): ShiftSignups.Kind (int, NOT NULL, default 0 = Signup;
	/// 1 = Removal; 2 = SupervisorAssigned; Resgrid.Model.ShiftSignupKinds). A denied request no longer takes the member off their
	/// standing slot: only a Removal does, and only in its own group. Existing rows are classified by rule:
	/// <list type="bullet">
	/// <item>Removal: a denied row written by "remove from day" for a standing slot (assigned and reviewed by the same user at the same
	/// instant), or a denied row for a group where the member is on the shift's standing roster (a request there is never denied, so it
	/// can only have been a removal), or a reviewed denied row on a shift that does not require approval (a review only ever denied a
	/// pending request, and a request is pending only on a shift that requires approval, so the row is "remove from day" taking off an
	/// existing self-signup);</item>
	/// <item>SupervisorAssigned: a live row a supervisor put on the day (AssignedByUserId set to someone else);</item>
	/// <item>everything else stays Signup (a denied request now affects only that request). A denied row on a shift that requires approval
	/// is ambiguous (a removed approved self-signup and a denied request leave the same columns) and stays Signup.</item>
	/// </list>
	/// Additive and existence-guarded; operational column (no Advanced Data Protection catalog entry). Down drops the column.
	/// </summary>
	[Migration(446)]
	public class M0446_AddShiftSignupKind : Migration
	{
		public override void Up()
		{
			if (Schema.Table("ShiftSignups").Column("Kind").Exists())
				return;

			Alter.Table("ShiftSignups").AddColumn("Kind").AsInt32().NotNullable().WithDefaultValue(0);

			Execute.Sql(@"UPDATE ss SET Kind = 1 FROM ShiftSignups ss
WHERE ss.Denied = 1 AND (
	(ss.AssignedByUserId IS NOT NULL AND ss.ReviewedOn IS NOT NULL AND ss.AssignedByUserId = ss.ReviewedByUserId AND ss.SignupTimestamp = ss.ReviewedOn)
	OR EXISTS (SELECT 1 FROM ShiftPersons sp WHERE sp.ShiftId = ss.ShiftId AND sp.UserId = ss.UserId
		AND ((sp.GroupId IS NULL AND ss.DepartmentGroupId IS NULL) OR sp.GroupId = ss.DepartmentGroupId))
	OR (ss.ReviewedOn IS NOT NULL AND EXISTS (SELECT 1 FROM Shifts s WHERE s.ShiftId = ss.ShiftId AND (s.RequireApproval IS NULL OR s.RequireApproval = 0))));");

			Execute.Sql(@"UPDATE ShiftSignups SET Kind = 2
WHERE Denied = 0 AND Kind = 0 AND AssignedByUserId IS NOT NULL AND AssignedByUserId <> UserId;");
		}

		public override void Down()
		{
			if (Schema.Table("ShiftSignups").Column("Kind").Exists())
			{
				Execute.Sql(@"DECLARE @name sysname = (SELECT dc.name FROM sys.default_constraints dc
	INNER JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
	WHERE dc.parent_object_id = OBJECT_ID('ShiftSignups') AND c.name = 'Kind');
IF @name IS NOT NULL EXEC('ALTER TABLE ShiftSignups DROP CONSTRAINT [' + @name + ']');");
				Delete.Column("Kind").FromTable("ShiftSignups");
			}
		}
	}
}
