using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Resgrid.Model.Hiring
{
	// Workforce Pro SM6 pure rules (shifts plan §4.11): the ledger fold that derives positions, the ordering of each list style, the charge
	// policy, snapshots and their replay, the fairness check and the charge ledger's hash chain. No I/O: the service and the tests share them.

	/// <summary>What the ledger says about one list at one point: the rotation order, each member's hours this period and seed key.</summary>
	public sealed class CallbackFoldResult
	{
		/// <summary>Members in rotation order (0-based index = fold index), including members not eligible now.</summary>
		public List<string> Order { get; set; } = new List<string>();

		/// <summary>Hours charged this period (since the last reset), every kind, corrections applied.</summary>
		public Dictionary<string, decimal> Hours { get; set; } = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

		/// <summary>The part of <see cref="Hours"/> charged for accepts (hours worked through the list).</summary>
		public Dictionary<string, decimal> AcceptedHours { get; set; } = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

		/// <summary>Each placed member's seed key (from their Placed row).</summary>
		public Dictionary<string, long> SeedKeys { get; set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

		/// <summary>When each member was last moved or charged hours.</summary>
		public Dictionary<string, DateTime> LastChargedOn { get; set; } = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

		/// <summary>The last ledger sequence folded (0: none).</summary>
		public long TailSequence { get; set; }

		/// <summary>When the current period started (the last reset), or null.</summary>
		public DateTime? PeriodStartedOn { get; set; }

		public int IndexOf(string userId)
		{
			for (var i = 0; i < Order.Count; i++)
				if (string.Equals(Order[i], userId, StringComparison.OrdinalIgnoreCase))
					return i;
			return -1;
		}

		public bool IsPlaced(string userId) => IndexOf(userId) >= 0;

		public decimal HoursOf(string userId) => userId != null && Hours.TryGetValue(userId, out var h) ? h : 0m;

		public decimal AcceptedHoursOf(string userId) => userId != null && AcceptedHours.TryGetValue(userId, out var h) ? h : 0m;
	}

	/// <summary>The ledger fold (§4.11 "positions are derived from the append-only ledger plus the ordering").</summary>
	public static class CallbackListLedger
	{
		/// <summary>
		/// Folds one list's ledger rows (any order; read by sequence) up to <paramref name="upToSequence"/> (null: all). Corrections apply at the
		/// row they correct: a void row counts for nothing, an hours adjustment changes that row's hours (so a correction of last period's row
		/// never touches this period). A reset zeroes hours; without KeepOrder it re-seeds the order by the members' seed keys.
		/// </summary>
		public static CallbackFoldResult Fold(IEnumerable<CallbackListCharge> rows, long? upToSequence = null)
		{
			var list = (rows ?? Enumerable.Empty<CallbackListCharge>()).Where(r => r != null && (!upToSequence.HasValue || r.Sequence <= upToSequence.Value))
				.OrderBy(r => r.Sequence).ToList();
			var voided = new HashSet<int>();
			var adjust = new Dictionary<int, decimal>();
			foreach (var correction in list.Where(r => r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId.HasValue))
			{
				if ((correction.Flags & (int)CallbackChargeFlags.Void) != 0)
					voided.Add(correction.CorrectsChargeId.Value);
				else
					adjust[correction.CorrectsChargeId.Value] = (adjust.TryGetValue(correction.CorrectsChargeId.Value, out var a) ? a : 0m) + correction.Hours;
			}

			var result = new CallbackFoldResult();
			var order = result.Order;
			int Find(string userId) => order.FindIndex(u => string.Equals(u, userId, StringComparison.OrdinalIgnoreCase));
			void AddHours(Dictionary<string, decimal> map, string userId, decimal hours)
			{
				if (hours == 0m)
					return;
				map[userId] = (map.TryGetValue(userId, out var h) ? h : 0m) + hours;
			}

			foreach (var row in list)
			{
				result.TailSequence = row.Sequence;
				var kind = (CallbackChargeKinds)row.Kind;
				if (kind == CallbackChargeKinds.Correction || voided.Contains(row.CallbackListChargeId))
					continue;
				var hours = row.Hours + (adjust.TryGetValue(row.CallbackListChargeId, out var delta) ? delta : 0m);
				var user = row.UserId;
				switch (kind)
				{
					case CallbackChargeKinds.Reset:
						result.Hours.Clear();
						result.AcceptedHours.Clear();
						result.PeriodStartedOn = row.OccurredUtc;
						if ((row.Flags & (int)CallbackChargeFlags.KeepOrder) == 0)
						{
							var seeded = order.Select((u, i) => (User: u, Index: i))
								.OrderBy(x => result.SeedKeys.TryGetValue(x.User, out var k) ? k : long.MaxValue).ThenBy(x => x.Index).Select(x => x.User).ToList();
							order.Clear();
							order.AddRange(seeded);
						}
						continue;
				}
				if (string.IsNullOrWhiteSpace(user))
					continue;

				switch (kind)
				{
					case CallbackChargeKinds.Placed:
					{
						var seed = row.SortValue ?? long.MaxValue;
						if ((row.Flags & (int)CallbackChargeFlags.Reseed) != 0)
						{
							result.SeedKeys[user] = seed;
							if (Find(user) < 0)
								order.Add(user);
							break;
						}
						if (Find(user) >= 0)
							break;
						result.SeedKeys[user] = seed;
						switch ((CallbackNewMemberPlacements)(row.ReasonCode ?? 0))
						{
							case CallbackNewMemberPlacements.Top:
								order.Insert(0, user);
								break;
							case CallbackNewMemberPlacements.BySeniority:
								var at = order.FindIndex(u => (result.SeedKeys.TryGetValue(u, out var k) ? k : long.MaxValue) > seed);
								if (at < 0)
									order.Add(user);
								else
									order.Insert(at, user);
								break;
							default:
								order.Add(user);
								break;
						}
						AddHours(result.Hours, user, hours);
						break;
					}
					case CallbackChargeKinds.Removed:
					{
						// The member left the list: their place and this period's hours go (a return is a new placement).
						var at = Find(user);
						if (at >= 0)
							order.RemoveAt(at);
						result.Hours.Remove(user);
						result.AcceptedHours.Remove(user);
						break;
					}
					case CallbackChargeKinds.ManualMove:
					{
						var at = Find(user);
						if (at >= 0)
							order.RemoveAt(at);
						var target = (int)Math.Max(0, Math.Min(order.Count, (row.SortValue ?? 1) - 1));
						order.Insert(target, user);
						break;
					}
					case CallbackChargeKinds.Skipped:
					case CallbackChargeKinds.Bypassed:
						break;
					default:
					{
						// An outcome (offered, accepted, declined, no answer, contact error, forced hire).
						var at = Find(user);
						if (at < 0)
						{
							order.Add(user);
							at = order.Count - 1;
						}
						if (row.Moves)
						{
							order.RemoveAt(at);
							order.Add(user);
						}
						AddHours(result.Hours, user, hours);
						if (kind == CallbackChargeKinds.Accepted)
							AddHours(result.AcceptedHours, user, hours);
						if (row.Moves || hours != 0m)
							result.LastChargedOn[user] = row.OccurredUtc;
						break;
					}
				}
			}
			return result;
		}
	}

	/// <summary>One eligible member to rank.</summary>
	public sealed class CallbackRankInput
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		public int Tier { get; set; } = 1;

		/// <summary>The live seed key (<see cref="CallbackListEngine.SeedKey"/>).</summary>
		public long SeedKey { get; set; }

		/// <summary>Callback and holdover hours worked this period from timecards (hours basis ChargedPlusWorked).</summary>
		public decimal WorkedHours { get; set; }
	}

	/// <summary>One ranked member: their place and every input the ordering used (a snapshot entry).</summary>
	public sealed class CallbackRankedEntry
	{
		[JsonProperty("p")]
		public int Position { get; set; }

		[JsonProperty("u")]
		public string UserId { get; set; }

		[JsonIgnore]
		public string Name { get; set; }

		[JsonProperty("t")]
		public int Tier { get; set; } = 1;

		/// <summary>The hours the ordering compared (hours lists).</summary>
		[JsonProperty("h")]
		public decimal RankHours { get; set; }

		/// <summary>Hours charged this period on the ledger.</summary>
		[JsonProperty("c")]
		public decimal ChargedHours { get; set; }

		[JsonProperty("w")]
		public decimal WorkedHours { get; set; }

		/// <summary>The member's place in the ledger fold (-1: not placed).</summary>
		[JsonProperty("f")]
		public int FoldIndex { get; set; }

		[JsonProperty("s")]
		public long SeedKey { get; set; }

		[JsonIgnore]
		public DateTime? LastChargedOn { get; set; }
	}

	/// <summary>The ordering, charge policy and seed keys.</summary>
	public static class CallbackListEngine
	{
		private static readonly DateTime SeniorityEpoch = new DateTime(1900, 1, 1);

		/// <summary>
		/// One absolute seed key without rank first: the seniority date (none: last), then <paramref name="tieBreak"/> (0..9999, lower first)
		/// inside the date. <see cref="SeedKeys"/> gives each member the same key, with the source's order as the tie-break. Least-senior-first
		/// lists negate it. Smaller keys come first.
		/// </summary>
		public static long SeedKey(DateTime? seniorityDate, int tieBreak, CallbackSeedSources seed)
		{
			var days = seniorityDate.HasValue ? Math.Max(0, Math.Min(999998L, (long)(seniorityDate.Value.Date - SeniorityEpoch).TotalDays)) : 999999L;
			var key = days * 10000L + Math.Max(0, Math.Min(9999, tieBreak));
			return seed == CallbackSeedSources.LeastSeniorFirst ? -key : key;
		}

		/// <summary>
		/// Absolute seed keys from a seniority order (<see cref="Services.ICallbackSenioritySource"/>): the seniority date (rank position first
		/// with <paramref name="rankFirst"/>; no date or no rank: last), and inside a group with the same date (and rank) the source's own order,
		/// so its tie-breaks hold. Keys stay put when unrelated members join or leave, so a list re-seeds only the members whose standing moved.
		/// Least-senior-first lists negate them. Smaller keys come first.
		/// </summary>
		public static Dictionary<string, long> SeedKeys(IEnumerable<CallbackSeniorityStanding> ordered, bool rankFirst, CallbackSeedSources seed)
		{
			var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
			long? previous = null;
			var tie = 0;
			foreach (var standing in (ordered ?? Enumerable.Empty<CallbackSeniorityStanding>())
				         .Where(s => s != null && !string.IsNullOrWhiteSpace(s.UserId)).OrderBy(s => s.Position))
			{
				if (result.ContainsKey(standing.UserId))
					continue;
				var days = standing.SeniorityDate.HasValue ? Math.Max(0, Math.Min(999998L, (long)(standing.SeniorityDate.Value.Date - SeniorityEpoch).TotalDays)) : 999999L;
				var rank = standing.RankPosition.HasValue ? Math.Max(0, Math.Min(9998, standing.RankPosition.Value)) : 9999;
				var primary = rankFirst ? rank * 1000000L + days : days;
				tie = previous == primary ? tie + 1 : 0;
				previous = primary;
				var key = primary * 10000L + Math.Min(9999, tie);
				result[standing.UserId] = seed == CallbackSeedSources.LeastSeniorFirst ? -key : key;
			}
			return result;
		}

		/// <summary>Seat hours: the window's elapsed hours (D9), two places.</summary>
		public static decimal HoursOf(DateTime startsOnUtc, DateTime endsOnUtc) =>
			endsOnUtc <= startsOnUtc ? 0m : Math.Round((decimal)(endsOnUtc - startsOnUtc).TotalHours, 2, MidpointRounding.AwayFromZero);

		/// <summary>
		/// The charge an outcome writes under the policy: whether it moves the member (the "move if" flags) and the hours (accepts at the actual
		/// hours; refusals, no answers and contact errors at none, actual or the highest offered; forced hire by its own setting).
		/// </summary>
		public static (bool Moves, decimal Hours) ChargeFor(CallbackListPolicy policy, CallbackChargeKinds outcome, decimal actualHours, decimal highestOfferedHours)
		{
			policy ??= new CallbackListPolicy();
			decimal Hours(int charge) => (CallbackHoursCharges)charge switch
			{
				CallbackHoursCharges.Actual => Math.Max(0m, actualHours),
				CallbackHoursCharges.HighestOffered => Math.Max(0m, Math.Max(actualHours, highestOfferedHours)),
				_ => 0m
			};
			var moveIf = (CallbackMoveOutcomes)policy.MoveIf;
			return outcome switch
			{
				CallbackChargeKinds.Offered => (moveIf.HasFlag(CallbackMoveOutcomes.Offered), 0m),
				CallbackChargeKinds.Accepted => (moveIf.HasFlag(CallbackMoveOutcomes.Accepted), Hours(policy.AcceptedHours == (int)CallbackHoursCharges.None ? 0 : (int)CallbackHoursCharges.Actual)),
				CallbackChargeKinds.Declined => (moveIf.HasFlag(CallbackMoveOutcomes.Declined), Hours(policy.DeclinedHours)),
				CallbackChargeKinds.NoAnswer => (moveIf.HasFlag(CallbackMoveOutcomes.NoAnswer), Hours(policy.NoAnswerHours)),
				CallbackChargeKinds.ContactError => (moveIf.HasFlag(CallbackMoveOutcomes.ContactError), Hours(policy.ContactErrorHours)),
				CallbackChargeKinds.ForcedHire => (moveIf.HasFlag(CallbackMoveOutcomes.ForcedHire), Hours(policy.ForcedHireHours)),
				_ => (false, 0m)
			};
		}

		/// <summary>
		/// Ranks the eligible members: tier first when the policy uses tiers, then by style — Rotating and Static by the fold order; HoursBased
		/// by hours (charged, or charged refusals plus worked hours), then seed, then fold order; Seniority by the live seed key. The user id
		/// breaks any remaining tie, so the order is deterministic.
		/// </summary>
		public static List<CallbackRankedEntry> Rank(CallbackListPolicy policy, CallbackFoldResult fold, IEnumerable<CallbackRankInput> eligible)
		{
			policy ??= new CallbackListPolicy();
			fold ??= new CallbackFoldResult();
			var worked = policy.HoursBasis == (int)CallbackHoursBases.ChargedPlusWorked;
			var entries = new List<CallbackRankedEntry>();
			foreach (var input in (eligible ?? Enumerable.Empty<CallbackRankInput>()).Where(i => i != null && !string.IsNullOrWhiteSpace(i.UserId))
				         .GroupBy(i => i.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
			{
				var charged = fold.HoursOf(input.UserId);
				entries.Add(new CallbackRankedEntry
				{
					UserId = input.UserId,
					Name = input.Name,
					Tier = policy.UseTiers ? Math.Max(1, Math.Min(CallbackListPolicyRules.MaxTier, input.Tier)) : 1,
					ChargedHours = charged,
					WorkedHours = worked ? Math.Max(0m, input.WorkedHours) : 0m,
					RankHours = worked ? charged - fold.AcceptedHoursOf(input.UserId) + Math.Max(0m, input.WorkedHours) : charged,
					FoldIndex = fold.IndexOf(input.UserId),
					SeedKey = input.SeedKey,
					LastChargedOn = fold.LastChargedOn.TryGetValue(input.UserId, out var on) ? on : (DateTime?)null
				});
			}
			entries.Sort((a, b) => Compare(policy, a, b));
			for (var i = 0; i < entries.Count; i++)
				entries[i].Position = i + 1;
			return entries;
		}

		/// <summary>The ordering of two entries under the policy (the replay sorts snapshot entries with it).</summary>
		public static int Compare(CallbackListPolicy policy, CallbackRankedEntry a, CallbackRankedEntry b)
		{
			int c;
			if (policy.UseTiers && (c = a.Tier.CompareTo(b.Tier)) != 0)
				return c;
			static int Fold(CallbackRankedEntry e) => e.FoldIndex < 0 ? int.MaxValue : e.FoldIndex;
			switch ((CallbackListStyles)policy.Style)
			{
				case CallbackListStyles.HoursBased:
					if ((c = a.RankHours.CompareTo(b.RankHours)) != 0) return c;
					if ((c = a.SeedKey.CompareTo(b.SeedKey)) != 0) return c;
					if ((c = Fold(a).CompareTo(Fold(b))) != 0) return c;
					break;
				case CallbackListStyles.Seniority:
					if ((c = a.SeedKey.CompareTo(b.SeedKey)) != 0) return c;
					break;
				default:
					if ((c = Fold(a).CompareTo(Fold(b))) != 0) return c;
					if ((c = a.SeedKey.CompareTo(b.SeedKey)) != 0) return c;
					break;
			}
			return string.Compare(a.UserId ?? string.Empty, b.UserId ?? string.Empty, StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>The spread of hours between the most and least charged members (equalization), and the population standard deviation.</summary>
		public static (decimal Spread, decimal StandardDeviation) Equalization(IEnumerable<decimal> hours)
		{
			var values = (hours ?? Enumerable.Empty<decimal>()).ToList();
			if (values.Count == 0)
				return (0m, 0m);
			var mean = values.Average();
			var variance = values.Select(v => (double)((v - mean) * (v - mean))).Average();
			return (values.Max() - values.Min(), Math.Round((decimal)Math.Sqrt(variance), 2));
		}
	}

	/// <summary>The result of replaying a snapshot.</summary>
	public sealed class CallbackReplayResult
	{
		/// <summary>The stored hash matches the snapshot's content.</summary>
		public bool HashMatches { get; set; }

		/// <summary>Sorting the stored inputs again gives the stored positions.</summary>
		public bool OrderMatches { get; set; }

		/// <summary>Folding the ledger up to the snapshot gives the stored fold places and hours (null: the ledger was not read).</summary>
		public bool? LedgerMatches { get; set; }

		/// <summary>Members whose place differs on replay.</summary>
		public List<string> Mismatched { get; set; } = new List<string>();

		public List<CallbackRankedEntry> Entries { get; set; } = new List<CallbackRankedEntry>();

		public CallbackListPolicy Policy { get; set; }

		public bool IsIntact => HashMatches && OrderMatches && LedgerMatches != false;
	}

	/// <summary>Snapshots: canonical content, hash and replay (§4.11 "any grievance can be replayed").</summary>
	public static class CallbackSnapshots
	{
		public static string SerializeEntries(IEnumerable<CallbackRankedEntry> entries) =>
			JsonConvert.SerializeObject((entries ?? Enumerable.Empty<CallbackRankedEntry>()).OrderBy(e => e.Position).ToList(), Formatting.None);

		public static List<CallbackRankedEntry> ReadEntries(string json)
		{
			if (string.IsNullOrWhiteSpace(json))
				return new List<CallbackRankedEntry>();
			try
			{
				return JsonConvert.DeserializeObject<List<CallbackRankedEntry>>(json) ?? new List<CallbackRankedEntry>();
			}
			catch (JsonException)
			{
				return new List<CallbackRankedEntry>();
			}
		}

		public static string ComputeHash(CallbackListSnapshot snapshot)
		{
			var canonical = JsonConvert.SerializeObject(new object[] { 1, snapshot.DepartmentId, snapshot.CallbackListId, snapshot.ListVersion, snapshot.Purpose,
				snapshot.StaffingVacancyId, snapshot.VacancyCampaignId, snapshot.ChargeSequence, snapshot.Entries ?? string.Empty, snapshot.Policy ?? string.Empty,
				snapshot.TakenByUserId, Truncate(snapshot.TakenOn).ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture) });
			return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
		}

		/// <summary>Builds a sealed snapshot of <paramref name="entries"/> under <paramref name="policy"/>.</summary>
		public static CallbackListSnapshot Build(CallbackList list, CallbackListPolicy policy, IEnumerable<CallbackRankedEntry> entries, CallbackSnapshotPurposes purpose,
			long chargeSequence, DateTime takenOnUtc, string takenByUserId, int? staffingVacancyId = null, int? vacancyCampaignId = null)
		{
			var snapshot = new CallbackListSnapshot
			{
				DepartmentId = list.DepartmentId,
				CallbackListId = list.CallbackListId,
				ListVersion = list.Version,
				Purpose = (int)purpose,
				StaffingVacancyId = staffingVacancyId,
				VacancyCampaignId = vacancyCampaignId,
				ChargeSequence = chargeSequence,
				Entries = SerializeEntries(entries),
				Policy = (policy ?? new CallbackListPolicy()).ToJson(),
				TakenOn = Truncate(takenOnUtc),
				TakenByUserId = takenByUserId
			};
			snapshot.Hash = ComputeHash(snapshot);
			return snapshot;
		}

		/// <summary>
		/// Replays a snapshot: checks its hash, sorts its stored inputs again under its stored policy and compares the places, and (with the
		/// list's ledger rows) folds the ledger up to the snapshot's sequence and compares each member's fold place and charged hours.
		/// </summary>
		public static CallbackReplayResult Replay(CallbackListSnapshot snapshot, IEnumerable<CallbackListCharge> ledgerRows = null)
		{
			var result = new CallbackReplayResult();
			if (snapshot == null)
				return result;
			result.HashMatches = string.Equals(snapshot.Hash, ComputeHash(snapshot), StringComparison.Ordinal);
			var policy = CallbackListPolicy.FromJson(snapshot.Policy);
			result.Policy = policy;
			var stored = ReadEntries(snapshot.Entries);
			result.Entries = stored.OrderBy(e => e.Position).ToList();
			var replayed = stored.Select(e => new CallbackRankedEntry
			{
				UserId = e.UserId,
				Tier = e.Tier,
				RankHours = e.RankHours,
				ChargedHours = e.ChargedHours,
				WorkedHours = e.WorkedHours,
				FoldIndex = e.FoldIndex,
				SeedKey = e.SeedKey
			}).ToList();
			replayed.Sort((a, b) => CallbackListEngine.Compare(policy, a, b));
			result.OrderMatches = true;
			for (var i = 0; i < replayed.Count; i++)
			{
				var original = stored.FirstOrDefault(e => string.Equals(e.UserId, replayed[i].UserId, StringComparison.OrdinalIgnoreCase));
				if (original == null || original.Position != i + 1)
				{
					result.OrderMatches = false;
					result.Mismatched.Add(replayed[i].UserId);
				}
			}

			if (ledgerRows != null)
			{
				var fold = CallbackListLedger.Fold(ledgerRows.Where(r => r != null && r.CallbackListId == snapshot.CallbackListId), snapshot.ChargeSequence);
				result.LedgerMatches = true;
				foreach (var entry in stored)
					if (fold.IndexOf(entry.UserId) != entry.FoldIndex || fold.HoursOf(entry.UserId) != entry.ChargedHours)
					{
						result.LedgerMatches = false;
						if (!result.Mismatched.Contains(entry.UserId, StringComparer.OrdinalIgnoreCase))
							result.Mismatched.Add(entry.UserId);
					}
			}
			return result;
		}

		internal static DateTime Truncate(DateTime value) =>
			new DateTime(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Unspecified);
	}

	/// <summary>One member above a fill in the snapshot order with no recorded outcome (a fairness breach).</summary>
	public sealed class CallbackFairnessGap
	{
		public string UserId { get; set; }

		public int Position { get; set; }
	}

	/// <summary>The fairness property (§SM6 tests): no member is passed over without a recorded reason.</summary>
	public static class CallbackFairness
	{
		/// <summary>
		/// Every member ranked above <paramref name="filledByUserId"/> in <paramref name="snapshotEntries"/> must have a ledger row for this
		/// campaign (or forced hire) that explains why they did not get the seat: offered (any answer), skipped with a reason, or bypassed with a
		/// reason. Returns the members with none (empty: fair). A member who is not in the snapshot filled the seat from another list or by hand.
		/// </summary>
		public static List<CallbackFairnessGap> Check(IEnumerable<CallbackRankedEntry> snapshotEntries, IEnumerable<CallbackListCharge> rows, string filledByUserId)
		{
			var gaps = new List<CallbackFairnessGap>();
			var entries = (snapshotEntries ?? Enumerable.Empty<CallbackRankedEntry>()).OrderBy(e => e.Position).ToList();
			var winner = entries.FirstOrDefault(e => string.Equals(e.UserId, filledByUserId, StringComparison.OrdinalIgnoreCase));
			if (winner == null)
				return gaps;
			var explained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var row in rows ?? Enumerable.Empty<CallbackListCharge>())
			{
				if (row == null || string.IsNullOrWhiteSpace(row.UserId))
					continue;
				var kind = (CallbackChargeKinds)row.Kind;
				var reasoned = (kind == CallbackChargeKinds.Skipped || kind == CallbackChargeKinds.Bypassed) && (row.ReasonCode ?? 0) != 0;
				var outcome = kind == CallbackChargeKinds.Offered || kind == CallbackChargeKinds.Declined || kind == CallbackChargeKinds.NoAnswer ||
				              kind == CallbackChargeKinds.ContactError || kind == CallbackChargeKinds.Accepted;
				if (reasoned || outcome)
					explained.Add(row.UserId);
			}
			foreach (var entry in entries.Where(e => e.Position < winner.Position))
				if (!explained.Contains(entry.UserId))
					gaps.Add(new CallbackFairnessGap { UserId = entry.UserId, Position = entry.Position });
			return gaps;
		}
	}

	/// <summary>The charge ledger's hash chain (the <see cref="VacancyOfferChain"/> rules, its own canonical form).</summary>
	public static class CallbackChargeChain
	{
		public const string Genesis = AdpAuditChain.Genesis;

		public static string ComputeHash(CallbackListCharge row)
		{
			var canonical = JsonConvert.SerializeObject(new object[] { 1, row.PreviousHash, row.EventId, row.DepartmentId, row.Sequence, row.CallbackListId,
				row.ListVersion, row.UserId, row.Kind, row.Moves, row.Hours.ToString("0.00", CultureInfo.InvariantCulture), row.SortValue, row.Flags,
				row.StaffingVacancyId, row.VacancyCampaignId, row.VacancyOfferId, row.CallbackListSnapshotId, row.CorrectsChargeId, row.ReasonCode,
				row.ActorUserId, row.OccurredUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture) });
			return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
		}

		/// <summary>Links <paramref name="row"/> after <paramref name="tail"/> (null: the first row) and sets its hash.</summary>
		public static void Link(CallbackListCharge row, CallbackListCharge tail)
		{
			row.OccurredUtc = CallbackSnapshots.Truncate(row.OccurredUtc);
			row.Hours = Math.Round(row.Hours, 2, MidpointRounding.AwayFromZero);
			row.Sequence = (tail?.Sequence ?? 0) + 1;
			row.PreviousHash = tail?.Hash ?? Genesis;
			row.Hash = ComputeHash(row);
		}

		/// <summary>
		/// Checks the next page (sequence order) into <paramref name="verdict"/> against the checkpoint; false once a break is found (the
		/// <see cref="Vacancies.VacancyCampaignRules.VerifyPage"/> rules on this ledger).
		/// </summary>
		public static bool VerifyPage(int departmentId, IReadOnlyList<CallbackListCharge> page, CallbackChargeChainCheckpoint checkpoint,
			Vacancies.VacancyChainVerdict verdict)
		{
			if (verdict == null || verdict.IsBroken)
				return false;
			if (page == null || page.Count == 0)
				return true;
			if (checkpoint != null && checkpoint.Sequence > 0)
			{
				var atMark = page.FirstOrDefault(r => r != null && r.Sequence == checkpoint.Sequence);
				if (atMark != null && !string.Equals(atMark.Hash, checkpoint.Hash, StringComparison.Ordinal))
				{
					verdict.BrokenAtSequence = checkpoint.Sequence;
					return false;
				}
			}
			var bad = VerifySegment(page, departmentId, verdict.TailSequence, verdict.TailHash, out var tailSequence, out var tailHash);
			verdict.RowsChecked += page.Count;
			if (bad.HasValue)
			{
				verdict.BrokenAtSequence = bad.Value;
				return false;
			}
			verdict.TailSequence = tailSequence;
			verdict.TailHash = tailHash;
			return true;
		}

		/// <summary>After the last page: a chain shorter than the checkpoint (rows removed from its end) is a break.</summary>
		public static Vacancies.VacancyChainVerdict FinishVerify(Vacancies.VacancyChainVerdict verdict, CallbackChargeChainCheckpoint checkpoint)
		{
			if (verdict != null && !verdict.IsBroken && checkpoint != null && checkpoint.Sequence > 0 && verdict.TailSequence < checkpoint.Sequence)
				verdict.BrokenAtSequence = verdict.TailSequence + 1;
			return verdict;
		}

		/// <summary>Verifies one page in sequence order from an anchor; the sequence of the first bad row, or null when intact.</summary>
		public static long? VerifySegment(IEnumerable<CallbackListCharge> rows, int departmentId, long anchorSequence, string anchorHash,
			out long tailSequence, out string tailHash)
		{
			tailSequence = anchorSequence;
			tailHash = anchorHash;
			foreach (var row in rows)
			{
				if (row.DepartmentId != departmentId || row.Sequence != tailSequence + 1 || row.PreviousHash != tailHash || row.Hash != ComputeHash(row))
					return tailSequence + 1;
				tailSequence = row.Sequence;
				tailHash = row.Hash;
			}
			return null;
		}
	}
}
