using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>Dedicated Number add-on billing accounts (M0323). Same shape and transaction rules as DedicatedNumberBillingRepository.</summary>
	public sealed class DedicatedNumberBillingRepository : RmsRepositoryBase<PaymentAddon>, IDedicatedNumberBillingRepository
	{
		private const string RetiredTable = "DedicatedNumberRetiredSubscriptions";
		public DedicatedNumberBillingRepository(IConnectionProvider connection, SqlConfiguration config, IUnitOfWork uow, IQueryFactory queries) : base(connection, config, uow, queries) { }

		public Task LockDepartmentAsync(int departmentId) => LockRecordsDepartmentAsync(departmentId, default);

		public Task<DedicatedNumberBillingAccount> GetAsync(int departmentId) =>
			QueryFirstOrDefaultAsync<DedicatedNumberBillingAccount>($"SELECT * FROM {Tbl("DedicatedNumberBillingAccounts")} WHERE {Col("DepartmentId")}={P}DepartmentId", new { DepartmentId = departmentId }, default);

		public async Task<DedicatedNumberBillingAccount> FindAsync(string provider, string customerId, string subscriptionId, string checkoutId)
		{
			customerId = string.IsNullOrWhiteSpace(customerId) ? null : customerId;
			subscriptionId = string.IsNullOrWhiteSpace(subscriptionId) ? null : subscriptionId;
			checkoutId = string.IsNullOrWhiteSpace(checkoutId) ? null : checkoutId;
			if (customerId == null && subscriptionId == null && checkoutId == null) return null;
			var matches = (await QueryAsync<DedicatedNumberBillingAccount>(
				$"SELECT * FROM {Tbl("DedicatedNumberBillingAccounts")} WHERE {Col("Provider")}={P}Provider AND ({Col("CustomerId")}={P}CustomerId OR {Col("SubscriptionId")}={P}SubscriptionId OR {Col("CheckoutId")}={P}CheckoutId)",
				new { Provider = provider, CustomerId = customerId, SubscriptionId = subscriptionId, CheckoutId = checkoutId }, default)).ToList();
			if (matches.Count > 1) throw new InvalidOperationException("Dedicated Number billing ownership is ambiguous.");
			return matches.SingleOrDefault();
		}

		public async Task SaveAsync(DedicatedNumberBillingAccount account)
		{
			if (UnitOfWork.Transaction == null) throw new InvalidOperationException("Dedicated Number billing writes require the department transaction.");
			var columns = typeof(DedicatedNumberBillingAccount).GetProperties().Select(p => p.Name).ToArray();
			var existing = await GetAsync(account.DepartmentId);
			if (await ExecuteAsync(existing == null
					? $"INSERT INTO {Tbl("DedicatedNumberBillingAccounts")} ({Cols(columns)}) VALUES ({string.Join(",", columns.Select(c => P + c))})"
					: $"UPDATE {Tbl("DedicatedNumberBillingAccounts")} SET {string.Join(",", columns.Where(c => c != "DepartmentId").Select(c => Col(c) + "=" + P + c))} WHERE {Col("DepartmentId")}={P}DepartmentId",
				Stamped(account), default) != 1)
				throw new InvalidOperationException("Dedicated Number billing account could not be saved.");
		}

		public async Task RetireSubscriptionAsync(DedicatedNumberBillingAccount account, bool testMode, DateTime endedOnUtc)
		{
			if (UnitOfWork.Transaction == null || string.IsNullOrWhiteSpace(account?.SubscriptionId) ||
				string.IsNullOrWhiteSpace(account.CustomerId) || string.IsNullOrWhiteSpace(account.PriceId))
				throw new InvalidOperationException("Retiring a Dedicated Number subscription requires a bound subscription and a billing transaction.");

			var columns = new[] { "Provider", "IsTestMode", "SubscriptionId", "DepartmentId", "CustomerId", "PlanAddonId", "PriceId", "EndedOn" };
			var values = string.Join(", ", columns.Select(c => P + c));
			var sql = IsPostgres
				? $"INSERT INTO {Tbl(RetiredTable)} ({Cols(columns)}) VALUES ({values}) ON CONFLICT ({Col("Provider")}, {Col("IsTestMode")}, {Col("SubscriptionId")}) DO NOTHING"
				: $"INSERT INTO {Tbl(RetiredTable)} ({Cols(columns)}) SELECT {values} WHERE NOT EXISTS (SELECT 1 FROM {Tbl(RetiredTable)} WHERE {Col("Provider")} = {P}Provider AND {Col("IsTestMode")} = {P}IsTestMode AND {Col("SubscriptionId")} = {P}SubscriptionId)";
			await ExecuteAsync(sql, new
			{
				account.Provider, IsTestMode = testMode, account.SubscriptionId, account.DepartmentId, account.CustomerId, account.PlanAddonId,
				account.PriceId, EndedOn = DatabaseTimestamp(endedOnUtc)
			}, default);
		}

		public Task<DedicatedNumberBillingAccount> FindRetiredSubscriptionAsync(string provider, bool testMode, string subscriptionId) =>
			string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(subscriptionId) ? Task.FromResult<DedicatedNumberBillingAccount>(null) :
				QueryFirstOrDefaultAsync<DedicatedNumberBillingAccount>(
					$"SELECT {Cols("Provider", "SubscriptionId", "DepartmentId", "CustomerId", "PlanAddonId", "PriceId")} FROM {Tbl(RetiredTable)} " +
					$"WHERE {Col("Provider")} = {P}Provider AND {Col("IsTestMode")} = {P}IsTestMode AND {Col("SubscriptionId")} = {P}SubscriptionId",
					new { Provider = provider, IsTestMode = testMode, SubscriptionId = subscriptionId }, default);

		public async Task<List<PaymentAddon>> PaymentsAsync(int departmentId, string planAddonId) =>
			(await QueryAsync<PaymentAddon>($"SELECT * FROM {Tbl("PaymentAddons")} WHERE {Col("DepartmentId")}={P}DepartmentId AND {Col("PlanAddonId")}={P}PlanAddonId", new { DepartmentId = departmentId, PlanAddonId = planAddonId }, default)).ToList();

		public async Task SavePaymentAsync(PaymentAddon payment, bool insert)
		{
			if (UnitOfWork.Transaction == null) throw new InvalidOperationException("Dedicated Number billing writes require the department transaction.");
			var columns = typeof(PaymentAddon).GetProperties().Where(p => p.CanWrite && !payment.IgnoredProperties.Contains(p.Name)).Select(p => p.Name).ToArray();
			if (await ExecuteAsync(insert
					? $"INSERT INTO {Tbl("PaymentAddons")} ({Cols(columns)}) VALUES ({string.Join(",", columns.Select(c => P + c))})"
					: $"UPDATE {Tbl("PaymentAddons")} SET {string.Join(",", columns.Where(c => c != "DepartmentId" && c != "PaymentAddonId").Select(c => Col(c) + "=" + P + c))} WHERE {Col("DepartmentId")}={P}DepartmentId AND {Col("PaymentAddonId")}={P}PaymentAddonId AND {Col("PlanAddonId")}={P}PlanAddonId",
				Stamped(payment), default) != 1)
				throw new InvalidOperationException("Dedicated Number billing payment could not be saved.");
		}

		// Billing rows are written by hosts that do not all set Npgsql's legacy timestamp switch, so the row is bound as a
		// copy whose DateTime values went through DatabaseTimestamp (PostgreSQL columns are timestamp without time zone).
		private static T Stamped<T>(T row) where T : new()
		{
			var copy = new T();
			foreach (var property in typeof(T).GetProperties().Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0))
			{
				var value = property.GetValue(row);
				property.SetValue(copy, value is DateTime timestamp ? DatabaseTimestamp(timestamp) : value);
			}
			return copy;
		}
	}
}
