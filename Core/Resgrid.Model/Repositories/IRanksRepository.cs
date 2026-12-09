namespace Resgrid.Model.Repositories
{
	/// <summary>Department ranks (SF-37, revived by SM8 as the seniority rank order, D11). Members carry their rank in DepartmentMember.RankId.</summary>
	public interface IRanksRepository : IRepository<Rank>
	{
	}
}
